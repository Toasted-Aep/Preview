using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Ai;
using PreviewClone.App.Canvas;
using PreviewClone.App.Glass;
using PreviewClone.App.Hdr;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Overlay;
using PreviewClone.App.Services;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// PDF documents, pictures and 3D scenes, with the canvas, the HDR gate, the Liquid Glass and the Live Text of the full window. The
/// window has one of them and shows one document after the other in it.
/// </summary>
internal sealed partial class DocumentViewer : QuickLookViewer
{
    private readonly ShellViewModel _shell;
    private readonly DocumentService _documents;
    private readonly PasswordPrompt _prompt;
    private readonly EngineServices _engines;
    private readonly ILogger _logger;
    private readonly Grid _root = new();
    private readonly HdrWindowGate _hdr;
    private readonly LiveTextController? _liveText;
    private DispatcherQueueTimer? _animation;
    private readonly AiShell? _ai;
    private int _loops;
    private FileStamp _stamp;

    /// <summary>Initializes a new instance of the <see cref="DocumentViewer"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="shell">The window's documents.</param>
    /// <param name="hwnd">The window.</param>
    /// <param name="prompt">Asks for a password.</param>
    /// <param name="glass">The glass of the window.</param>
    public DocumentViewer(IServiceProvider services, ShellViewModel shell, nint hwnd, PasswordPrompt prompt, D3D12GlassSurfaceHost? glass)
    {
        _shell = shell;
        _prompt = prompt;
        _documents = services.GetRequiredService<DocumentService>();
        _logger = services.GetRequiredService<ILogger<DocumentViewer>>();
        var engines = _engines = services.GetRequiredService<EngineServices>();
        _ai = services.GetService<AiShell>();
        var preferences = services.GetRequiredService<IPreferencesStore>();
        Canvas = new CanvasHost(engines, preferences, services.GetRequiredService<ILogger<CanvasHost>>()) { FollowsSize = true };
        _root.Children.Add(Canvas);
        Presenter = (services.GetService<IOverlayPresenterFactory>() ?? new NullOverlayPresenterFactory()).Create();
        Canvas.AttachOverlay(Presenter);
        Presenter.SetToolState(shell.Markup.ToolState);
        Presenter.IsInputEnabled = false;
        shell.Markup.ToolStateChanged += OnToolStateChanged;
        Canvas.RendererFailed += (_, message) => _logger.LogError("Quick Look cannot draw: {Message}", message);
        Canvas.CurrentPageChanged += (_, _) =>
        {
            ShowPageNumber();
            OnChanged();
        };
        Canvas.ZoomChanged += (_, _) => OnChanged();
        Canvas.ScrollOffsetChanged += (_, offset) =>
        {
            glass?.SetCanvasScrollOffset(offset);
            ShowPageNumber();
        };
        BuildOverlays();
        Canvas.SetTopInset(QuickLookPeekWindow.TitleBarHeight);
        glass?.AttachCanvas(Canvas);
        _hdr = new HdrWindowGate(hwnd, engines.HdrDisplayService, services.GetRequiredService<HdrStatusBoard>(), services.GetRequiredService<ILogger<HdrWindowGate>>(), Canvas.SetHdrState);
        _hdr.SetAllowed(shell.IsHdrDisplayAllowed);
        _hdr.Start();
        if (services.GetService<ITextLayerProvider>() is { } provider)
        {
            _liveText = new LiveTextController(Canvas, provider, preferences, services.GetService<IPdfImageObjectEditor>(), engines.GetPdfHandle, services.GetRequiredService<ILogger<LiveTextController>>())
            {
                IsInputAllowed = () => shell.Markup.ToolState.Tool is MarkupTool.None or MarkupTool.TextSelection && !IsAltDown(), // Alt and a click is for the zoom
                ActsOnClicks = true,
                ExtendContextMenu = AddCopySubject,
            };
        }

        Canvas.AltPinched += (_, wasActualSize) => ZoomTo(!wasActualSize);

        // After Live Text, which keeps the presses on text for itself.
        Canvas.PointerPressed += OnPanPressed;
        Canvas.PointerMoved += OnPanMoved;
        Canvas.PointerReleased += (_, e) => EndPan(e.Pointer);
        Canvas.PointerCaptureLost += (_, _) => _panFrom = null;
    }

    private Windows.Foundation.Point? _panFrom;

    private static bool IsAltDown() => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void ZoomTo(bool isActualSize)
    {
        if (isActualSize)
        {
            ZoomToActualSize();
        }
        else
        {
            ZoomToFit();
        }
    }

