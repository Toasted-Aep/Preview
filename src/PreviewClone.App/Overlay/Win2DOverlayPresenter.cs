using System.Numerics;
using Microsoft.Extensions.Logging;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using Windows.Foundation;
using Windows.System;
using Windows.UI;
using CoreSelectionKind = PreviewClone.Core.Documents.SelectionKind;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;

namespace PreviewClone.App.Overlay;

/// <summary>
/// Creates <see cref="Win2DOverlayPresenter"/> instances (one per canvas).
/// </summary>
/// <param name="engines">The engine services (PDF text for text markup).</param>
/// <param name="loggers">The logger factory.</param>
public sealed class Win2DOverlayPresenterFactory(EngineServices engines, ILoggerFactory loggers) : IOverlayPresenterFactory
{
    /// <inheritdoc />
    public IOverlayPresenter Create() => new Win2DOverlayPresenter(engines, loggers.CreateLogger<Win2DOverlayPresenter>());
}

/// <summary>
/// The Markup overlay: a Win2D <see cref="CanvasControl"/> layered above the D3D12 swap chain that draws the document's
/// <see cref="OverlaySceneGraph"/> (through <see cref="OverlayGeometryBuilder"/>), the selection chrome (blue bounds and
/// green parametric handles), tool previews and the App's region selection (rectangular / elliptical / lasso marching
/// ants). Pointer input drives one <see cref="ToolController"/> per document; every finished gesture is executed on the
/// document's <see cref="UnifiedCommandStack"/>, so drawing, moving, resizing, restyling and deleting are undoable.
/// </summary>
/// <remarks>
/// Coordinates: the controller and the builder work in canvas physical pixels ("screen" in Core); Win2D draws in DIPs,
/// so every drawing pass uses a <c>1 / RasterizationScale</c> transform. Screen-space chrome sizes are specified in
/// DIP-like pixels by the Overlay layer and are multiplied by the rasterization scale here.
/// </remarks>
public sealed partial class Win2DOverlayPresenter : IOverlayPresenter
{
    private const double MultiplyApproximationAlpha = 0.42;
    private const int DoubleClickMilliseconds = 500;

    /// <summary>The tint of every search hit (macOS Preview yellow).</summary>
    private static readonly ColorRgba SearchHitColor = new(0xFF, 0xD6, 0x0A, 0x66);

    /// <summary>The tint of the current search hit.</summary>
    private static readonly ColorRgba CurrentSearchHitColor = new(0xFF, 0x9F, 0x0A, 0xA0);

    private static readonly OverlayGeometryBuilder Builder = OverlayGeometryBuilder.Default;

    private readonly EngineServices _engines;
    private readonly ILogger _logger;
    private readonly Grid _root;
    private readonly CanvasControl _canvas;
    private readonly XamlCanvas _editorLayer = new();
    private IOverlayHost? _host;
    private UIElement? _input;
    private PreviewDocument? _document;
    private OverlaySceneGraph? _graph;
    private DelegatePageResolver? _resolver;
    private ToolController? _controller;
    private double _controllerScale;
    private IReadOnlyList<PdfSearchHit> _searchHits = [];
    private int _currentSearchHit = -1;
    private double _controllerFontSize;
    private MarkupToolState _state = MarkupToolState.Default;
    private OverlaySelection? _selection;
    private RegionGesture? _region;
    private uint? _gesturePointer;
    private long _lastPressTicks;
    private PointD _lastPressScreen;
    private TextEditSession? _edit;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="Win2DOverlayPresenter"/> class.</summary>
    /// <param name="engines">The engine services.</param>
    /// <param name="logger">The logger.</param>
    public Win2DOverlayPresenter(EngineServices engines, ILogger<Win2DOverlayPresenter> logger)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _canvas = new CanvasControl { IsHitTestVisible = false, ClearColor = Microsoft.UI.Colors.Transparent };
        _canvas.Draw += OnDraw;

