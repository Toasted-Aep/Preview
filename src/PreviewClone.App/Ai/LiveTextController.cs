using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;
using Windows.Foundation;

namespace PreviewClone.App.Ai;

/// <summary>
/// Live Text on the canvas (M3-DESIGN §3): requests text layers from <see cref="ITextLayerProvider"/> in the background after
/// a document opens (OCR for images and scanned PDF pages, native text otherwise), shows the I-beam over recognised text,
/// drag-selects words across lines in reading order, copies (Ctrl+C), selects all (Ctrl+A on images), underlines data
/// detections on hover and offers the Live Text context menu. It also selects a single PDF image object on click (Remove
/// Background / Alt Text on PDF images, §4–§5). Draws into an adorner layer of the <see cref="CanvasHost"/>; never takes
/// input from markup tools.
/// </summary>
internal sealed class LiveTextController : IDisposable
{
    private const double DragThresholdDips = 3;
    private static readonly ConditionalWeakTable<TextLayer, LayerIndex> Indexes = new();
    private static readonly HashSet<TextLayer> Building = new(ReferenceEqualityComparer.Instance);
    private readonly CanvasHost _canvas;
    private readonly ITextLayerProvider _provider;
    private readonly IPreferencesStore _preferences;
    private readonly IPdfImageObjectEditor? _imageObjects;
    private readonly Func<PreviewDocument, IPdfDocumentHandle?> _pdfHandle;
    private readonly ILogger _logger;
    private readonly Microsoft.UI.Xaml.Controls.Canvas _layer = new();
    private readonly HashSet<(Guid Document, int Page)> _requested = [];
    private readonly Dictionary<(int Page, long Revision), IReadOnlyList<PdfImageObjectInfo>> _imageObjectCache = [];
    private PreviewDocument? _document;
    private CancellationTokenSource? _background;
    private string? _ocrLanguage;
    private TextLayer? _selectionLayer;
    private int _selectionPage = -1;
    private TextRange? _selection;
    private PointD _anchor;
    private Point _pressDip;
    private uint? _dragPointer;
    private bool _dragging;
    private bool _pressOnText;
    private (TextLayer Layer, int Page, TextPosition Word)? _pressOnSelection;
    private (TextLayer Layer, int Page, DataDetection Detection)? _hover;
    private bool _cursorIsIBeam;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="LiveTextController"/> class.</summary>
    /// <param name="canvas">The canvas host.</param>
    /// <param name="provider">The text-layer provider.</param>
    /// <param name="preferences">The preferences store (Live Text on/off).</param>
    /// <param name="imageObjects">The PDF image-object editor (click selection of PDF images), or <see langword="null"/>.</param>
    /// <param name="pdfHandle">Returns the PDF handle of a document.</param>
    /// <param name="logger">The logger.</param>
    public LiveTextController(CanvasHost canvas, ITextLayerProvider provider, IPreferencesStore preferences, IPdfImageObjectEditor? imageObjects, Func<PreviewDocument, IPdfDocumentHandle?> pdfHandle, ILogger logger)
    {
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        _provider = provider ?? throw new ArgumentNullException(nameof(provider));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _imageObjects = imageObjects;
        _pdfHandle = pdfHandle ?? throw new ArgumentNullException(nameof(pdfHandle));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _canvas.AddAdornerLayer(_layer);
        _canvas.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), true);
        _canvas.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnPointerMoved), true);
        _canvas.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(OnPointerReleased), true);
        _canvas.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(OnPointerCaptureLost), true);
        _canvas.PointerExited += (_, _) => UiThread.Guard(() => SetHover(null));
        _canvas.ViewProjected += (_, _) => Redraw();
        _canvas.SizeChanged += (_, _) => Redraw();
        _provider.TextLayerUpdated += OnTextLayerUpdated;
        _ocrLanguage = _preferences.Current.PreferredOcrLanguage;
        _preferences.Changed += OnPreferencesChanged;
    }

    /// <summary>Raised when the text selection or the selected PDF image object changed.</summary>
    public event EventHandler? SelectionChanged;

    /// <summary>Raised when a text layer of the current document arrived (Inspector language / tier, search).</summary>
    public event EventHandler? LayersChanged;

    /// <summary>
    /// Gets or sets the predicate that allows Live Text input (no markup creation tool active, no inline editor). The canvas
    /// keeps its normal meaning when it returns <see langword="false"/>.
    /// </summary>
    public Func<bool>? IsInputAllowed { get; set; }

    /// <summary>Gets or sets the callback that completes the context menu (Copy Subject); receives the document point.</summary>
    public Action<MenuFlyout, int, PointD>? ExtendContextMenu { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether a click opens links, addresses and phone numbers, and selected text can be dragged to
    /// other programs (Quick Look). In the full window a click only selects.
    /// </summary>
    public bool ActsOnClicks { get; set; }

    /// <summary>Gets a value indicating whether Live Text is turned on (Settings › General).</summary>
    public bool IsEnabled => _preferences.Current.LiveTextEnabled;

    /// <summary>Gets a value indicating whether text is selected.</summary>
    public bool HasSelection => _selection is not null && _selectionLayer is not null;

    /// <summary>Gets the selected text, or an empty string.</summary>
    public string SelectedText => _selection is { } range && _selectionLayer is { } layer ? OcrGeometry.GetText(layer, range) : string.Empty;

    /// <summary>Gets the selected PDF image object, or <see langword="null"/>.</summary>
    public PdfImageObjectInfo? SelectedImageObject { get; private set; }

    /// <summary>Shows <paramref name="document"/>: clears the selection and starts the background text-layer pass.</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    public void SetDocument(PreviewDocument? document)
    {
        if (ReferenceEquals(document, _document))
        {
            return;
        }

        _document = document;
        _requested.Clear();
        _imageObjectCache.Clear();
        ClearSelection();
        SetHover(null);
        RestartBackgroundPass();
    }

    /// <summary>Returns the current text layer of a page/frame of the shown document (cached), or <see langword="null"/>.</summary>
    /// <param name="pageIndex">The page or frame index.</param>
    /// <returns>The layer.</returns>
    public TextLayer? GetLayer(int pageIndex)
    {
        if (_document is not { IsDisposed: false } doc || !IsEnabled)
        {
            return null;
        }

        var layer = _provider.TryGetCached(doc, pageIndex);
        if (layer is null && _requested.Add((doc.Id, pageIndex)))
        {
            _ = RequestAsync(doc, pageIndex);
        }

        return layer is null ? null : RedactionTextFilter.Apply(doc, layer); // words under staged redactions never leave the app
    }

    /// <summary>Copies the selected text to the clipboard (Ctrl+C).</summary>
    /// <returns><see langword="true"/> when text was copied.</returns>
    public bool CopySelection()
    {
        var text = SelectedText;
        if (text.Length == 0)
        {
            return false;
        }

        ClipboardWriter.SetText(text);
        return true;
    }

    /// <summary>Selects every recognised word of the shown image frame (Ctrl+A on images).</summary>
    /// <returns><see langword="true"/> when something was selected.</returns>
    public bool SelectAllOnImage()
    {
        if (_document is not { Kind: DocumentKind.Image } doc || GetLayer(FrameIndex(doc)) is not { IsEmpty: false } layer)
        {
            return false;
        }

        SetSelection(layer, FrameIndex(doc), OcrGeometry.SelectAll(layer));
        return true;
    }

    /// <summary>Selects every word of a page (screenshot / test switch and the PDF context menu).</summary>
    /// <param name="pageIndex">The page or frame.</param>
    /// <returns><see langword="true"/> when something was selected.</returns>
    public bool SelectAllOnPage(int pageIndex)
    {
        if (GetLayer(pageIndex) is not { IsEmpty: false } layer)
        {
            return false;
        }

        SetSelection(layer, pageIndex, OcrGeometry.SelectAll(layer));
        return true;
    }

    /// <summary>Selects a word range of a layer (screenshot / test switch <c>--ai select-lines:N</c>).</summary>
    /// <param name="layer">The layer.</param>
    /// <param name="pageIndex">The page or frame the layer belongs to.</param>
    /// <param name="range">The word range in reading order.</param>
    public void SelectRange(TextLayer layer, int pageIndex, TextRange range)
    {
        ArgumentNullException.ThrowIfNull(layer);
        if (layer.IsEmpty)
        {
            return;
        }

        SetSelection(layer, pageIndex, range);
    }

    /// <summary>
    /// Returns the cached text layer of the page or frame on screen (Inspector: recognised language and tier), or
    /// <see langword="null"/> before it was built.
    /// </summary>
    /// <returns>The layer.</returns>
    public TextLayer? GetVisibleLayer() => _document is { } doc ? GetLayer(FrameIndex(doc)) : null;

    /// <summary>Waits until the text layer of a page/frame is available (screenshot switches, Summarize).</summary>
    /// <param name="pageIndex">The page or frame.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The layer, or <see langword="null"/> without a document.</returns>
    public async Task<TextLayer?> WaitForLayerAsync(int pageIndex, CancellationToken ct = default)
    {
        if (_document is not { IsDisposed: false } doc || !IsEnabled)
        {
            return null;
        }

        var layer = await _provider.GetTextLayerAsync(doc, pageIndex, ct).ConfigureAwait(true);
        Redraw();
        return layer is null ? null : RedactionTextFilter.Apply(doc, layer);
    }

    /// <summary>Clears the text and image-object selection.</summary>
    /// <returns><see langword="true"/> when something was selected.</returns>
    public bool ClearSelection()
    {
        var had = _selection is not null || SelectedImageObject is not null;
        _selection = null;
        _selectionLayer = null;
        _selectionPage = -1;
        SelectedImageObject = null;
        if (had)
        {
            Redraw();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        return had;
    }

    /// <summary>Returns the frame (image) or page index the selection lives on, or the current page.</summary>
    /// <param name="document">The document.</param>
    /// <returns>The index.</returns>
    public int FrameIndex(PreviewDocument document)
        => document.Kind == DocumentKind.Image
            ? Math.Clamp(document.ViewState.ActiveIndex, 0, Math.Max(0, (document.Payload as ImageDocState)?.Frames.Count - 1 ?? 0))
            : Math.Max(0, _canvas.CurrentPageIndex);

    /// <summary>Returns the page of the selected image object.</summary>
    public int SelectedImagePage => SelectedImageObject?.Ref.PageIndex ?? -1;

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _background?.Cancel();
        _background?.Dispose();
        _provider.TextLayerUpdated -= OnTextLayerUpdated;
        _preferences.Changed -= OnPreferencesChanged;
    }

    // ---------------------------------------------------------------- background pass

    private void RestartBackgroundPass()
    {
        _background?.Cancel();
        _background?.Dispose();
        _background = null;
        if (_document is not { IsDisposed: false } doc || !IsEnabled || doc.Kind is not (DocumentKind.Pdf or DocumentKind.Image))
        {
            return;
        }

        var cts = _background = new CancellationTokenSource();
        var start = FrameIndex(doc);
        var count = doc.Kind == DocumentKind.Pdf ? (doc.Payload as PdfDocState)?.PageCount ?? 0 : 1;
        _ = RunBackgroundPassAsync(doc, start, count, cts.Token);
    }

    /// <summary>Low-priority pass: the current page first, then the rest in order; cancelled when the document changes.</summary>
    private async Task RunBackgroundPassAsync(PreviewDocument doc, int start, int count, CancellationToken ct)
    {
        try
        {
            await Task.Delay(400, ct).ConfigureAwait(true);
            var order = Enumerable.Range(0, count).OrderBy(i => i < start ? i + count : i).ToArray();
            foreach (var page in order)
            {
                ct.ThrowIfCancellationRequested();
                if (doc.IsDisposed)
                {
                    return;
                }

                await _provider.GetTextLayerAsync(doc, page, ct).ConfigureAwait(true);
                OnLayerArrived(doc, page);
                await Task.Delay(15, ct).ConfigureAwait(true);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogInformation(ex, "The Live Text background pass stopped.");
        }
    }

    private async Task RequestAsync(PreviewDocument doc, int page)
    {
        try
        {
            await _provider.GetTextLayerAsync(doc, page).ConfigureAwait(true);
            OnLayerArrived(doc, page);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Loading the text layer of page {Page} failed.", page);
        }
        finally
        {
            _requested.Remove((doc.Id, page));
        }
    }

    private void OnLayerArrived(PreviewDocument doc, int page)
    {
        if (!ReferenceEquals(doc, _document))
        {
            return;
        }

        _requested.Remove((doc.Id, page));
        if (_provider.TryGetCached(doc, page) is { IsEmpty: false } arrived && RedactionTextFilter.Apply(doc, arrived) is { IsEmpty: false } layer)
        {
            TryIndex(layer); // warm the detections off the UI thread before the first hover
        }

        LayersChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnTextLayerUpdated(object? sender, TextLayerUpdatedEventArgs e) => UiThread.Post(() =>
    {
        if (ReferenceEquals(e.Document, _document))
        {
            LayersChanged?.Invoke(this, EventArgs.Empty);
        }
    });

    private void OnPreferencesChanged(object? sender, PreviewPreferences e) => UiThread.Post(() =>
    {
        var languageChanged = !string.Equals(e.PreferredOcrLanguage, _ocrLanguage, StringComparison.OrdinalIgnoreCase);
        _ocrLanguage = e.PreferredOcrLanguage;
        if (!e.LiveTextEnabled)
        {
            _background?.Cancel();
            ClearSelection();
            SetHover(null);
        }
        else if (languageChanged)
        {
            // The provider dropped the recognised layers: recognise the open document again in the new language.
            ClearSelection();
            SetHover(null);
            RestartBackgroundPass();
            LayersChanged?.Invoke(this, EventArgs.Empty);
        }
        else if (_background is null || _background.IsCancellationRequested)
        {
            RestartBackgroundPass();
        }
    });

    // ---------------------------------------------------------------- input

    private bool InputAllowed(PointerRoutedEventArgs e)
        => !_disposed && _document is not null && IsEnabled && !_canvas.IsPickArmed && (IsInputAllowed?.Invoke() ?? true)
            && e.Pointer.PointerDeviceType != PointerDeviceType.Touch && !IsFromScrollBar(e.OriginalSource as DependencyObject);

    private (int Page, PointD Doc, IDocumentCoordinateMapper Mapper)? Locate(Point dip)
    {
        var scale = _canvas.PixelScale;
        var screen = new PointD(dip.X * scale, dip.Y * scale);
        if (_document is null || _canvas.HitTestPage(screen) is not { } page || _canvas.GetMapper(page) is not { } mapper)
        {
            return null;
        }

        var index = _document.Kind == DocumentKind.Image ? FrameIndex(_document) : page;
        return (index, mapper.ToDocument(screen), mapper);
    }

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (!InputAllowed(e))
        {
            return;
        }

        var point = e.GetCurrentPoint(_canvas);
        var location = Locate(point.Position);
        if (point.Properties.IsRightButtonPressed)
        {
            if (location is { } at && !e.Handled)
            {
                ShowContextMenu(point.Position, at.Page, at.Doc);
                e.Handled = true;
            }

            return;
        }

        if (!point.Properties.IsLeftButtonPressed || e.Handled)
        {
            return; // A markup object or handle took the press.
        }

        _pressDip = point.Position;
        _pressOnText = false;
        _pressOnSelection = null;
        if (location is not { } hit || GetLayer(hit.Page) is not { IsEmpty: false } layer)
        {
            BeginPlainPress(e);
            return;
        }

        var tolerance = 4 / Math.Max(1e-6, PixelsPerDocumentUnit(hit.Mapper));
        var word = OcrGeometry.HitTest(layer, hit.Doc, tolerance);
        if (word is null)
        {
            BeginPlainPress(e);
            return;
        }

        _pressOnText = true;
        _anchor = hit.Doc;
        var isDoubleClick = point.Properties.PointerUpdateKind == PointerUpdateKind.LeftButtonPressed && IsDoubleClick(e);
        if (e.KeyModifiers.HasFlag(Windows.System.VirtualKeyModifiers.Shift) && _selection is { } current && ReferenceEquals(_selectionLayer, layer))
        {
            SetSelection(layer, hit.Page, new TextRange(current.Start, word.Value));
        }
        else if (ActsOnClicks && _selection is { } selected && ReferenceEquals(_selectionLayer, layer) && selected.Contains(word.Value) && !isDoubleClick)
        {
            _pressOnSelection = (layer, hit.Page, word.Value); // a drag takes the text along, a click selects the word
        }
        else if (isDoubleClick)
        {
            SetSelection(layer, hit.Page, new TextRange(new TextPosition(word.Value.Line, 0), new TextPosition(word.Value.Line, layer.Lines[word.Value.Line].Words.Count - 1)));
        }
        else
        {
            SetSelection(layer, hit.Page, new TextRange(word.Value, word.Value));
        }

        SelectImageObject(null);
        _dragPointer = e.Pointer.PointerId;
        _dragging = false;
        _canvas.CapturePointer(e.Pointer);
        e.Handled = true;
    });

    private void BeginPlainPress(PointerRoutedEventArgs e)
    {
        // A press outside text clears the text selection; a click (no drag) on a PDF image selects it on release.
        if (_selection is not null)
        {
            _selection = null;
            _selectionLayer = null;
            _selectionPage = -1;
            Redraw();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }

        _dragPointer = e.Pointer.PointerId;
        _dragging = false;
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (_disposed || _document is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(_canvas);
        if (_dragPointer == e.Pointer.PointerId && point.Properties.IsLeftButtonPressed)
        {
            if (!_dragging && Distance(point.Position, _pressDip) < DragThresholdDips)
            {
                return;
            }

            _dragging = true;
            if (_pressOnSelection is not null)
            {
                _pressOnSelection = null;
                _dragPointer = null;
                _dragging = false;
                _canvas.ReleasePointerCapture(e.Pointer);
                e.Handled = true;
                _ = DragOutAsync(point);
                return;
            }

            if (_pressOnText && _selectionLayer is { } layer && Locate(point.Position) is { } at)
            {
                var focus = at.Page == _selectionPage ? at.Doc : ClampToPage(at, layer);
                if (OcrGeometry.Select(layer, _anchor, focus) is { } range && range != _selection)
                {
                    _selection = range;
                    Redraw();
                    SelectionChanged?.Invoke(this, EventArgs.Empty);
                }

                e.Handled = true;
            }

            return;
        }

        if (!InputAllowed(e) || e.Pointer.PointerDeviceType == PointerDeviceType.Touch)
        {
            SetHover(null);
            return;
        }

        UpdateHover(point.Position);
    });

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e) => UiThread.Guard(() =>
    {
        if (_dragPointer != e.Pointer.PointerId)
        {
            return;
        }

        var wasDrag = _dragging;
        var onText = _pressOnText;
        _dragPointer = null;
        _dragging = false;
        if (onText)
        {
            _canvas.ReleasePointerCapture(e.Pointer);
            e.Handled = true;
            if (_pressOnSelection is { } press)
            {
                _pressOnSelection = null;
                SetSelection(press.Layer, press.Page, new TextRange(press.Word, press.Word));
            }

            if (ActsOnClicks && !wasDrag && _selection is { } clicked && clicked.Start == clicked.End && _selectionLayer is { } on && TryIndex(on)?.DetectionAt(clicked.Start) is { } detection)
            {
                Open(detection);
            }

            return;
        }

        if (!wasDrag && !e.Handled && _document?.Kind == DocumentKind.Pdf && InputAllowed(e) && Locate(e.GetCurrentPoint(_canvas).Position) is { } at)
        {
            _ = SelectImageObjectAtAsync(at.Page, at.Doc);
        }
        else if (SelectedImageObject is not null)
        {
            SelectImageObject(null);
        }
    });

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_dragPointer == e.Pointer.PointerId)
        {
            _dragPointer = null;
            _dragging = false;
        }
    }

    /// <summary>Opens a link in the browser, writes to an address, or calls a number, each with the program the user chose for it.</summary>
    private static void Open(DataDetection detection)
    {
        if (GetTarget(detection) is { } target)
        {
            _ = Windows.System.Launcher.LaunchUriAsync(target);
        }
    }

    /// <summary>Returns what a click on a detection opens, or <see langword="null"/> for nothing.</summary>
    /// <param name="detection">The detection.</param>
    /// <returns>The address.</returns>
    internal static Uri? GetTarget(DataDetection detection)
    {
        var text = detection.Kind switch
        {
            DataDetectionKind.Url => detection.Value,
            DataDetectionKind.Email => "mailto:" + detection.Value,
            DataDetectionKind.PhoneNumber => "tel:" + string.Concat(detection.Value.Where(c => char.IsAsciiDigit(c) || c == '+')),
            _ => null,
        };
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto" or "tel" ? uri : null;
    }

    private async Task DragOutAsync(Microsoft.UI.Input.PointerPoint point)
    {
        var text = SelectedText;
        void OnStarting(UIElement sender, DragStartingEventArgs args)
        {
            args.Data.SetText(text);
            args.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            args.AllowedOperations = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            args.DragUI.SetContentFromDataPackage();
        }

        _canvas.DragStarting += OnStarting;
        try
        {
            await _canvas.StartDragAsync(point);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "The text could not be dragged.");
        }
        finally
        {
            _canvas.DragStarting -= OnStarting;
        }
    }

    private static PointD ClampToPage((int Page, PointD Doc, IDocumentCoordinateMapper Mapper) at, TextLayer layer)
    {
        // Dragging onto another page extends to the last (forwards) or first (backwards) word of the selection page.
        return at.Page > layer.PageIndex ? layer.Lines[^1].Words[^1].Quad.Center : layer.Lines[0].Words[0].Quad.Center;
    }

    private long _lastClickTicks;
    private Point _lastClickDip;

    private bool IsDoubleClick(PointerRoutedEventArgs e)
    {
        var now = Environment.TickCount64;
        var position = e.GetCurrentPoint(_canvas).Position;
        var isDouble = now - _lastClickTicks <= 500 && Distance(position, _lastClickDip) <= 5;
        _lastClickTicks = isDouble ? 0 : now;
        _lastClickDip = position;
        return isDouble;
    }

    private void UpdateHover(Point dip)
    {
        if (Locate(dip) is not { } at || GetLayer(at.Page) is not { IsEmpty: false } layer)
        {
            SetHover(null);
            return;
        }

        var tolerance = 2 / Math.Max(1e-6, PixelsPerDocumentUnit(at.Mapper));
        var overText = OcrGeometry.IsOverText(layer, at.Doc, tolerance);
        if (!overText)
        {
            SetCursor(false);
        }

        if (overText && OcrGeometry.HitTest(layer, at.Doc, tolerance) is { } word)
        {
            var detection = TryIndex(layer)?.DetectionAt(word);
            SetCursor(true, ActsOnClicks && detection is not null && GetTarget(detection) is not null);
            SetHover(detection is null ? null : (layer, at.Page, detection));
        }
        else
        {
            SetHover(null);
        }
    }

    private void SetCursor(bool iBeam, bool isLink = false)
    {
        if (iBeam == _cursorIsIBeam && isLink == _cursorIsHand)
        {
            return;
        }

        (_cursorIsIBeam, _cursorIsHand) = (iBeam, isLink);
        ((IOverlayHost)_canvas).SetCursor(isLink ? InputSystemCursorShape.Hand : iBeam ? InputSystemCursorShape.IBeam : null);
    }

    private bool _cursorIsHand;

    private void SetHover((TextLayer Layer, int Page, DataDetection Detection)? hover)
    {
        if (hover is null && _cursorIsIBeam && !_dragging)
        {
            SetCursor(false);
        }

        if (Equals(hover?.Detection, _hover?.Detection) && ReferenceEquals(hover?.Layer, _hover?.Layer))
        {
            return;
        }

        _hover = hover;
        Redraw();
    }

    private static bool IsFromScrollBar(DependencyObject? source)
    {
        for (var node = source; node is not null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ScrollBar)
            {
                return true;
            }

            if (node is CanvasHost)
            {
                return false;
            }
        }

        return false;
    }

    private static double Distance(Point a, Point b) => Math.Sqrt(((a.X - b.X) * (a.X - b.X)) + ((a.Y - b.Y) * (a.Y - b.Y)));

    private static double PixelsPerDocumentUnit(IDocumentCoordinateMapper mapper)
    {
        var a = mapper.ToScreen(new PointD(0, 0));
        var b = mapper.ToScreen(new PointD(1, 0));
        return a.DistanceTo(b);
    }

    // ---------------------------------------------------------------- selection

    private void SetSelection(TextLayer layer, int page, TextRange? range)
    {
        _selectionLayer = range is null ? null : layer;
        _selectionPage = range is null ? -1 : page;
        _selection = range;
        Redraw();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task SelectImageObjectAtAsync(int page, PointD doc)
    {
        if (_imageObjects is null || _document is not { } document || _pdfHandle(document) is not { } handle)
        {
            return;
        }

        try
        {
            var revision = handle.Revision;
            if (!_imageObjectCache.TryGetValue((page, revision), out var objects))
            {
                objects = await _imageObjects.GetImageObjectsAsync(handle, page).ConfigureAwait(true);
                _imageObjectCache[(page, revision)] = objects;
            }

            if (!ReferenceEquals(document, _document))
            {
                return;
            }

            // Topmost (last painted) image under the click.
            var hit = objects.LastOrDefault(o => o.Quad.Contains(doc));
            SelectImageObject(hit);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Hit-testing PDF images on page {Page} failed.", page);
        }
    }

    private void SelectImageObject(PdfImageObjectInfo? image)
    {
        if (Equals(image, SelectedImageObject))
        {
            return;
        }

        SelectedImageObject = image;
        Redraw();
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    // ---------------------------------------------------------------- context menu

    private void ShowContextMenu(Point dip, int page, PointD doc)
    {
        var flyout = new MenuFlyout();
        var layer = GetLayer(page);
        var tolerance = _canvas.GetMapper(_document?.Kind == DocumentKind.Image ? 0 : page) is { } mapper ? 3 / Math.Max(1e-6, PixelsPerDocumentUnit(mapper)) : 0;
        var word = layer is null ? null : OcrGeometry.HitTest(layer, doc, tolerance);
        if (layer is not null && word is { } w && (_selection is not { } sel || !ReferenceEquals(_selectionLayer, layer) || !sel.Contains(w)))
        {
            // Right-click on an unselected word selects that word (macOS behaviour).
            SetSelection(layer, page, new TextRange(w, w));
        }

        var text = SelectedText;
        var copy = new MenuFlyoutItem { Text = "Copy", IsEnabled = text.Length > 0, Icon = new FontIcon { Glyph = "" } };
        copy.Click += (_, _) => CopySelection();
        flyout.Items.Add(copy);
        if (text.Length > 0)
        {
            var label = text.Length > 24 ? text[..24].TrimEnd() + "…" : text;
            var lookUp = new MenuFlyoutItem { Text = $"Look Up “{label.ReplaceLineEndings(" ")}”", Icon = new FontIcon { Glyph = "" } };
            ToolTipService.SetToolTip(lookUp, "Opens a web search in your default browser");
            var query = text.Length > 200 ? text[..200] : text;
            lookUp.Click += (_, _) => _ = Windows.System.Launcher.LaunchUriAsync(new Uri("https://www.bing.com/search?q=" + Uri.EscapeDataString(query.ReplaceLineEndings(" "))));
            flyout.Items.Add(lookUp);
        }

        if (_selectionLayer is { } selectionLayer && _selection is { } range)
        {
            var detections = TryIndex(selectionLayer)?.DetectionsIn(range).Take(6).ToArray() ?? [];
            if (detections.Length > 0)
            {
                flyout.Items.Add(new MenuFlyoutSeparator());
            }

            foreach (var detection in detections)
            {
                foreach (var item in DetectionItems(detection))
                {
                    flyout.Items.Add(item);
                }
            }
        }

        if (_document?.Kind == DocumentKind.Image || layer is not null)
        {
            var selectAll = new MenuFlyoutItem { Text = "Select All Text", IsEnabled = layer is { IsEmpty: false } };
            selectAll.Click += (_, _) => SelectAllOnPage(page);
            flyout.Items.Add(selectAll);
        }

        ExtendContextMenu?.Invoke(flyout, page, doc);
        flyout.ShowAt(_canvas, new FlyoutShowOptions { Position = dip });
    }

    private static IEnumerable<MenuFlyoutItem> DetectionItems(DataDetection detection)
    {
        MenuFlyoutItem Make(string text, string glyph, Action action)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => action();
            return item;
        }

        var short_ = detection.Text.Length > 32 ? detection.Text[..32] + "…" : detection.Text;
        switch (detection.Kind)
        {
            case DataDetectionKind.Url:
                if (Uri.TryCreate(detection.Value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp))
                {
                    yield return Make($"Open Link {short_}", "", () => _ = Windows.System.Launcher.LaunchUriAsync(uri));
                }

                yield return Make("Copy Link", "", () => ClipboardWriter.SetText(detection.Value));
                break;
            case DataDetectionKind.Email:
                yield return Make($"Copy Address {short_}", "", () => ClipboardWriter.SetText(detection.Value));
                break;
            case DataDetectionKind.PhoneNumber:
                yield return Make($"Copy Phone {short_}", "", () => ClipboardWriter.SetText(detection.Value));
                break;
            case DataDetectionKind.Date:
                yield return Make($"Copy Date {short_}", "", () => ClipboardWriter.SetText(detection.Date?.ToString("d", CultureInfo.CurrentCulture) ?? detection.Text));
                break;
            case DataDetectionKind.Iban:
                yield return Make("Copy IBAN", "", () => ClipboardWriter.SetText(detection.Value));
                break;
        }
    }

    // ---------------------------------------------------------------- drawing

    private void Redraw()
    {
        if (_disposed)
        {
            return;
        }

        _layer.Children.Clear();
        if (_document is null)
        {
            return;
        }

        // The layer is a plain Canvas: clip it to the canvas below the glass toolbar so highlights never paint over the
        // sidebar or the toolbar capsules (content scrolls under the toolbar, where only the glass may show it).
        var top = Math.Clamp(_canvas.TopInset, 0, Math.Max(0, _canvas.ActualHeight));
        _layer.Clip = new RectangleGeometry { Rect = new Rect(0, top, Math.Max(0, _canvas.ActualWidth), Math.Max(0, _canvas.ActualHeight - top)) };

        var scale = _canvas.PixelScale;
        var accent = ThemeResources.Color(_canvas, "SystemAccentColor", Windows.UI.Color.FromArgb(255, 0, 120, 212));
        if (_selection is { } range && _selectionLayer is { } layer && MapperFor(_selectionPage) is { } mapper)
        {
            var fill = new SolidColorBrush(Windows.UI.Color.FromArgb(0x60, accent.R, accent.G, accent.B));
            foreach (var quad in OcrGeometry.ToScreen(OcrGeometry.GetSelectionQuads(layer, range), mapper))
            {
                _layer.Children.Add(Polygon(quad, scale, fill, null, 0));
            }
        }

        if (_hover is { } hover && MapperFor(hover.Page) is { } hoverMapper)
        {
            var stroke = new SolidColorBrush(accent);
            foreach (var position in Index(hover.Layer).WordsOf(hover.Detection))
            {
                var quad = hover.Layer.Lines[position.Line].Words[position.Word].Quad.Transform(hoverMapper.DocumentToScreen);
                _layer.Children.Add(new Line
                {
                    X1 = quad.BottomLeft.X / scale,
                    Y1 = (quad.BottomLeft.Y / scale) + 1,
                    X2 = quad.BottomRight.X / scale,
                    Y2 = (quad.BottomRight.Y / scale) + 1,
                    Stroke = stroke,
                    StrokeThickness = 1.5,
                });
            }
        }

        if (SelectedImageObject is { } image && MapperFor(image.Ref.PageIndex) is { } imageMapper)
        {
            var outline = Polygon(image.Quad.Transform(imageMapper.DocumentToScreen), scale, null, new SolidColorBrush(accent), 2);
            outline.StrokeDashArray = [4, 2];
            _layer.Children.Add(outline);
        }
    }

    private IDocumentCoordinateMapper? MapperFor(int page)
        => _document is null || page < 0 ? null : _canvas.GetMapper(_document.Kind == DocumentKind.Image ? 0 : page);

    private static Polygon Polygon(QuadD screenQuad, double scale, Brush? fill, Brush? stroke, double thickness)
    {
        var polygon = new Polygon { Fill = fill, Stroke = stroke, StrokeThickness = thickness };
        foreach (var p in screenQuad.ToArray())
        {
            polygon.Points.Add(new Point(p.X / scale, p.Y / scale));
        }

        return polygon;
    }

    private static LayerIndex Index(TextLayer layer) => Indexes.GetValue(layer, l => new LayerIndex(l));

    // Data detection runs regexes over a whole page, which can take a while: it is built on the thread pool, and until it is
    // ready hover and the context menu simply offer no detections (the UI thread never waits for it).
    private static LayerIndex? TryIndex(TextLayer layer)
    {
        if (Indexes.TryGetValue(layer, out var index))
        {
            return index;
        }

        lock (Building)
        {
            if (!Building.Add(layer))
            {
                return null;
            }
        }

        _ = Task.Run(() =>
        {
            try
            {
                Index(layer);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"Live Text data detection failed: {ex.Message}");
            }
            finally
            {
                lock (Building)
                {
                    Building.Remove(layer);
                }
            }
        });
        return null;
    }

    /// <summary>Character offsets of every word in a layer's text (words joined by spaces, lines by new lines) and its data detections.</summary>
    private sealed class LayerIndex
    {
        private readonly int[][] _starts;
        private readonly TextLayer _layer;

        public LayerIndex(TextLayer layer)
        {
            _layer = layer;
            _starts = new int[layer.Lines.Count][];
            var text = new System.Text.StringBuilder();
            for (var l = 0; l < layer.Lines.Count; l++)
            {
                if (l > 0)
                {
                    text.Append('\n');
                }

                var words = layer.Lines[l].Words;
                _starts[l] = new int[words.Count];
                for (var w = 0; w < words.Count; w++)
                {
                    if (w > 0)
                    {
                        text.Append(' ');
                    }

                    _starts[l][w] = text.Length;
                    text.Append(words[w].Text);
                }
            }

            Detections = DataDetector.Detect(text.ToString(), CultureInfo.CurrentCulture);
        }

        public IReadOnlyList<DataDetection> Detections { get; }

        public DataDetection? DetectionAt(TextPosition word)
        {
            var (start, end) = Span(word);
            return Detections.FirstOrDefault(d => d.Start < end && d.End > start);
        }

        public IEnumerable<DataDetection> DetectionsIn(TextRange range)
        {
            var (start, _) = Span(range.Start);
            var (_, end) = Span(range.End);
            return Detections.Where(d => d.Start < end && d.End > start);
        }

        public IEnumerable<TextPosition> WordsOf(DataDetection detection)
        {
            for (var l = 0; l < _starts.Length; l++)
            {
                for (var w = 0; w < _starts[l].Length; w++)
                {
                    var (start, end) = Span(new TextPosition(l, w));
                    if (detection.Start < end && detection.End > start)
                    {
                        yield return new TextPosition(l, w);
                    }
                }
            }
        }

        private (int Start, int End) Span(TextPosition position)
        {
            var line = Math.Clamp(position.Line, 0, _starts.Length - 1);
            var word = Math.Clamp(position.Word, 0, _starts[line].Length - 1);
            var start = _starts[line][word];
            return (start, start + _layer.Lines[line].Words[word].Text.Length);
        }
    }
}