    /// <summary>The mouse moves a picture or page that is larger than the window. Fingers do that by themselves.</summary>
    private void OnPanPressed(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Canvas);
        if (!e.Handled && !_isMarkedUp && e.Pointer.PointerDeviceType != PointerDeviceType.Touch && point.Properties.IsLeftButtonPressed && Canvas.CanPan && !IsAltDown() && !IsInScrollBar(e.OriginalSource as DependencyObject))
        {
            _panFrom = Canvas.CapturePointer(e.Pointer) ? point.Position : null;
        }
    }

    private void OnPanMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_panFrom is { } from)
        {
            var at = e.GetCurrentPoint(Canvas).Position;
            Canvas.PanBy(at.X - from.X, at.Y - from.Y);
            _panFrom = at;
        }
    }

    private void EndPan(Pointer pointer)
    {
        if (_panFrom is not null)
        {
            _panFrom = null;
            Canvas.ReleasePointerCapture(pointer);
        }
    }

    private static bool IsInScrollBar(DependencyObject? element)
    {
        while (element is not (null or CanvasHost))
        {
            if (element is Microsoft.UI.Xaml.Controls.Primitives.ScrollBar)
            {
                return true;
            }

            element = VisualTreeHelper.GetParent(element);
        }

        return false;
    }

    /// <summary>Quick Look floats above the window of its files: a picture with HDR shows it, although the keyboard is still there.</summary>
    /// <param name="isInFront">Whether it is above all others.</param>
    public void SetInFront(bool isInFront) => _hdr.SetFloating(isInFront);

    /// <summary>Gets the canvas.</summary>
    public CanvasHost Canvas { get; }

    /// <summary>Gets the markup layer.</summary>
    public IOverlayPresenter Presenter { get; }

    /// <summary>Gets the Live Text of the canvas.</summary>
    public LiveTextController? LiveText => _liveText;

    /// <summary>Gets the file that is shown, or was shown last.</summary>
    public string Path => _path;

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override bool ExtendsUnderTitleBar => true;

    /// <inheritdoc />
    public override bool KeepsShape => true;

    /// <inheritdoc />
    public override bool CanZoom => _shell.HasDocument;

    /// <inheritdoc />
    public override bool IsActualSize => Math.Abs(Canvas.Zoom - Canvas.ActualSizeZoom) <= Canvas.ActualSizeZoom * 0.01;

    /// <inheritdoc />
    public override bool CanGrow => _shell.ActiveDocument?.Kind != DocumentKind.Image;

    /// <inheritdoc />
    public override SizeD NaturalSize => _shell.ActiveDocument?.Payload switch
    {
        ImageDocState { Frames.Count: > 0 } image => new SizeD(image.PixelWidth / Canvas.PixelScale, image.PixelHeight / Canvas.PixelScale),
        PdfDocState { PageCount: > 0 } pdf => pdf.GetEffectiveGeometry(pdf.PageOrder[0]).DisplaySizePoints,
        null => default,
        _ => new SizeD(1000, 700),
    };

    /// <inheritdoc />
    public override string Detail => _shell.ActiveDocument is { } document
        ? $"{document.Kind} {document.DisplayName} page {Canvas.CurrentPageIndex + 1} zoom {Canvas.Zoom:0.###} fitted {Canvas.IsFitted()} frame {document.ViewState.ActiveIndex} animated {_animation?.IsRunning == true}{(Canvas.GetPictureBounds() is { } b ? $" at {b.X:0},{b.Y:0} {b.Width:0}x{b.Height:0}" : string.Empty)}{OverlayDetail}"
        : string.Empty;

    /// <summary>Opens a file and shows it instead of the one before.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancels it: the user went on to another file.</param>
    /// <returns><see langword="false"/> when the user did not give the password.</returns>
    public async Task<bool> OpenAsync(string path, CancellationToken ct)
    {
        var stamp = FileStamp.Of(path);
        var document = await _documents.OpenFileAsync(path, _prompt, ct);
        if (document is null)
        {
            return false;
        }

        if (ct.IsCancellationRequested)
        {
            await document.DisposeAsync();
            ct.ThrowIfCancellationRequested();
        }

        if (document.ViewState is PdfViewState pages)
        {
            pages.LayoutMode = PdfLayoutMode.ContinuousScroll; // a look at a file begins at its first page, whatever Preview remembers
            pages.ActiveIndex = 0;
        }

        StopAnimation();
        CloseOverlays();
        (_path, _stamp) = (path, stamp);
        await ShowAsync(document);
        return true;
    }

    /// <summary>Returns whether another program wrote the file since it was read. The document would write over that.</summary>
    /// <returns><see langword="true"/> when size or time are different.</returns>
    public bool HasFileChanged() => _stamp != FileStamp.Of(_path);

    /// <summary>The document was just written: from now on this is the file it knows.</summary>
    public void RememberFile() => _stamp = FileStamp.Of(_path);

    /// <summary>Lets go of the document. The canvas stays ready for the next one.</summary>
    /// <returns>A task for the release.</returns>
    public Task CloseAsync()
    {
        StopAnimation();
        CloseOverlays();
        return ShowAsync(null);
    }

    /// <summary>Shows the documents of the session again after they changed hands.</summary>
    public void Refresh()
    {
        var document = _shell.ActiveDocument;
        Canvas.SetDocument(document);
        Presenter.SetDocument(document);
        _hdr.SetDocument(document);
        _liveText?.SetDocument(document);
        OnChanged();
    }

    /// <inheritdoc />
    public override void OnShown()
    {
        // The window has the shape of the document only now.
        Canvas.UpdateLayout();
        Canvas.ShowFitted();
        StartAnimation();
        OpenOverlays();
    }

    /// <inheritdoc />
    public override void OnHidden()
    {
        StopAnimation();
        StopMotion();
        ShowControls(false);
    }

    /// <inheritdoc />
    public override void ZoomIn() => Canvas.ZoomIn();

    /// <inheritdoc />
    public override void ZoomOut() => Canvas.ZoomOut();

    /// <inheritdoc />
    public override void ZoomToFit()
    {
        if (_shell.ActiveDocument?.Kind == DocumentKind.Scene3D)
        {
            Canvas.ZoomToFit();
        }
        else
        {
            Canvas.ShowFitted();
        }
    }

    /// <inheritdoc />
    public override void ZoomToActualSize() => Canvas.ZoomToActualSize();

    /// <inheritdoc />
    public override bool Copy() => _liveText?.CopySelection() == true;

    /// <summary>Stops an animated picture on the frame that is visible, for example while it is marked up.</summary>
    public void StopAnimation() => _animation?.Stop();

    /// <summary>Stops everything that moves or floats, because the user marks the document up.</summary>
    public void StopOverlays()
    {
        StopAnimation();
        StopMotion();
        ShowControls(false);
        _isMarkedUp = true;
        Presenter.IsInputEnabled = true;
        UpdateBadge();
    }

    /// <summary>
    /// Plays an animated picture. The engine has every frame as a picture with its time, so that showing one after the other is all
    /// there is to do; the full window lists the same frames in its sidebar.
    /// </summary>
    public void StartAnimation()
    {
        if (_shell.ActiveDocument is not { Payload: ImageDocState { IsMultiFrame: true } image } || !image.Frames.Any(f => f.FrameDelay is not null))
        {
            return;
        }

        if (_animation is null)
        {
            _animation = UiThread.CreateTimer(this, TimeSpan.Zero, isRepeating: false, static viewer => viewer.ShowNextFrame());
        }

        _loops = 0;
        _animation.Interval = DelayOf(image, _shell.ActiveDocument.ViewState.ActiveIndex);
        _animation.Start();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        StopAnimation();
        CloseOverlays();
        _shell.Markup.ToolStateChanged -= OnToolStateChanged;
        _liveText?.Dispose();
        _hdr.Dispose();
        Canvas.Dispose();
        Presenter.Dispose();
    }

    /// <summary>Browsers show frames without a time, or with one under 20 ms, for 100 ms; files are made for that.</summary>
    private static TimeSpan DelayOf(ImageDocState image, int index)
        => image.Frames[Math.Clamp(index, 0, image.Frames.Count - 1)].FrameDelay is { TotalMilliseconds: >= 20 } delay ? delay : TimeSpan.FromMilliseconds(100);

    private async Task ShowAsync(PreviewDocument? document)
    {
        var before = _shell.ActiveDocument;
        var release = _shell.ShowOnlyAsync(document);
        Refresh();
        if (before is not null && !ReferenceEquals(before, document))
        {
            Canvas.ForgetDocument(before);
        }

        await release;
    }

    private void ShowNextFrame()
    {
        if (_shell.ActiveDocument is not { Payload: ImageDocState { IsMultiFrame: true } image } document)
        {
            return;
        }

        var next = document.ViewState.ActiveIndex + 1;
        if (next >= image.Frames.Count)
        {
            next = 0;
            if (image.LoopCount > 0 && ++_loops >= image.LoopCount)
            {
                return; // the file says how often it repeats; it ends on the last frame
            }
        }

        document.ViewState.ActiveIndex = next;
        _animation!.Interval = DelayOf(image, next);
        _animation.Start();
    }

    private void OnToolStateChanged(object? sender, MarkupToolState state)
    {
        Presenter.SetToolState(state);
        Canvas.SetOverlayInputActive(state.Tool != MarkupTool.None);
    }
}