        // The transparent background makes the whole layer hit-testable while the host routes input to the overlay.
        _root = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        _root.Children.Add(_canvas);
        _root.Children.Add(_editorLayer);
    }

    /// <inheritdoc />
    public event EventHandler? SelectionChanged;

    /// <inheritdoc />
    public UIElement? View => _root;

    /// <inheritdoc />
    public bool HandlesSelectionTools => true;

    /// <inheritdoc />
    public OverlaySelection? Selection => _selection;

    /// <summary>Gets the controller of the current document (diagnostics), or <see langword="null"/>.</summary>
    internal ToolController? Controller => _controller;

    private double Scale => _host?.RasterizationScale is > 0 and var s ? s : 1.0;

    private bool IsRegionTool => _state.Tool is MarkupTool.RectangularSelection or MarkupTool.EllipticalSelection
        or MarkupTool.LassoSelection or MarkupTool.SmartLasso;

    /// <inheritdoc />
    public void Attach(IOverlayHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        Detach();
        _host = host;
        _input = host.InputElement ?? _root;
        _input.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        _input.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        _input.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        _input.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled), true);
        _input.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerCanceled), true);
        _input.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown), true);
        SetDocument(host.Document);
    }

    /// <inheritdoc />
    public void SetDocument(PreviewDocument? document)
    {
        if (ReferenceEquals(document, _document) && (_graph is not null || document is null))
        {
            return;
        }

        EndTextEdit(commit: true);
        _controller?.Cancel();
        _region = null;
        SetRegionSelection(null);
        if (_graph is { } old)
        {
            old.OverlayChanged -= OnGraphChanged;
            old.Selection.SelectionChanged -= OnGraphSelectionChanged;
        }

        _document = document;
        _graph = document?.Overlay as OverlaySceneGraph;
        _controller = null;
        _resolver = null;
        _searchHits = [];
        _currentSearchHit = -1;
        if (_graph is { } graph && document is not null)
        {
            // Resolves page identities through the document's current payload (survives Revert) and stamps page ids
            // on items imported at open, so markup follows its page through reorder/insert/delete.
            Services.OverlayPageTracking.Attach(document);
            _shownFrame = ImageFrameMarkup.ActiveFrame(document);

            graph.OverlayChanged += OnGraphChanged;
            graph.Selection.SelectionChanged += OnGraphSelectionChanged;
            _resolver = new DelegatePageResolver(GetPageContext, HitTestPageContext);
            CreateController();
        }
        else if (document is not null)
        {
            _logger.LogDebug("\"{Name}\" has no Overlay scene graph ({Type}); markup is unavailable.", document.DisplayName, document.Overlay?.GetType().Name);
        }

        Invalidate();
    }

    /// <inheritdoc />
    public bool IsInputEnabled
    {
        get;
        set
        {
            if (field == value)
            {
                return;
            }

            field = value;
            if (!value)
            {
                EndTextEdit(commit: true);
                _controller?.Cancel();
                _graph?.Selection.Clear();
                ClearSelection();
                _host?.SetCursor(null);
            }
        }
    } = true;

    /// <inheritdoc />
    public void SetToolState(MarkupToolState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var previous = _state;
        _state = state;
        if (previous.Tool != state.Tool)
        {
            _controller?.Cancel();
            _region = null;
            if (!state.IsSelectionTool)
            {
                SetRegionSelection(null);
            }
        }

        if (_controller is { } controller)
        {
            var fontChanged = previous.FontFamily != state.FontFamily || Math.Abs(previous.FontSize - state.FontSize) > 0.01 || previous.Tool != state.Tool;
            if (fontChanged && !controller.IsGestureActive)
            {
                CreateController();
            }
            else
            {
                ApplyToolState(controller);
            }

            ApplyStyleToSelection(previous, state);
        }

        Invalidate();
    }

    /// <inheritdoc />
    public void OnViewChanged()
    {
        SyncShownFrame();

        // Recreate when the DPI scale changed or the zoom changed the document-space size of new text boxes.
        if (_controller is { IsGestureActive: false } && (Math.Abs(Scale - _controllerScale) > 0.001 || Math.Abs(DocumentFontSize(_state.FontSize) - _controllerFontSize) > 0.01))
        {
            CreateController();
        }

        PositionEditor();
        InvalidateView();
    }

    /// <inheritdoc />
    public bool TryDeleteSelection()
    {
        if (_edit is not null || _controller is not { } controller || controller.Graph.Selection.IsEmpty)
        {
            return false;
        }

        Execute(controller.DeleteSelection());
        return true;
    }

    /// <inheritdoc />
    public void ClearSelection()
    {
        _region = null;
        SetRegionSelection(null);
        Invalidate();
    }

    /// <inheritdoc />
    public bool RevealAnnotation(Guid annotationId)
    {
        if (_graph?.Find(annotationId) is not { } item)
        {
            return false;
        }

        _host?.RevealPage(item.PageIndex);
        _graph.Selection.Select(annotationId);
        Invalidate();
        return true;
    }

    /// <inheritdoc />
    public bool TrySetAnnotationContents(Guid annotationId, string? contents)
    {
        if (_graph is not { } graph || graph.Find(annotationId) is not { } item)
        {
            return false;
        }

        var command = item is TextBoxItem or StickyNoteItem
            ? OverlayCommands.SetText(graph, annotationId, contents ?? string.Empty)
            : OverlayCommands.Edit(graph, OverlayEditKind.PropertyChange, [annotationId], i => i with { Comment = contents }, description: "Edit Comment");
        Execute(command);
        return true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        EndTextEdit(commit: true);
        SetDocument(null);
        Detach();
        _canvas.Draw -= OnDraw;
        ReleaseCanvasStrip();
        _canvas.RemoveFromVisualTree();
    }

    private void Detach()
    {
        if (_input is { } input)
        {
            input.RemoveHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed));
            input.RemoveHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved));
            input.RemoveHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased));
            input.RemoveHandler(UIElement.PointerCanceledEvent, new PointerEventHandler(OnPointerCanceled));
            input.RemoveHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerCanceled));
            input.RemoveHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(OnPreviewKeyDown));
        }

        _input = null;
        _host = null;
    }

    // ---------------------------------------------------------------- controller / pages

    private void CreateController()
    {
        if (_graph is not { } graph || _resolver is not { } resolver)
        {
            _controller = null;
            return;
        }

        var scale = Scale;
        _controllerScale = scale;
        _controller = new ToolController(graph, resolver, new ToolControllerOptions
        {
            HitTolerancePixels = OverlayHitTester.DefaultTolerancePixels * scale,
            DragThresholdPixels = 3 * scale,
            InkSampleSpacingPixels = 0.75 * scale,
            DefaultShapeWidthPixels = 120 * scale,
            DefaultShapeHeightPixels = 80 * scale,
            DefaultLineLengthPixels = 120 * scale,
            DefaultLoupeRadiusPixels = 70 * scale,
            DefaultTextBoxWidthPixels = 160 * scale,
            DefaultTextBoxHeightPixels = 36 * scale,
            NoteIconSize = 24 * scale,
            DefaultCornerRadiusPixels = 12 * scale,
            FontFamily = string.IsNullOrWhiteSpace(_state.FontFamily) ? TextBoxItem.DefaultFontFamily : _state.FontFamily,
            FontSize = _controllerFontSize = DocumentFontSize(_state.FontSize),
        });
        ApplyToolState(_controller);
    }

    private double DocumentFontSize(double dipSize)
    {
        // The text box should appear at the requested DIP size at the current zoom: convert to document units.
        var page = _resolver?.GetPage(_controller?.CurrentPageIndex ?? 0) ?? _resolver?.GetPage(_host?.DisplayedPageIndices.FirstOrDefault() ?? 0);
        if (page is null)
        {
            return Math.Max(TextBoxItem.MinFontSize, dipSize);
        }

        var screenPerDoc = Math.Sqrt(Math.Abs(page.Mapper.DocumentToScreen.Determinant));
        return screenPerDoc > 0 ? Math.Clamp(dipSize * Scale / screenPerDoc, TextBoxItem.MinFontSize, TextBoxItem.MaxFontSize) : dipSize;
    }

    private void ApplyToolState(ToolController controller)
    {
        controller.Tool = MapTool(_state);
        var stroke = _state.Tool == MarkupTool.TextBox ? _state.TextColor : _state.StrokeColor;
        controller.CurrentStyle = new OverlayStyle
        {
            StrokeColor = stroke,
            StrokeWidth = Math.Clamp(_state.StrokeWidth, 0, OverlayStyle.MaxStrokeWidth),
            FillColor = _state.FillColor,
        };
        controller.HighlightColor = _state.HighlightColor;
        controller.Author = string.IsNullOrWhiteSpace(_state.Author) ? Environment.UserName : _state.Author;
        controller.CurrentPageIndex = Math.Max(0, _document?.ViewState.ActiveIndex ?? 0);
    }

    private void ApplyStyleToSelection(MarkupToolState previous, MarkupToolState state)
    {
        if (_controller is not { } controller || controller.Graph.Selection.IsEmpty || previous.Tool != state.Tool)
        {
            return;
        }

        Func<OverlayStyle, OverlayStyle>? change = null;
        if (previous.StrokeColor != state.StrokeColor)
        {
            change = s => s with { StrokeColor = state.StrokeColor };
        }
        else if (previous.FillColor != state.FillColor)
        {
            change = s => s with { FillColor = state.FillColor };
        }
        else if (Math.Abs(previous.StrokeWidth - state.StrokeWidth) > 0.001)
        {
            change = s => s with { StrokeWidth = Math.Clamp(state.StrokeWidth, 0, OverlayStyle.MaxStrokeWidth) };
        }

        if (change is not null)
        {
            Execute(controller.ApplyStyle(change));
        }
    }

    private static OverlayTool MapTool(MarkupToolState state) => state.Tool switch
    {
        MarkupTool.Sketch => OverlayTool.Sketch,
        MarkupTool.Draw => OverlayTool.Draw,
        MarkupTool.Shape => state.Shape switch
        {
            MarkupShape.Line => OverlayTool.Line,
            MarkupShape.Arrow => OverlayTool.Arrow,
            MarkupShape.CurvedArrow => OverlayTool.CurvedArrow,
            MarkupShape.RoundedRectangle => OverlayTool.RoundedRectangle,
            MarkupShape.Oval => OverlayTool.Oval,
            MarkupShape.SpeechBubble => OverlayTool.SpeechBubble,
            MarkupShape.Star => OverlayTool.Star,
            MarkupShape.Polygon => OverlayTool.Polygon,
            _ => OverlayTool.Rectangle,
        },
        MarkupTool.HighlightMask => OverlayTool.HighlightMask,
        MarkupTool.Loupe => OverlayTool.Loupe,
        MarkupTool.TextBox => OverlayTool.TextBox,
        MarkupTool.StickyNote => OverlayTool.Note,
        MarkupTool.RedactionSelection => OverlayTool.Redaction,
        MarkupTool.TextMarkup => state.TextMarkup switch
        {
            TextMarkupStyle.Underline => OverlayTool.Underline,
            TextMarkupStyle.Strikethrough => OverlayTool.StrikeOut,
            _ => OverlayTool.Highlight,
        },

        // No tool, Text Selection, Magnify and the region tools: existing markup can still be selected and edited.
        _ => OverlayTool.Select,
    };

    private OverlayPageContext? GetPageContext(int pageIndex)
    {
        if (_host?.GetMapper(pageIndex) is not { } mapper)
        {
            return null;
        }

        switch (_document?.Payload)
        {
            case PdfDocState pdf when pageIndex >= 0 && pageIndex < pdf.PageOrder.Count:
                var page = pdf.PageOrder[pageIndex];
                return new OverlayPageContext(pageIndex, page.Id, mapper, pdf.GetEffectiveGeometry(page).EffectiveBox);
            case ImageDocState image when ShownImageFrame(image, pageIndex) is { Width: > 0 } frame:
                return new OverlayPageContext(pageIndex, null, mapper, new RectD(0, 0, frame.Width, frame.Height));
            default:
                return null;
        }
    }

    private OverlayPageContext? HitTestPageContext(PointD screen)
    {
        if (_host?.HitTestPage(screen) is not { } index || GetPageContext(index) is not { } page)
        {
            return null;
        }

        // Images: the host reports page 0 everywhere; markup starts only on the picture itself.
        return _document?.Kind == DocumentKind.Image && page.DocumentBounds is { } bounds && !bounds.Contains(page.Mapper.ToDocument(screen))
            ? null
            : page;
    }

    private OverlayRenderContext? GetRenderContext(int pageIndex) => _document?.Payload switch
    {
        // Highlights switch to the dark-aware blend while the page is shown in Dark Appearance (M2-DESIGN §3).
        PdfDocState pdf when pageIndex >= 0 && pageIndex < pdf.PageOrder.Count => OverlayRenderContext.ForPdfPage(
            pdf.GetEffectiveGeometry(pdf.PageOrder[pageIndex]),
            _document.ViewState is PdfViewState view && view.ShouldApplyDarkAppearance(PdfRenderPurpose.Display)),
        ImageDocState image when ShownImageFrame(image, pageIndex) is { Width: > 0 } frame => OverlayRenderContext.ForImage(frame.Width, frame.Height),
        _ => null,
    };

    // ---------------------------------------------------------------- commands

    private void Execute(IDocumentCommand? command, Action? then = null)
    {
        if (command is null || _document is not { } document)
        {
            then?.Invoke();
            return;
        }

        _ = ExecuteAsync(document, command, then);
    }

    private async Task ExecuteAsync(PreviewDocument document, IDocumentCommand command, Action? then)
    {
        try
        {
            await document.UndoStack.ExecuteAsync(ImageFrameMarkup.ScopeToFrame(document, command)).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "The markup command \"{Description}\" failed.", command.Description);
        }

        try
        {
            then?.Invoke();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Post-command markup step failed.");
        }

        Invalidate();
    }

    private void Process(ToolResult result)
    {
        switch (result.Request)
        {
            case ToolRequestKind.BeginTextEdit when result.ItemId is { } id:
                Execute(result.Command, () => BeginTextEdit(id));
                break;
            case ToolRequestKind.ResolveTextMarkup when result.PageIndex is { } page && result.DocumentRect is { } rect:
                Execute(result.Command);
                _ = ResolveTextMarkupAsync(page, result.PageId, rect, result.MarkupKind ?? TextMarkupKind.Highlight);
                break;
            case ToolRequestKind.None when _state.Tool == MarkupTool.RedactionSelection
                                           && _document is { Kind: DocumentKind.Pdf }
                                           && result.Command is AddOverlayItemsCommand { Items: [StagedRedactionItem staged] }:
                // Redaction Selection: the drag selects text and its line quads become staged boxes; a drag over no
                // text keeps the plain rectangle.
                _ = StageRedactionSelectionAsync(result.Command, staged);
                break;
            default:
                Execute(result.Command);
                break;
        }

        Invalidate();
    }

    /// <summary>Padding in PDF points around redacted text lines (covers ascenders and descenders).</summary>
    private const double RedactionTextPadding = 1.0;

    /// <summary>Smallest side, in PDF points, of a rectangle-only redaction box (smaller drags over no text are ignored).</summary>
    private const double MinRedactionRectSize = 2.0;

    private async Task StageRedactionSelectionAsync(IDocumentCommand rectangleCommand, StagedRedactionItem staged)
    {
        // The boxes belong to the document they were drawn on, also when another one is on screen once its text was read.
        if (_document is not { } document || _graph is not { } graph)
        {
            return;
        }

        try
        {
            var quads = await FindTextQuadsAsync(document, staged.PageIndex, staged.Rect).ConfigureAwait(true);
            if (document.IsDisposed)
            {
                return;
            }

            if (quads.Count > 0 && RedactionSelection.CreateCommand(graph, staged.PageIndex, staged.PageId, quads, RedactionTextPadding) is { } command)
            {
                await ExecuteAsync(document, command, then: null).ConfigureAwait(true);
                return;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Resolving text for the redaction selection failed; the rectangle is staged instead.");
            if (document.IsDisposed)
            {
                return;
            }
        }

        // A click or a flat drag over no text would stage an invisible zero-area box that still counts as a pending
        // redaction (and triggers the permanent-redaction prompts); drop it instead.
        var area = staged.Rect.Normalize();
        if (area.Width < MinRedactionRectSize || area.Height < MinRedactionRectSize)
        {
            return;
        }

        await ExecuteAsync(document, rectangleCommand, then: null).ConfigureAwait(true);
    }

    /// <summary>Most characters probed one by one when a redaction drag starts or ends off the text.</summary>
    private const int MaxRedactionProbeChars = 20000;

    /// <summary>
    /// Returns the full-height line quads of the text a redaction drag selects (document space), with text-selection
    /// semantics: the characters from the one under the drag's start to the one under its end, in reading order (a flat
    /// drag through a line is also probed on its middle line). When the drag starts or ends off the text, every character
    /// whose box the drag touches over at least half its width is taken.
    /// </summary>
    /// <remarks>
    /// <see cref="IPdfDocumentHandle.GetTextRectsAsync"/> merges a range into one rectangle per line, so ranges must be
    /// resolved through character indices: filtering the whole page's (line) rectangles by coverage selected nothing for a
    /// partial-line drag, and the thin drag rectangle was staged instead (its glyphs were removed but only a thin bar was
    /// painted over them).
    /// </remarks>
    private async Task<IReadOnlyList<RectD>> FindTextQuadsAsync(PreviewDocument document, int pageIndex, RectD rect)
    {
        if (_engines.PdfEngine is not { } engine)
        {
            return [];
        }

        var handle = engine.GetHandle(document);
        var r = rect.Normalize();
        var text = await handle.GetPageTextAsync(pageIndex).ConfigureAwait(true);
        var length = text.Length;
        if (length <= 0)
        {
            return [];
        }

        var middle = r.Y + (r.Height / 2);
        var start = await FirstCharAtAsync(handle, pageIndex, new PointD(r.X, r.Bottom), new PointD(r.X, middle)).ConfigureAwait(true);
        var end = await FirstCharAtAsync(handle, pageIndex, new PointD(r.Right, r.Y), new PointD(r.Right, middle)).ConfigureAwait(true);
        if (start >= 0 && end >= 0)
        {
            // The hit test's tolerance can snap to the neighbour of the character under the pointer (or to a space):
            // characters at either end that the drag covers over less than half their width, and white space at either end (its
            // padded box would touch the neighbouring word), are left out.
            var first = Math.Min(start, end);
            var last = Math.Max(start, end);
            for (var k = 0; k < 8 && first < last && (char.IsWhiteSpace(text[first]) || !await CoveredAsync(first).ConfigureAwait(true)); k++)
            {
                first++;
            }

            for (var k = 0; k < 8 && last > first && (char.IsWhiteSpace(text[last]) || !await CoveredAsync(last).ConfigureAwait(true)); k++)
            {
                last--;
            }

            return await handle.GetTextRectsAsync(pageIndex, first, last - first + 1).ConfigureAwait(true);
        }

        var quads = new List<RectD>();
        for (var i = 0; i < Math.Min(length, MaxRedactionProbeChars); i++)
        {
            foreach (var q in await handle.GetTextRectsAsync(pageIndex, i, 1).ConfigureAwait(true))
            {
                var n = q.Normalize();
                var inside = n.Intersect(r);
                if (!n.IsEmpty && !inside.IsEmpty && inside.Height > 0 && inside.Width >= 0.5 * n.Width)
                {
                    quads.Add(n);
                }
            }
        }

        return quads;

        async Task<bool> CoveredAsync(int index)
        {
            var boxes = await handle.GetTextRectsAsync(pageIndex, index, 1).ConfigureAwait(true);
            return boxes.Any(q =>
            {
                var n = q.Normalize();
                return !n.IsEmpty && Math.Min(n.Right, r.Right) - Math.Max(n.X, r.X) >= 0.5 * n.Width;
            });
        }

        static async Task<int> FirstCharAtAsync(IPdfDocumentHandle handle, int page, PointD corner, PointD middle)
        {
            var index = await handle.GetTextCharIndexAtAsync(page, corner).ConfigureAwait(true);
            return index >= 0 ? index : await handle.GetTextCharIndexAtAsync(page, middle).ConfigureAwait(true);
        }
    }

    private async Task ResolveTextMarkupAsync(int pageIndex, Guid? pageId, RectD rect, TextMarkupKind kind)
    {
        if (_document is not { Kind: DocumentKind.Pdf } document || _engines.PdfEngine is not { } engine || _controller is not { } controller)
        {
            return;
        }

        try
        {
            var handle = engine.GetHandle(document);
            var r = rect.Normalize();
            var start = await handle.GetTextCharIndexAtAsync(pageIndex, new PointD(r.X, r.Bottom)).ConfigureAwait(true);
            var end = await handle.GetTextCharIndexAtAsync(pageIndex, new PointD(r.Right, r.Y)).ConfigureAwait(true);
            IReadOnlyList<RectD> quads;
            if (start >= 0 && end >= 0)
            {
                var first = Math.Min(start, end);
                quads = await handle.GetTextRectsAsync(pageIndex, first, Math.Abs(end - start) + 1).ConfigureAwait(true);
            }
            else
            {
                // The drag did not start or end on a glyph: take the text lines the rectangle touches.
                var length = (await handle.GetPageTextAsync(pageIndex).ConfigureAwait(true)).Length;
                var all = length > 0 ? await handle.GetTextRectsAsync(pageIndex, 0, length).ConfigureAwait(true) : [];
                quads = all.Where(q => q.Normalize().IntersectsWith(r)).ToArray();
            }

            if (quads.Count > 0 && ReferenceEquals(document, _document))
            {
                Execute(controller.CreateTextMarkup(pageIndex, quads, kind, pageId));
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Resolving text for the {Kind} markup failed.", kind);
        }
    }

    // ---------------------------------------------------------------- input

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        UiThread.Guard(() =>
        {
            _logger.LogDebug("Overlay pointer pressed (tool {Tool}, document {HasDocument}, graph {HasGraph}).", _state.Tool, _document is not null, _graph is not null);
            if (_host is null || _document is null || _input is null || !IsInputEnabled)
            {
                return;
            }

            if (_edit is not null)
            {
                if (IsWithin(e.OriginalSource as DependencyObject, _edit.Editor))
                {
                    return;
                }

                EndTextEdit(commit: true);
            }

            var point = e.GetCurrentPoint(_input);
            var device = e.Pointer.PointerDeviceType;
            var overlayOwnsInput = _state.Tool is not (MarkupTool.None or MarkupTool.TextSelection);
            if (device == PointerDeviceType.Touch && !overlayOwnsInput)
            {
                return; // Touch pans and zooms the canvas unless a tool is active.
            }

            if (!point.Properties.IsLeftButtonPressed || point.Properties.IsEraser || IsFromScrollBar(e.OriginalSource as DependencyObject))
            {
                return;
            }

            var screen = ToScreen(point.Position);
            var now = Environment.TickCount64;
            var clicks = now - _lastPressTicks <= DoubleClickMilliseconds && Distance(screen, _lastPressScreen) <= 5 * Scale ? 2 : 1;
            _lastPressTicks = clicks == 2 ? 0 : now;
            _lastPressScreen = screen;

            if (IsRegionTool)
            {
                if (BeginRegion(screen))
                {
                    Capture(e);
                }

                return;
            }

            if (_controller is null || _resolver is null)
            {
                _logger.LogDebug("Overlay press ignored: no tool controller for the current document.");
            }

            if (_controller is not { } controller || _resolver is not { } resolver)
            {
                return;
            }

            if (controller.Tool == OverlayTool.Select && (!overlayOwnsInput || _state.Tool is MarkupTool.Magnify))
            {
                // Without a creation tool, presses reach the overlay only when they land on markup or a handle; anything
                // else keeps its normal meaning (scrolling, link clicks) and simply deselects.
                var onMarkup = controller.HitTester.HitTestHandle(controller.Graph, resolver, screen) is not null
                    || controller.HitTester.HitTestItem(controller.Graph, resolver, screen) is not null;
                if (!onMarkup)
                {
                    if (!controller.Graph.Selection.IsEmpty && !e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
                    {
                        controller.Graph.Selection.Clear();
                    }

                    return;
                }
            }

            controller.CurrentPageIndex = _host.HitTestPage(screen) ?? controller.CurrentPageIndex;
            _logger.LogDebug("Overlay press at {Screen} (page {Page}, tool {Tool}).", screen, controller.CurrentPageIndex, controller.Tool);
            var result = controller.PointerPressed(CreateInput(e, point, screen, clicks));
            if (result.Handled)
            {
                Capture(e);
            }

            Process(result);
        });
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        UiThread.Guard(() =>
        {
            if (_host is null || _input is null || _edit is not null || !IsInputEnabled)
            {
                return;
            }

            var point = e.GetCurrentPoint(_input);
            var screen = ToScreen(point.Position);
            if (_region is { } region && _gesturePointer == e.Pointer.PointerId)
            {
                UpdateRegion(region, screen);
                e.Handled = true;
                return;
            }

            if (_controller is not { } controller)
            {
                return;
            }

            if (controller.IsGestureActive && _gesturePointer == e.Pointer.PointerId)
            {
                Process(controller.PointerMoved(CreateInput(e, point, screen, 1)));
                e.Handled = true;
            }
            else if (e.Pointer.PointerDeviceType != PointerDeviceType.Touch)
            {
                UpdateCursor(controller, screen);
            }
        });
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        UiThread.Guard(() =>
        {
            if (_input is null || _gesturePointer != e.Pointer.PointerId)
            {
                return;
            }

            var point = e.GetCurrentPoint(_input);
            var screen = ToScreen(point.Position);
            ReleaseCapture(e);
            if (_region is { } region)
            {
                UpdateRegion(region, screen);
                EndRegion(region);
                e.Handled = true;
                return;
            }

            if (_controller is { IsGestureActive: true } controller)
            {
                Process(controller.PointerReleased(CreateInput(e, point, screen, 1)));
                e.Handled = true;
            }
        });
    }

    private void OnPointerCanceled(object sender, PointerRoutedEventArgs e)
    {
        UiThread.Guard(() =>
        {
            if (_gesturePointer != e.Pointer.PointerId)
            {
                return;
            }

            _gesturePointer = null;
            _region = null;
            if (_controller is { IsGestureActive: true } controller)
            {
                Process(controller.Cancel());
            }

            Invalidate();
        });
    }

    private void OnPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        UiThread.Guard(() =>
        {
            if (_edit is not null || _controller is not { } controller || !IsInputEnabled || e.OriginalSource is TextBox)
            {
                return;
            }

            if (e.Key == VirtualKey.Escape)
            {
                if (controller.IsGestureActive || _region is not null)
                {
                    _region = null;
                    Process(controller.Cancel());
                    e.Handled = true;
                }
                else if (!controller.Graph.Selection.IsEmpty)
                {
                    controller.Graph.Selection.Clear();
                    e.Handled = true;
                }
                else if (_selection is not null)
                {
                    ClearSelection();
                    e.Handled = true;
                }

                return;
            }

            if (controller.Graph.Selection.IsEmpty || controller.IsGestureActive)
            {
                return;
            }

            var shift = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var step = (shift ? 10 : 1) * Scale;
            (double dx, double dy)? nudge = e.Key switch
            {
                VirtualKey.Left => (-step, 0),
                VirtualKey.Right => (step, 0),
                VirtualKey.Up => (0, -step),
                VirtualKey.Down => (0, step),
                _ => null,
            };
            if (nudge is { } d)
            {
                Execute(controller.Nudge(d.dx, d.dy));
                e.Handled = true;
            }
        });
    }

    private void Capture(PointerRoutedEventArgs e)
    {
        _gesturePointer = e.Pointer.PointerId;
        _input?.CapturePointer(e.Pointer);
        e.Handled = true;
    }

    private void ReleaseCapture(PointerRoutedEventArgs e)
    {
        _gesturePointer = null;
        _input?.ReleasePointerCapture(e.Pointer);
    }

    private PointerInput CreateInput(PointerRoutedEventArgs e, Microsoft.UI.Input.PointerPoint point, PointD screen, int clicks)
    {
        var modifiers = PointerModifiers.None;
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))
        {
            modifiers |= PointerModifiers.Shift;
        }

        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Menu))
        {
            modifiers |= PointerModifiers.Alt;
        }

        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            modifiers |= PointerModifiers.Control;
        }

        var device = e.Pointer.PointerDeviceType switch
        {
            PointerDeviceType.Pen => PointerDeviceKind.Pen,
            PointerDeviceType.Touch => PointerDeviceKind.Touch,
            _ => PointerDeviceKind.Mouse,
        };
        var pressure = device == PointerDeviceKind.Pen && point.Properties.Pressure > 0 ? point.Properties.Pressure : InkPoint.DefaultPressure;
        return new PointerInput(screen, modifiers, pressure, device, clicks);
    }

    private void UpdateCursor(ToolController controller, PointD screen)
    {
        if (_host is null)
        {
            return;
        }

        InputSystemCursorShape? shape;
        if (IsRegionTool)
        {
            shape = InputSystemCursorShape.Cross;
        }
        else if (controller.Tool == OverlayTool.Select && _state.Tool is MarkupTool.None or MarkupTool.TextSelection or MarkupTool.Magnify)
        {
            var onMarkup = _resolver is { } resolver && (controller.HitTester.HitTestHandle(controller.Graph, resolver, screen) is not null
                || controller.HitTester.HitTestItem(controller.Graph, resolver, screen) is not null);
            shape = onMarkup ? MapCursor(controller.GetCursor(screen)) : null;
        }
        else
        {
            shape = MapCursor(controller.GetCursor(screen));
        }

        _host.SetCursor(shape);
    }

    private static InputSystemCursorShape? MapCursor(OverlayCursor cursor) => cursor switch
    {
        OverlayCursor.Move => InputSystemCursorShape.SizeAll,
        OverlayCursor.ResizeNorthSouth => InputSystemCursorShape.SizeNorthSouth,
        OverlayCursor.ResizeEastWest => InputSystemCursorShape.SizeWestEast,
        OverlayCursor.ResizeNorthwestSoutheast => InputSystemCursorShape.SizeNorthwestSoutheast,
        OverlayCursor.ResizeNortheastSouthwest => InputSystemCursorShape.SizeNortheastSouthwest,
        OverlayCursor.Crosshair => InputSystemCursorShape.Cross,
        _ => null,
    };

    private PointD ToScreen(Point dip) => new(dip.X * Scale, dip.Y * Scale);

    private static double Distance(PointD a, PointD b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    private bool IsFromScrollBar(DependencyObject? source)
    {
        for (var node = source; node is not null && !ReferenceEquals(node, _input); node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollBar)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWithin(DependencyObject? source, DependencyObject ancestor)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------- region selection (App-hosted tools)

    private bool BeginRegion(PointD screen)
    {
        if (_host?.HitTestPage(screen) is not { } pageIndex || _host.GetMapper(pageIndex) is not { } mapper)
        {
            return false;
        }

        var kind = _state.Tool switch
        {
            MarkupTool.EllipticalSelection => CoreSelectionKind.Ellipse,
            MarkupTool.LassoSelection => CoreSelectionKind.Lasso,
            MarkupTool.SmartLasso => CoreSelectionKind.SmartLasso,
            _ => CoreSelectionKind.Rectangle,
        };
        _region = new RegionGesture(pageIndex, kind, screen);
        _region.DocumentPoints.Add(mapper.ToDocument(screen));
        _region.DocumentPoints.Add(mapper.ToDocument(screen));
        SetRegionSelection(null);
        Invalidate();
        return true;
    }

    private void UpdateRegion(RegionGesture region, PointD screen)
    {
        if (_host?.GetMapper(region.PageIndex) is not { } mapper)
        {
            return;
        }

        var doc = mapper.ToDocument(screen);
        if (region.Kind is CoreSelectionKind.Lasso or CoreSelectionKind.SmartLasso)
        {
            if (Distance(screen, region.LastScreen) >= 2 * Scale)
            {
                region.DocumentPoints.Add(doc);
                region.LastScreen = screen;
            }
        }
        else
        {
            region.DocumentPoints[1] = doc;
            region.LastScreen = screen;
        }

        Invalidate();
    }

    private void EndRegion(RegionGesture region)
    {
        _region = null;
        var bounds = GetPageContext(region.PageIndex)?.DocumentBounds;
        SelectionMask? mask = region.Kind switch
        {
            CoreSelectionKind.Lasso or CoreSelectionKind.SmartLasso when region.DocumentPoints.Count >= 3
                => new PathSelection([.. region.DocumentPoints], region.Kind),
            CoreSelectionKind.Ellipse => new EllipseSelection(Clamp(RectD.FromPoints(region.DocumentPoints[0], region.DocumentPoints[1]), bounds)),
            CoreSelectionKind.Rectangle => new RectSelection(Clamp(RectD.FromPoints(region.DocumentPoints[0], region.DocumentPoints[1]), bounds)),
            _ => null,
        };

        var minimum = 2 * Scale;
        var screenSize = _host?.GetMapper(region.PageIndex) is { } mapper && mask is not null ? mapper.ToScreen(mask.Bounds) : default;
        if (mask is null || screenSize.Width < minimum || screenSize.Height < minimum)
        {
            SetRegionSelection(null);
        }
        else
        {
            var selectionBounds = bounds is { } b ? mask.Bounds.Intersect(b) : mask.Bounds;
            SetRegionSelection(new OverlaySelection(region.PageIndex, selectionBounds, mask.Kind, mask));
        }

        Invalidate();
    }

    private static RectD Clamp(RectD rect, RectD? bounds)
    {
        var r = rect.Normalize();
        return bounds is { } b && r.IntersectsWith(b) ? r.Intersect(b) : r;
    }

    private void SetRegionSelection(OverlaySelection? selection)
    {
        if (_selection == selection)
        {
            return;
        }

        _selection = selection;
        if (_document?.Payload is ImageDocState image && !_document.IsReadOnly)
        {
            image.ActiveSelection = selection?.Mask;
        }

        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- inline text editing

    private void BeginTextEdit(Guid itemId)
    {
        EndTextEdit(commit: true);
        if (_graph?.Find(itemId) is not { } item || _resolver?.GetPage(item.PageIndex) is not { } page || _host is null)
        {
            return;
        }

        var text = item switch
        {
            TextBoxItem t => t.Text,
            StickyNoteItem n => n.Contents,
            _ => null,
        };
        if (text is null)
        {
            return;
        }

        var screenPerDoc = Math.Sqrt(Math.Abs(page.Mapper.DocumentToScreen.Determinant));
        var editor = new TextBox
        {
            Text = text,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinWidth = 80,
            MinHeight = 32,
            FontSize = item is TextBoxItem tb ? Math.Clamp(tb.FontSize * screenPerDoc / Scale, 8, 96) : 13,
            PlaceholderText = item is StickyNoteItem ? "Note" : "Text",
        };
        if (item is TextBoxItem box)
        {
            editor.FontFamily = new FontFamily(box.FontFamily);
            editor.Foreground = new SolidColorBrush(box.TextColor.ToColor());
            editor.RequestedTheme = ((0.299 * box.TextColor.R) + (0.587 * box.TextColor.G) + (0.114 * box.TextColor.B)) < 128 ? ElementTheme.Light : ElementTheme.Dark; // what is typed can be read whatever the theme of the App is
        }

        editor.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                EndTextEdit(commit: false);
            }
            else if (e.Key == VirtualKey.Enter && Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down))
            {
                e.Handled = true;
                EndTextEdit(commit: true);
            }
        };
        editor.LostFocus += (_, _) => UiThread.Post(() => EndTextEdit(commit: true));
        _edit = new TextEditSession(itemId, editor, text);
        _editorLayer.Children.Add(editor);
        _host.SetOverlayInputActive(true);
        PositionEditor();
        editor.Loaded += (_, _) =>
        {
            editor.Focus(FocusState.Programmatic);
            editor.SelectAll();
        };
    }

    private void PositionEditor()
    {
        if (_edit is not { } edit || _graph?.Find(edit.ItemId) is not { } item || _resolver?.GetPage(item.PageIndex) is not { } page)
        {
            return;
        }

        var scale = Scale;
        var r = page.Mapper.ToScreen(item.Bounds).Normalize();
        double x = r.X / scale, y = r.Y / scale, w = r.Width / scale, h = r.Height / scale;
        if (item is StickyNoteItem)
        {
            x += w + 6;
            w = 240;
            h = 140;
        }

        XamlCanvas.SetLeft(edit.Editor, x);
        XamlCanvas.SetTop(edit.Editor, y);
        edit.Editor.Width = Math.Max(80, w);
        edit.Editor.MinHeight = Math.Max(32, h);
    }

    private void EndTextEdit(bool commit)
    {
        if (_edit is not { } edit)
        {
            return;
        }

        _edit = null;
        _editorLayer.Children.Remove(edit.Editor);
        _host?.SetOverlayInputActive(_state.Tool != MarkupTool.None);
        if (commit && _controller is { } controller && !string.Equals(edit.Editor.Text, edit.OriginalText, StringComparison.Ordinal))
        {
            Execute(controller.CommitText(edit.ItemId, edit.Editor.Text.Replace("\r", "\n", StringComparison.Ordinal)));
        }

        Invalidate();
    }

    // ---------------------------------------------------------------- drawing

    private void OnGraphChanged(object? sender, OverlayChangedEventArgs e)
    {
        Invalidate();
        RequestCanvasHighlightRender();
    }

    private void OnGraphSelectionChanged(object? sender, EventArgs e) => Invalidate();

    /// <summary>Redraws after the overlay's content changed (also the part the canvas draws under the toolbar).</summary>
    private void Invalidate()
    {
        InvalidateView();
        InvalidateCanvasStrip();
    }

    /// <summary>Redraws after a canvas frame moved the pages; that frame already holds the current strip.</summary>
    private void InvalidateView()
    {
        if (!_disposed)
        {
            _canvas.Invalidate();
        }
    }

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        try
        {
            var toDip = Matrix3x2.CreateScale((float)(1 / Scale));
            Draw(args.DrawingSession, toDip, region: null);
            ClearCanvasStrip(args.DrawingSession, toDip);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Drawing the markup overlay failed.");
        }
    }

    /// <summary>Draws the overlay in canvas pixels.</summary>
    /// <param name="ds">The drawing session.</param>
    /// <param name="toDip">Maps canvas pixels to the session's units.</param>
    /// <param name="region">The canvas pixels that are needed, or <see langword="null"/> for all; content outside it is skipped.</param>
    /// <returns>Whether anything was drawn (always <see langword="true"/> without a region).</returns>
    private bool Draw(CanvasDrawingSession ds, Matrix3x2 toDip, RectD? region)
    {
        if (_host is null || _document is null)
        {
            return false;
        }

        var scale = Scale;
        var drawn = region is null;
        ds.Transform = toDip;
        ds.Antialiasing = CanvasAntialiasing.Antialiased;
        ds.TextAntialiasing = CanvasTextAntialiasing.Grayscale;
        drawn |= DrawSearchHits(ds, region);

        void Paint(OverlayPrimitive primitive, double chromeScale)
        {
            if (region is not { } needed || needed.IntersectsWith(OverlayPrimitiveBounds.Get(primitive, chromeScale, scale)))
            {
                DrawPrimitive(ds, primitive, toDip, chromeScale, scale);
                drawn = true;
            }
        }

        if (_graph is { } graph && _resolver is { } resolver)
        {
            foreach (var pageIndex in _host.DisplayedPageIndices)
            {
                if (resolver.GetPage(pageIndex) is not { } page || GetRenderContext(pageIndex) is not { } context)
                {
                    continue;
                }

                var toScreen = page.Mapper.DocumentToScreen;
                foreach (var primitive in Builder.BuildPage(graph, pageIndex, context).Primitives)
                {
                    // Dark-aware highlight fills are screen-blended by the D3D12 canvas (see the CanvasHighlights partial).
                    if (IsDrawnByCanvas(primitive, page.Mapper))
                    {
                        continue;
                    }

                    Paint(OverlayGeometryBuilder.TransformPrimitive(primitive, toScreen), 1);
                }
            }

            if (_controller is { } controller && !controller.Preview.IsEmpty)
            {
                var preview = controller.Preview;
                if (preview.PendingItem is not null && GetRenderContext(preview.PageIndex) is { } previewContext)
                {
                    foreach (var primitive in Builder.BuildPreview(preview with { MarqueeScreenRect = null }, resolver, previewContext).Primitives)
                    {
                        Paint(primitive, 1);
                    }
                }

                if (preview.MarqueeScreenRect is { } marquee && region?.IntersectsWith(marquee.Normalize().Inflate(scale)) != false)
                {
                    drawn = true;
                    var rect = ToRect(marquee.Normalize());
                    ds.FillRectangle(rect, ToColor(OverlayHandle.BoundsColor.WithAlpha(0x26)));
                    ds.DrawRectangle(rect, ToColor(OverlayHandle.BoundsColor), (float)scale);
                }
            }

            foreach (var primitive in Builder.BuildSelectionChrome(graph, resolver).Primitives)
            {
                Paint(primitive, scale);
            }
        }

        if (region is null || RegionSelectionBounds() is { } selected && region.Value.IntersectsWith(selected))
        {
            DrawRegion(ds, scale);
            drawn = true;
        }

        return drawn;
    }

    /// <inheritdoc />
    public void SetSearchHits(IReadOnlyList<PdfSearchHit> hits, int current)
    {
        _searchHits = hits ?? [];
        _currentSearchHit = current;
        Invalidate();
    }

    /// <summary>Tints the search hits on the displayed pages (drawn under the markup); images carry Live Text (OCR) hits on page 0.</summary>
    private bool DrawSearchHits(CanvasDrawingSession ds, RectD? region)
    {
        if (_searchHits.Count == 0 || _host is null || _document?.Payload is not (PdfDocState or ImageDocState))
        {
            return false;
        }

        var drawn = false;

        var displayed = new HashSet<int>(_host.DisplayedPageIndices);
        for (var i = 0; i < _searchHits.Count; i++)
        {
            var hit = _searchHits[i];
            if (!displayed.Contains(hit.PageIndex) || GetPageContext(hit.PageIndex) is not { } page)
            {
                continue;
            }

            var color = ToColor(i == _currentSearchHit ? CurrentSearchHitColor : SearchHitColor);
            foreach (var quad in hit.Quads)
            {
                var rect = page.Mapper.ToScreen(quad).Normalize().Inflate(1);
                if (region?.IntersectsWith(rect) != false)
                {
                    ds.FillRectangle(ToRect(rect), color);
                    drawn = true;
                }
            }
        }

        return drawn;
    }

    /// <summary>Draws one overlay primitive (also used by <see cref="Win2DOverlayRasterizer"/> for Save/Export).</summary>
    /// <param name="ds">The drawing session.</param>
    /// <param name="primitive">The primitive, already in the session's pixel space.</param>
    /// <param name="toDip">The base transform of the session.</param>
    /// <param name="chromeScale">The multiplier for screen-constant stroke widths (chrome), 1 for markup.</param>
    /// <param name="shadowScale">The pixels per DIP used for drop-shadow offsets.</param>
    internal static void DrawPrimitive(CanvasDrawingSession ds, OverlayPrimitive primitive, Matrix3x2 toDip, double chromeScale, double shadowScale)
    {
        switch (primitive)
        {
            case PathPrimitive path:
                DrawPath(ds, path, toDip, chromeScale, shadowScale);
                break;
            case TextPrimitive text:
                DrawText(ds, text, toDip);
                break;
            case MagnifierPrimitive loupe:
                DrawMagnifier(ds, loupe, chromeScale);
                break;
            case HandleGlyph glyph:
                DrawHandle(ds, glyph, chromeScale);
                break;
        }
    }

    private static void DrawPath(CanvasDrawingSession ds, PathPrimitive primitive, Matrix3x2 toDip, double chromeScale, double shadowScale)
    {
        if (primitive.Path.IsEmpty || (primitive.Fill is null && primitive.Stroke is null))
        {
            return;
        }

        using var geometry = BuildGeometry(ds, primitive.Path);
        var opacity = Math.Clamp(primitive.Opacity, 0, 1);
        CanvasStrokeStyle? strokeStyle = null;
        try
        {
            if (primitive.Stroke is { } stroke)
            {
                strokeStyle = CreateStrokeStyle(stroke);
            }

            if (primitive.HasShadow)
            {

                ds.Transform = Matrix3x2.CreateTranslation((float)(1.5 * shadowScale), (float)(2.5 * shadowScale)) * toDip;
                var shadow = Color.FromArgb((byte)(0x50 * opacity), 0, 0, 0);
                if (primitive.Fill is not null)
                {
                    ds.FillGeometry(geometry, shadow);
                }

                if (primitive.Stroke is { } s && strokeStyle is not null)
                {
                    ds.DrawGeometry(geometry, shadow, (float)Math.Max(0.5, s.Width * chromeScale), strokeStyle);
                }

                ds.Transform = toDip;
            }

            if (primitive.Fill is { } fill)
            {
                ds.FillGeometry(geometry, ToColor(fill, opacity, primitive.Blend));
            }

            if (primitive.Stroke is { } line && strokeStyle is not null && line.Width > 0)
            {
                ds.DrawGeometry(geometry, ToColor(line.Color, opacity, primitive.Blend), (float)Math.Max(0.5, line.Width * chromeScale), strokeStyle);
            }
        }
        finally
        {
            strokeStyle?.Dispose();
        }
    }

    private static CanvasStrokeStyle CreateStrokeStyle(OverlayStroke stroke)
    {
        var cap = stroke.LineCap switch
        {
            StrokeLineCap.Flat => CanvasCapStyle.Flat,
            StrokeLineCap.Square => CanvasCapStyle.Square,
            _ => CanvasCapStyle.Round,
        };
        var style = new CanvasStrokeStyle
        {
            StartCap = cap,
            EndCap = cap,
            DashCap = cap,
            LineJoin = stroke.LineJoin switch
            {
                StrokeLineJoin.Miter => CanvasLineJoin.Miter,
                StrokeLineJoin.Bevel => CanvasLineJoin.Bevel,
                _ => CanvasLineJoin.Round,
            },
        };
        if (stroke.DashArray.Count > 0)
        {
            style.CustomDashStyle = [.. stroke.DashArray.Select(d => (float)Math.Max(0.01, d))];
        }

        return style;
    }

    private static CanvasGeometry BuildGeometry(ICanvasResourceCreator resources, OverlayPath path)
    {
        var source = path.Segments.Any(s => s.Kind == PathSegmentKind.ArcTo) ? path.WithArcsAsCubics() : path;
        using var builder = new CanvasPathBuilder(resources);
        builder.SetFilledRegionDetermination(source.FillRule == PathFillRule.EvenOdd ? CanvasFilledRegionDetermination.Alternate : CanvasFilledRegionDetermination.Winding);
        var open = false;
        foreach (var segment in source.Segments)
        {
            switch (segment.Kind)
            {
                case PathSegmentKind.MoveTo:
                    if (open)
                    {
                        builder.EndFigure(CanvasFigureLoop.Open);
                    }

                    builder.BeginFigure(ToVector(segment.Point));
                    open = true;
                    break;
                case PathSegmentKind.LineTo when open:
                    builder.AddLine(ToVector(segment.Point));
                    break;
                case PathSegmentKind.QuadTo when open:
                    builder.AddQuadraticBezier(ToVector(segment.Control1), ToVector(segment.Point));
                    break;
                case PathSegmentKind.CubicTo when open:
                    builder.AddCubicBezier(ToVector(segment.Control1), ToVector(segment.Control2), ToVector(segment.Point));
                    break;
                case PathSegmentKind.Close when open:
                    builder.EndFigure(CanvasFigureLoop.Closed);
                    open = false;
                    break;
                case PathSegmentKind.LineTo or PathSegmentKind.QuadTo or PathSegmentKind.CubicTo:
                    builder.BeginFigure(ToVector(segment.Point));
                    open = true;
                    break;
            }
        }

        if (open)
        {
            builder.EndFigure(CanvasFigureLoop.Open);
        }

        return CanvasGeometry.CreatePath(builder);
    }

    private static void DrawText(CanvasDrawingSession ds, TextPrimitive text, Matrix3x2 toDip)
    {
        if (text.Runs.Count == 0 || text.LayoutSize.Width <= 0 || text.LayoutSize.Height <= 0)
        {
            return;
        }

        var first = text.Runs[0];
        var padding = Math.Max(0, text.Padding);
        var width = (float)Math.Max(1, text.LayoutSize.Width - (2 * padding));
        var height = (float)Math.Max(1, text.LayoutSize.Height - (2 * padding));
        using var format = new CanvasTextFormat
        {
            FontFamily = string.IsNullOrWhiteSpace(first.FontFamily) ? TextBoxItem.DefaultFontFamily : first.FontFamily,
            FontSize = (float)Math.Clamp(first.FontSize, 0.5, 4000),
            WordWrapping = text.WordWrap ? CanvasWordWrapping.Wrap : CanvasWordWrapping.NoWrap,
            HorizontalAlignment = text.Alignment switch
            {
                TextAlignmentKind.Center => CanvasHorizontalAlignment.Center,
                TextAlignmentKind.Right => CanvasHorizontalAlignment.Right,
                _ => CanvasHorizontalAlignment.Left,
            },
        };
        var plain = text.PlainText;
        using var layout = new CanvasTextLayout(ds, plain, format, width, height);
        var opacity = Math.Clamp(text.Opacity, 0, 1);
        var offset = 0;
        foreach (var run in text.Runs)
        {
            if (run.Text.Length > 0)
            {
                layout.SetColor(offset, run.Text.Length, ToColor(run.Color, opacity, OverlayBlendHint.Normal));
                if (run.IsBold)
                {
                    layout.SetFontWeight(offset, run.Text.Length, Microsoft.UI.Text.FontWeights.Bold);
                }

                if (run.IsItalic)
                {
                    layout.SetFontStyle(offset, run.Text.Length, Windows.UI.Text.FontStyle.Italic);
                }

                if (Math.Abs(run.FontSize - first.FontSize) > 0.01)
                {
                    layout.SetFontSize(offset, run.Text.Length, (float)Math.Clamp(run.FontSize, 0.5, 4000));
                }

                offset += run.Text.Length;
            }
        }

        var m = text.LocalToSpace;
        ds.Transform = new Matrix3x2((float)m.M11, (float)m.M12, (float)m.M21, (float)m.M22, (float)m.OffsetX, (float)m.OffsetY) * toDip;
        try
        {
            if (text.ClipToBounds)
            {
                using (ds.CreateLayer(1f, new Rect(0, 0, text.LayoutSize.Width, text.LayoutSize.Height)))
                {
                    ds.DrawTextLayout(layout, (float)padding, (float)padding, Microsoft.UI.Colors.Black);
                }
            }
            else
            {
                ds.DrawTextLayout(layout, (float)padding, (float)padding, Microsoft.UI.Colors.Black);
            }
        }
        finally
        {
            ds.Transform = toDip;
        }
    }

    private static void DrawMagnifier(CanvasDrawingSession ds, MagnifierPrimitive loupe, double chromeScale)
    {
        // Milestone 1 draws the loupe frame (the magnified content needs a canvas read-back and lands with the GPU pass).
        var centre = ToVector(loupe.Center);
        var radius = (float)loupe.Radius;
        ds.FillCircle(centre, radius, Color.FromArgb((byte)(0x18 * loupe.Opacity), 0xFF, 0xFF, 0xFF));
        ds.DrawCircle(centre, radius, Color.FromArgb((byte)(0x60 * loupe.Opacity), 0, 0, 0), (float)(4 * chromeScale));
        ds.DrawCircle(centre, radius, Color.FromArgb((byte)(0xFF * loupe.Opacity), 0xF2, 0xF2, 0xF2), (float)(2.5 * chromeScale));
    }

    private static void DrawHandle(CanvasDrawingSession ds, HandleGlyph glyph, double chromeScale)
    {
        var centre = ToVector(glyph.Position);
        var radius = (float)(glyph.Size * chromeScale / 2);
        var outline = (float)Math.Max(1, chromeScale);
        switch (glyph.Shape)
        {
            case HandleGlyphShape.HollowCircle:
                ds.FillCircle(centre, radius, Microsoft.UI.Colors.White);
                ds.DrawCircle(centre, radius, ToColor(glyph.Fill), outline * 1.5f);
                break;
            case HandleGlyphShape.Diamond:
                using (var builder = new CanvasPathBuilder(ds))
                {
                    builder.BeginFigure(centre + new Vector2(0, -radius));
                    builder.AddLine(centre + new Vector2(radius, 0));
                    builder.AddLine(centre + new Vector2(0, radius));
                    builder.AddLine(centre + new Vector2(-radius, 0));
                    builder.EndFigure(CanvasFigureLoop.Closed);
                    using var diamond = CanvasGeometry.CreatePath(builder);
                    ds.FillGeometry(diamond, ToColor(glyph.Fill));
                    ds.DrawGeometry(diamond, ToColor(glyph.Outline), outline);
                }

                break;
            default:
                ds.FillCircle(centre + new Vector2(0, outline * 0.6f), radius + outline, Color.FromArgb(0x40, 0, 0, 0));
                ds.FillCircle(centre, radius, ToColor(glyph.Fill));
                ds.DrawCircle(centre, radius, ToColor(glyph.Outline), outline);
                break;
        }
    }

    private void DrawRegion(CanvasDrawingSession ds, double scale)
    {
        if (_host is null)
        {
            return;
        }

        int pageIndex;
        CoreSelectionKind kind;
        IReadOnlyList<PointD> points;
        RectD bounds;
        if (_region is { } region)
        {
            pageIndex = region.PageIndex;
            kind = region.Kind;
            points = region.DocumentPoints;
            bounds = RectD.FromPoints(region.DocumentPoints[0], region.DocumentPoints[^1]);
        }
        else if (_selection is { Mask: { } mask } selection)
        {
            pageIndex = selection.PageIndex;
            kind = mask.Kind;
            points = mask is PathSelection path ? path.Points : [];
            bounds = mask.Bounds;
        }
        else if (_selection is { } plain)
        {
            pageIndex = plain.PageIndex;
            kind = CoreSelectionKind.Rectangle;
            points = [];
            bounds = plain.Bounds;
        }
        else
        {
            return;
        }

        if (_host.GetMapper(pageIndex) is not { } mapper)
        {
            return;
        }

        using var builder = new CanvasPathBuilder(ds);
        if (kind is CoreSelectionKind.Lasso or CoreSelectionKind.SmartLasso && points.Count > 1)
        {
            builder.BeginFigure(ToVector(mapper.ToScreen(points[0])));
            foreach (var p in points.Skip(1))
            {
                builder.AddLine(ToVector(mapper.ToScreen(p)));
            }

            builder.EndFigure(_region is null ? CanvasFigureLoop.Closed : CanvasFigureLoop.Open);
        }
        else
        {
            var b = bounds.Normalize();
            PointD[] corners = [new(b.X, b.Y), new(b.Right, b.Y), new(b.Right, b.Bottom), new(b.X, b.Bottom)];
            if (kind == CoreSelectionKind.Ellipse)
            {
                var screen = mapper.ToScreen(b).Normalize();
                using var ellipse = CanvasGeometry.CreateEllipse(ds, (float)(screen.X + (screen.Width / 2)), (float)(screen.Y + (screen.Height / 2)), (float)(screen.Width / 2), (float)(screen.Height / 2));
                DrawMarchingAnts(ds, ellipse, scale);
                return;
            }

            builder.BeginFigure(ToVector(mapper.ToScreen(corners[0])));
            foreach (var c in corners.Skip(1))
            {
                builder.AddLine(ToVector(mapper.ToScreen(c)));
            }

            builder.EndFigure(CanvasFigureLoop.Closed);
        }

        using var geometry = CanvasGeometry.CreatePath(builder);
        DrawMarchingAnts(ds, geometry, scale);
    }

    private static void DrawMarchingAnts(CanvasDrawingSession ds, CanvasGeometry geometry, double scale)
    {
        var width = (float)Math.Max(1, scale);
        ds.FillGeometry(geometry, Color.FromArgb(0x1A, 0x0A, 0x84, 0xFF));
        ds.DrawGeometry(geometry, Microsoft.UI.Colors.White, width);
        using var dashed = new CanvasStrokeStyle { CustomDashStyle = [4f, 4f], DashCap = CanvasCapStyle.Flat };
        ds.DrawGeometry(geometry, Microsoft.UI.Colors.Black, width, dashed);
    }

    private static Vector2 ToVector(PointD p) => new((float)p.X, (float)p.Y);

    private static Rect ToRect(RectD r) => new(r.X, r.Y, Math.Max(0, r.Width), Math.Max(0, r.Height));

    private static Color ToColor(ColorRgba c) => Color.FromArgb(c.A, c.R, c.G, c.B);

    private static Color ToColor(ColorRgba c, double opacity, OverlayBlendHint blend)
    {
        // Win2D has no multiply blend into a transparent overlay surface: highlights use a translucent approximation.
        var alpha = c.A * opacity;
        if (blend == OverlayBlendHint.Multiply && c.A == 255)
        {
            alpha *= MultiplyApproximationAlpha;
        }

        return Color.FromArgb((byte)Math.Clamp(Math.Round(alpha), 0, 255), c.R, c.G, c.B);
    }

    private sealed class RegionGesture(int pageIndex, CoreSelectionKind kind, PointD startScreen)
    {
        public int PageIndex { get; } = pageIndex;

        public CoreSelectionKind Kind { get; } = kind;

        public List<PointD> DocumentPoints { get; } = [];

        public PointD LastScreen { get; set; } = startScreen;
    }

    private sealed record TextEditSession(Guid ItemId, TextBox Editor, string OriginalText);
}
