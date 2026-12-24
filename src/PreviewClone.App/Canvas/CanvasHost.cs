using System.ComponentModel;
using System.Collections.Specialized;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Interop;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using Windows.System;

namespace PreviewClone.App.Canvas;

/// <summary>What is visible of a document.</summary>
/// <param name="Zoom">The zoom.</param>
/// <param name="IsFitted">Whether the whole page or picture is visible.</param>
/// <param name="Page">The page in the middle, or -1 for a picture.</param>
/// <param name="X">The place in the middle, from 0 (left) to 1 (right).</param>
/// <param name="Y">The place in the middle, from 0 (top) to 1 (bottom).</param>
internal sealed record CanvasView(double Zoom, bool IsFitted, int Page, double X, double Y);

/// <summary>
/// Canvas host: a <see cref="SwapChainPanel"/> attached to an <see cref="ICanvasRenderer"/> (through
/// <see cref="SwapChainPanelNative"/>), a transparent <see cref="ScrollViewer"/> providing scroll / pan / Ctrl+wheel and
/// pinch zoom, and the overlay layer for the <see cref="IOverlayPresenter"/>. Renders on demand (no busy loop).
/// </summary>
internal sealed partial class CanvasHost : Grid, ICanvasNavigator, IOverlayHost, IDisposable
{
    private static readonly double[] ZoomSteps = [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 1, 1.25, 1.5, 2, 3, 4, 6, 8, 12, 16, 24, 32];

    private readonly SwapChainPanel _panel = new();
    private readonly ScrollViewer _scroller;
    private double _gestureRotationStart;
    private readonly Microsoft.UI.Xaml.Controls.Canvas _extent = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
    private readonly Grid _overlayLayer = new() { IsHitTestVisible = false };
    private readonly ViewportTransform _viewport = new();
    private readonly DocumentCanvasController _controller;
    private readonly EngineServices _engines;
    private readonly IPreferencesStore _preferences;
    private readonly ILogger _logger;
    private ICanvasRenderer? _renderer;
    private IOverlayPresenter? _overlay;
    private PreviewDocument? _document;
    private RectD _visible;
    private double _zoom = 1;
    private double _topInset = 52;
    private int _currentPage;
    private int? _pendingPage;
    private bool _renderQueued;
    private bool _relayoutQueued;
    private bool _disposed;
    private bool _failed;
    private GlassScene _glassScene = GlassScene.Disabled;
    private HdrPresentationState _hdrState = HdrPresentationState.Sdr;
    private Func<PointD, bool>? _pick;
    private Func<int, PointD, bool>? _pagePick;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _luminanceTimer;
    private int _luminancePolls;

    /// <summary>Initializes a new instance of the <see cref="CanvasHost"/> class.</summary>
    /// <param name="engines">The engine services.</param>
    /// <param name="preferences">The preferences store.</param>
    /// <param name="logger">The logger.</param>
    public CanvasHost(EngineServices engines, IPreferencesStore preferences, ILogger logger)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _controller = new DocumentCanvasController(engines, logger);
        _controller.Invalidated += (_, _) => QueueRender();
        _controller.SmoothTextAndLineArt = _preferences.Current.PdfSmoothTextAndLineArt;
        _scroller = new ScrollViewer
        {
            ZoomMode = ZoomMode.Enabled,
            MinZoomFactor = 0.1f,
            MaxZoomFactor = 32f,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollMode = ScrollMode.Auto,
            VerticalScrollMode = ScrollMode.Auto,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsTabStop = true,
            UseSystemFocusVisuals = false,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            Content = _extent,
        };
        Children.Add(_panel);
        Children.Add(_scroller);
        Children.Add(_overlayLayer);
        _scroller.ViewChanging += (_, e) => ApplyView(e.NextView.ZoomFactor, e.NextView.HorizontalOffset, e.NextView.VerticalOffset);
        _scroller.ViewChanged += OnViewChanged;
        _scroller.AddHandler(PointerWheelChangedEvent, new PointerEventHandler(OnWheel), true);
        _scroller.KeyDown += OnScrollerKeyDown;
        _scroller.DirectManipulationStarted += (_, _) =>
        {
            // Two fingers. The scroll viewer says the same when it corrects its view after a zoom that the canvas asked for.
            _isManipulated = true;
            if (!_isZoomPending && Environment.TickCount64 - _askedAt > OwnChange)
            {
                _isAutomatic = false;
            }
        };
        _scroller.DirectManipulationCompleted += (_, _) => _isManipulated = false;
        WatchAltPinch();
        _overlayLayer.PointerWheelChanged += OnOverlayWheel;
        AddHandler(PointerPressedEvent, new PointerEventHandler(OnPickPressed), true);
        EnableRotationGesture();
        SizeChanged += (_, _) => OnSizeOrScaleChanged();
        _panel.CompositionScaleChanged += (_, _) => OnSizeOrScaleChanged();
        ActualThemeChanged += (_, _) => ApplyBackdrop();
        _preferences.Changed += OnPreferencesChanged;
        if (_engines.GpuDeviceProvider is { } gpu)
        {
            gpu.DeviceLost += OnDeviceLost;
        }

        Loaded += (_, _) => EnsureRenderer();
        Initialize3D();
        ApplyBackdrop();
    }

    /// <summary>Raised after each rendered frame, once the viewport and page placement are final (adorner layers re-project).</summary>
    public event EventHandler? ViewProjected;

    /// <summary>Gets a value indicating whether a document-point pick (crosshair) is armed.</summary>
    public bool IsPickArmed => _pick is not null || _pagePick is not null;

    /// <summary>Gets the display rasterization scale (physical pixels per DIP).</summary>
    public double PixelScale => RenderScale;

    /// <summary>Adds an adorner layer (Live Text selection, M3) between the document and the markup overlay; it never takes input.</summary>
    /// <param name="layer">The layer.</param>
    public void AddAdornerLayer(UIElement layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        layer.IsHitTestVisible = false;
        Children.Insert(Children.IndexOf(_overlayLayer), layer);
    }

    /// <summary>
    /// Adds an interactive layer (Form Filling editors, M3) above the markup overlay. The layer takes input only on its own
    /// children when its background is <see langword="null"/>, so scrolling and zooming keep working everywhere else.
    /// </summary>
    /// <param name="layer">The layer.</param>
    public void AddInteractiveLayer(UIElement layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        Children.Insert(Children.IndexOf(_overlayLayer) + 1, layer);
    }

    /// <summary>
    /// Drops the cached tiles of the shown document and re-renders it: the engine changed page content in place (an AcroForm
    /// value written through PDFium) without replacing the payload.
    /// </summary>
    public void InvalidateContent()
    {
        _controller.InvalidateContent();
        Invalidate();
        QueueRender();
    }

    /// <summary>Returns the visible part of the canvas (below the toolbar inset) in document units of a page, or <see langword="null"/>.</summary>
    /// <param name="pageIndex">The page index (0 for images).</param>
    /// <returns>The rectangle, or <see langword="null"/> when the page has no mapper.</returns>
    public RectD? GetVisibleDocumentRect(int pageIndex)
    {
        if (GetMapper(pageIndex) is not { } mapper || ActualWidth <= 0 || ActualHeight <= _topInset)
        {
            return null;
        }

        var scale = RenderScale;
        return mapper.ToDocument(new RectD(0, _topInset * scale, ActualWidth * scale, (ActualHeight - _topInset) * scale));
    }

    /// <summary>Returns where the picture is in this control, or <see langword="null"/> for other documents.</summary>
    /// <returns>The rectangle in DIP.</returns>
    public RectD? GetPictureBounds()
    {
        if (_document?.Payload is not ImageDocState image || GetMapper(ImageFrameIndex) is not { } mapper)
        {
            return null;
        }

        var frame = image.Frames[Math.Clamp(ImageFrameIndex, 0, image.Frames.Count - 1)];
        var screen = mapper.ToScreen(new RectD(0, 0, frame.Width, frame.Height));
        return new RectD(screen.X / RenderScale, screen.Y / RenderScale, screen.Width / RenderScale, screen.Height / RenderScale);
    }

    /// <summary>Raised when no renderer can be created (the message explains why).</summary>
    public event EventHandler<string>? RendererFailed;

    /// <inheritdoc />
    public event EventHandler? CurrentPageChanged;

    /// <inheritdoc />
    public event EventHandler? ZoomChanged;

    /// <summary>Raised when the vertical scroll offset changes (for the toolbar scroll-edge effect).</summary>
    public event EventHandler<double>? ScrollOffsetChanged;

    /// <summary>Raised on the render thread with the per-capsule luminance under the glass (M2 Liquid Glass).</summary>
    public event EventHandler<IReadOnlyList<GlassLuminanceSample>>? GlassLuminanceSampled;

    /// <summary>Raised on the UI thread after the renderer was created or destroyed (device loss, failures).</summary>
    public event EventHandler? RendererChanged;

    /// <summary>Raised when glass geometry owned by the canvas changed (loupes moved, page layout changed).</summary>
    public event EventHandler? GlassGeometryChanged;

    /// <summary>Gets the swap-chain panel (glass capsule bounds are measured relative to it).</summary>
    public UIElement PanelElement => _panel;

    /// <summary>Gets the current HDR presentation state.</summary>
    public HdrPresentationState HdrState => _hdrState;

    /// <summary>Gets the active document.</summary>
    public PreviewDocument? Document => _document;

    /// <inheritdoc />
    public double Zoom => _zoom;

    /// <inheritdoc />
    public int CurrentPageIndex => _currentPage;

    /// <inheritdoc />
    public bool HasRenderer => _renderer is not null;

    /// <inheritdoc />
    PreviewDocument? IOverlayHost.Document => _document;

    /// <inheritdoc />
    ViewportTransform? IOverlayHost.Viewport => _viewport;

    /// <inheritdoc />
    double IOverlayHost.RasterizationScale => RenderScale;

    private double RenderScale => _panel.CompositionScaleX > 0 ? _panel.CompositionScaleX : (XamlRoot?.RasterizationScale ?? 1.0);

    /// <inheritdoc />
    public IReadOnlyList<int> DisplayedPageIndices => _controller.Layout is { } layout
        ? (layout.Mode == PdfLayoutMode.ContinuousScroll ? layout.GetPagesInViewRect(_visible) : layout.VisiblePageIndices)
        : (_document is null ? [] : [ImageFrameIndex]);

    /// <summary>Shows <paramref name="document"/>.</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    public void SetDocument(PreviewDocument? document)
    {
        if (ReferenceEquals(_document, document))
        {
            return;
        }

        Observe(_document, false);
        _document = document;
        Observe(_document, true);
        _controller.SetDocument(document);
        if (Show3D(document))
        {
            // M4: a 3D document draws through the viewport's canvas content; Markup does not apply to it.
            try
            {
                _overlay?.SetDocument(null);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Detaching the overlay from the 3D document failed.");
            }

            QueueRender();
            return;
        }

        _currentPage = Math.Max(0, document?.ViewState.ActiveIndex ?? 0);
        Relayout(keepAnchor: false);
        try
        {
            // After Relayout, so the overlay sees the page and image placement of the new document.
            _overlay?.SetDocument(document);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "The overlay presenter could not show the document; markup is unavailable.");
        }

        if (document is null)
        {
            _scroller.ChangeView(0, 0, 1f, true);
            QueueRender();
            return;
        }

        if (FollowsSize)
        {
            _isZoomPending = false;
            ShowFitted();
            QueueRender();
            return;
        }

        var initial = InitialZoom();
        _isZoomPending = false;
        _isAutomatic = true;
        _pendingPage = _currentPage;
        if (Math.Abs(initial - _zoom) < 0.0001)
        {
            Relayout(keepAnchor: false);
            GoToPage(_currentPage);
            _pendingPage = null;
        }
        else
        {
            _scroller.ChangeView(0, 0, (float)initial, true);
        }

        QueueRender();
    }

    /// <summary>Lets go of what was uploaded for a document, because it is closed or belongs to another window now.</summary>
    /// <param name="document">The document.</param>
    public void ForgetDocument(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (_renderer is null)
        {
            return;
        }

        try
        {
            if (_document is null)
            {
                _renderer.SetScene(CanvasScene.Empty); // a hidden canvas does not render the empty scene itself
            }

            _renderer.ReleaseTiles(document.Payload is PdfDocState pdf ? [document.Id, .. pdf.PageOrder.Select(p => p.Id)] : [document.Id]);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Releasing the tiles of a closed document failed.");
        }
    }

    /// <summary>Returns what is visible, so that another canvas can go on with it.</summary>
    /// <returns>The view, or <see langword="null"/> without a page or a picture (a 3D scene keeps its camera itself).</returns>
    public CanvasView? CaptureView() => !_is3DActive && CaptureAnchor() is { } anchor ? new CanvasView(_zoom, IsFitted(), anchor.Page, anchor.Rx, anchor.Ry) : null;

    /// <summary>Shows the same part of the document as another canvas did, once this one has its size.</summary>
    /// <param name="view">The view.</param>
    public void RestoreView(CanvasView view)
    {
        ArgumentNullException.ThrowIfNull(view);
        _restore = view;
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        _pendingPage = null;
        _isAutomatic = _isZoomPending = false;
        if (_restoreTimer is null)
        {
            // The scroll viewer of a new window does not take a zoom and a place before it was drawn once.
            _restoreTimer = UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(15), isRepeating: true, static host => host.OnRestoreTick());
        }

        _restoreTries = 0;
        MoveTo(view);
        _restoreTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _restoreTimer;
    private int _restoreTries;

    /// <summary>Goes to a view.</summary>
    /// <returns>Whether it was visible already.</returns>
    private bool MoveTo(CanvasView view)
    {
        _scroller.UpdateLayout();
        if (view.IsFitted && view.Page <= 0)
        {
            // The whole picture was visible, in a window of another size.
            view = view with { Zoom = ViewportTransform.ComputeFitZoom(_controller.GetFitSize(0), new SizeD(ActualWidth, Math.Max(1, ActualHeight - _topInset))), X = 0.5, Y = 0.5 };
        }

        var zoom = Math.Clamp(view.Zoom, _scroller.MinZoomFactor, _scroller.MaxZoomFactor);
        if (Math.Abs(_zoom - zoom) > 0.0001 || LayoutZoomChanged())
        {
            _zoom = zoom;
            Relayout(keepAnchor: false);
            _zoom = zoom; // the layout is for this zoom, even when the scroll viewer still has another one
        }

        if (ResolveAnchor((view.Page, view.X, view.Y)) is not { } point)
        {
            return true;
        }

        var (x, y) = (Math.Max(0, (point.X * zoom) - (ActualWidth / 2)), Math.Max(0, (point.Y * zoom) - (ActualHeight / 2)));
        if (Math.Abs(_scroller.ZoomFactor - zoom) < 0.0001 && Math.Abs(_scroller.VerticalOffset - Math.Min(y, _scroller.ScrollableHeight)) < 1.5)
        {
            return true;
        }

        _scroller.ChangeView(x, y, (float)zoom, true);
        return false;
    }

    /// <summary>Returns whether the whole page or picture is visible.</summary>
    /// <returns><see langword="true"/> at the zoom of <see cref="ZoomToFit"/>, or below.</returns>
    public bool IsFitted() => _document is not null && _zoom <= ViewportTransform.ComputeFitZoom(_controller.GetFitSize(_currentPage), new SizeD(ActualWidth, Math.Max(1, ActualHeight - _topInset))) * 1.01;

    /// <summary>Gets the toolbar inset at the top of the canvas in DIPs (content scrolls under the glass toolbar there).</summary>
    public double TopInset => _topInset;

    /// <summary>Sets the toolbar inset at the top of the canvas (content scrolls under it).</summary>
    /// <param name="inset">The inset in DIPs.</param>
    public void SetTopInset(double inset)
    {
        if (Math.Abs(inset - _topInset) > 0.5)
        {
            _topInset = inset;
            Relayout(keepAnchor: true);
        }
    }

    /// <summary>Attaches the overlay presenter (its view sits above the canvas).</summary>
    /// <param name="presenter">The presenter.</param>
    public void AttachOverlay(IOverlayPresenter presenter)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        _overlay = presenter;
        presenter.Attach(this);
        if (presenter.View is { } view)
        {
            _overlayLayer.Children.Add(view);
        }
    }

    /// <summary>Routes pointer input to the overlay (a markup tool is active) or to scrolling.</summary>
    /// <param name="active">Whether a tool is active.</param>
    public void SetOverlayInputActive(bool active) => _overlayLayer.IsHitTestVisible = active && _overlay?.View is not null;

    /// <summary>Shows or hides the white page background under PDF pages (View &gt; Show Document Background).</summary>
    /// <param name="show">Whether to show it.</param>
    public void SetShowPageBackground(bool show)
    {
        _controller.ShowPageBackground = show;
        QueueRender();
    }

    /// <summary>
    /// Sets the Liquid Glass scene drawn by the renderer's glass pass into the same back buffer (M2-DESIGN §2); kept
    /// across renderer re-creation.
    /// </summary>
    /// <param name="scene">The scene.</param>
    public void SetGlassScene(GlassScene scene)
    {
        ArgumentNullException.ThrowIfNull(scene);
        _glassScene = scene;
        try
        {
            _renderer?.SetGlassScene(WithAccent(scene));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Setting the glass scene failed.");
        }

        QueueRender();
    }

    /// <summary>Sets the HDR presentation state (headroom ramped by the window's HDR gate); kept across re-creation.</summary>
    /// <param name="state">The state.</param>
    public void SetHdrState(HdrPresentationState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        if (Equals(state, _hdrState))
        {
            return;
        }

        _hdrState = state;
        try
        {
            _renderer?.SetHdrState(state);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Setting the HDR state failed.");
        }

        QueueRender();
    }

    /// <summary>
    /// Arms a one-shot canvas pick (the Adjust Color gray-point eyedropper): the next primary press on the document is
    /// reported in document coordinates (image pixels) instead of scrolling or starting markup.
    /// </summary>
    /// <param name="onPick">Receives the document point; returns <see langword="true"/> to disarm. <see langword="null"/> disarms.</param>
    public void SetPickHandler(Func<PointD, bool>? onPick)
    {
        _pick = onPick;
        _pagePick = null;
        ProtectedCursor = onPick is null ? null : Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
    }

    /// <summary>
    /// Arms a one-shot document-point pick that also receives the page (M3 Copy Subject: "click the subject"); same rules as
    /// <see cref="SetPickHandler"/>.
    /// </summary>
    /// <param name="onPick">Receives the page (0 for images) and the document point; returns <see langword="true"/> to disarm.
    /// <see langword="null"/> disarms.</param>
    public void SetPagePickHandler(Func<int, PointD, bool>? onPick)
    {
        _pick = null;
        _pagePick = onPick;
        ProtectedCursor = onPick is null ? null : Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Cross);
    }

    /// <summary>Returns the loupe glass capsules of the visible pages in panel DIPs (unique ids).</summary>
    /// <param name="usedIds">Ids already taken by other capsules (updated).</param>
    /// <returns>The capsules.</returns>
    public IReadOnlyList<GlassCapsule> GetLoupeCapsules(ISet<int> usedIds)
    {
        ArgumentNullException.ThrowIfNull(usedIds);
        if (_document?.Overlay is not PreviewClone.Overlay.OverlaySceneGraph graph || graph.Items.Count == 0)
        {
            return [];
        }

        var scale = RenderScale;
        var viewport = new RectD(0, 0, ActualWidth * scale, ActualHeight * scale);
        var result = new List<GlassCapsule>();
        foreach (var page in DisplayedPageIndices)
        {
            if (GetMapper(page) is not { } mapper)
            {
                continue;
            }

            foreach (var capsule in PreviewClone.Overlay.Geometry.OverlayGlassGeometry.CreateLoupeCapsules(graph, page, mapper, viewport, usedIds))
            {
                // Overlay geometry is in canvas pixels; glass bounds are panel DIPs.
                var b = capsule.BoundsDips;
                result.Add(capsule with { BoundsDips = new RectD(b.X / scale, b.Y / scale, b.Width / scale, b.Height / scale), CornerRadius = capsule.CornerRadius / scale });
            }
        }

        return result;
    }

    /// <summary>Scrolls the canvas to a vertical offset in DIPs (content then passes under the toolbar row).</summary>
    /// <param name="offsetY">The offset.</param>
    public void ScrollToVerticalOffset(double offsetY) => _scroller.ChangeView(null, Math.Max(0, offsetY), null, true);

    /// <summary>Moves keyboard focus to the canvas.</summary>
    public void FocusCanvas()
    {
        if (_is3DActive && _viewport3D is { } viewport)
        {
            viewport.Focus();
            return;
        }

        _scroller.Focus(FocusState.Programmatic);
    }

    /// <inheritdoc />
    public void ZoomIn()
    {
        if (_is3DActive)
        {
            _viewport3D?.ZoomIn();
            return;
        }

        SetZoom(ZoomSteps.FirstOrDefault(z => z > _zoom * 1.01, ZoomSteps[^1]));
    }

    /// <inheritdoc />
    public void ZoomOut()
    {
        if (_is3DActive)
        {
            _viewport3D?.ZoomOut();
            return;
        }

        SetZoom(ZoomSteps.LastOrDefault(z => z < _zoom * 0.99, ZoomSteps[0]));
    }

    /// <summary>
    /// Gets or sets a value indicating whether the picture or page is fitted again when the canvas changes its size, until the user
    /// zooms (Quick Look). The full window keeps its zoom.
    /// </summary>
    public bool FollowsSize { get; set; }

    /// <summary>Gets or sets a value indicating whether small pictures are enlarged when they are fitted.</summary>
    public bool EnlargesPictures { get; set; }

    /// <summary>Gets the zoom of 100 %: one pixel of a picture for each pixel of the screen, or a page in its real size.</summary>
    public double ActualSizeZoom => _document?.Kind == DocumentKind.Image
        ? _preferences.Current.ImageScale100Mode == ScaleMode.PhysicalSize ? UnitConverter.DipsPerInch / _controller.ImageDpi() : 1.0 / RenderScale
        : _preferences.Current.PdfScale100Mode == ScaleMode.PhysicalSize ? UnitConverter.DipsPerInch / UnitConverter.PointsPerInch : 1.0;

    /// <summary>Gets a value indicating whether more of the document exists than is visible, so that it can be moved.</summary>
    public bool CanPan => !_is3DActive && _document is not null && (_scroller.ScrollableWidth > 0.5 || _scroller.ScrollableHeight > 0.5);

    /// <summary>Raised when two fingers zoomed while Alt was held; the argument tells whether the zoom was 100 % before.</summary>
    public event EventHandler<bool>? AltPinched;

    /// <summary>Moves the document with the pointer.</summary>
    /// <param name="x">How far to the right.</param>
    /// <param name="y">How far down.</param>
    public void PanBy(double x, double y)
    {
        _isAutomatic = _isZoomPending = false;
        _scroller.ChangeView(_scroller.HorizontalOffset - x, _scroller.VerticalOffset - y, null, true);
    }

    private void WatchAltPinch()
    {
        float? before = null;
        _scroller.DirectManipulationStarted += (_, _) => before = IsAltDown() ? _scroller.ZoomFactor : null;
        _scroller.DirectManipulationCompleted += (_, _) =>
        {
            if (before is { } zoom && Math.Abs(_scroller.ZoomFactor - zoom) > zoom * 0.02f)
            {
                AltPinched?.Invoke(this, Math.Abs(zoom - ActualSizeZoom) <= ActualSizeZoom * 0.01);
            }

            before = null;
        };

        static bool IsAltDown() => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(Windows.System.VirtualKey.Menu).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
    }

    /// <summary>Shows the picture or the current page as it is shown when it opens.</summary>
    public void ShowFitted()
    {
        if (_is3DActive || _document is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var zoom = Math.Clamp(InitialZoom(), _scroller.MinZoomFactor, _scroller.MaxZoomFactor);
        _isAutomatic = true;
        _pendingPage = _currentPage;
        WaitForZoom(zoom, null);
    }

    /// <summary>
    /// Shows a zoom. A scroll viewer takes it over with one of the next frames, or not at all before it was drawn once with its size
    /// and content, although it may say that it did. So the canvas draws the zoom at once, and asks again until the scroll viewer has it.
    /// </summary>
    /// <param name="zoom">The zoom.</param>
    /// <param name="centre">The point of the content in the middle of the window, or <see langword="null"/> for the start.</param>
    private void WaitForZoom(double zoom, PointD? centre)
    {
        (_pendingZoom, _pendingCentre, _isZoomPending) = (zoom, centre, true);
        _zoom = zoom;
        Relayout(keepAnchor: centre is not null);
        ChangeZoom();
        if (_zoomTimer is null)
        {
            _zoomTimer = UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(15), isRepeating: true, static host => host.OnZoomTick());
        }

        _zoomTries = 0;
        _zoomTimer.Start();
    }

    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _zoomTimer;
    private const int OwnChange = 200; // ms
    private long _askedAt = -OwnChange;
    private bool _isManipulated;
    private double _pendingZoom;
    private PointD? _pendingCentre;
    private bool _isZoomPending;
    private bool _isAutomatic; // the zoom is the one of the App, not one of the user

    /// <summary>Gets a value indicating whether the scroll viewer has the zoom it was asked for.</summary>
    private bool HasZoom => Math.Abs(_scroller.ZoomFactor - _pendingZoom) <= 0.0001;

    private void ChangeZoom()
    {
        var (x, y) = PendingOffset();
        _askedAt = Environment.TickCount64;
        _scroller.ChangeView(x, y, (float)_pendingZoom, true);
    }

    /// <summary>Returns where the view will be with the pending zoom.</summary>
    private (double X, double Y) PendingOffset()
    {
        var (x, y) = _pendingCentre is { } centre ? ((centre.X * _pendingZoom) - (ActualWidth / 2), (centre.Y * _pendingZoom) - (ActualHeight / 2))
            : _document?.Kind == DocumentKind.Pdf && _controller.GetPageRect(_pendingPage ?? _currentPage) is { } rect ? (0, (rect.Y * _pendingZoom) - _topInset - 16)
            : (0, 0);
        return (Clamp(x, _controller.ContentSize.Width, ActualWidth), Clamp(y, _controller.ContentSize.Height, ActualHeight));

        double Clamp(double offset, double content, double window) => Math.Clamp(offset, 0, Math.Max(0, (content * _pendingZoom) - window));
    }

    private void EndPendingZoom()
    {
        _isZoomPending = false;
        ApplyScroller();
        if (LayoutZoomChanged())
        {
            Relayout(keepAnchor: _pendingPage is null);
        }

        if (_pendingPage is { } page)
        {
            _pendingPage = null;
            GoToPage(page);
        }
    }

    private void ApplyScroller()
    {
        if (_isZoomPending && !HasZoom)
        {
            var (x, y) = PendingOffset();
            ApplyView(_pendingZoom, x, y);
        }
        else
        {
            ApplyView(_scroller.ZoomFactor, _scroller.HorizontalOffset, _scroller.VerticalOffset);
        }
    }
    private int _zoomTries;

    /// <inheritdoc />
    public void ZoomToFit()
    {
        if (_is3DActive)
        {
            _viewport3D?.ZoomToFit();
            return;
        }

        if (_document is null)
        {
            return;
        }

        var fit = _controller.GetFitSize(_currentPage);
        var zoom = ViewportTransform.ComputeFitZoom(fit, new SizeD(ActualWidth, Math.Max(1, ActualHeight - _topInset)));
        _pendingPage = _currentPage;
        SetZoom(zoom);
    }

    /// <inheritdoc />
    void ICanvasNavigator.ActualSize() => ZoomToActualSize();

    /// <summary>Zooms to 100 % honouring the 100 % scale preference.</summary>
    public void ZoomToActualSize()
    {
        if (_is3DActive)
        {
            // M4-DESIGN §6: Zoom to Fit takes the 2D Actual Size slot (Ctrl+0) for 3D documents.
            _viewport3D?.ZoomToFit();
            return;
        }

        if (_document is null)
        {
            return;
        }

        SetZoom(ActualSizeZoom);
    }

    /// <inheritdoc />
    public void ZoomToRect(RectD viewRect)
    {
        if (viewRect.IsEmpty)
        {
            return;
        }

        _isAutomatic = _isZoomPending = false;
        var zoom = Math.Clamp(Math.Min(ActualWidth / viewRect.Width, (ActualHeight - _topInset) / viewRect.Height) * 0.92, _scroller.MinZoomFactor, _scroller.MaxZoomFactor);
        var centre = new PointD(viewRect.X + (viewRect.Width / 2), viewRect.Y + (viewRect.Height / 2));
        _scroller.ChangeView(Math.Max(0, (centre.X * zoom) - (ActualWidth / 2)), Math.Max(0, (centre.Y * zoom) - (ActualHeight / 2)), (float)zoom, false);
    }

    /// <summary>Zooms to a rectangle in document coordinates of a page (Zoom to Selection).</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="documentRect">The rectangle in document space.</param>
    public void ZoomToDocumentRect(int pageIndex, RectD documentRect)
    {
        if (_controller.GetMapper(pageIndex, _viewport) is not { } mapper)
        {
            return;
        }

        var screen = mapper.ToScreen(documentRect);
        var a = _viewport.ToView(new PointD(screen.X, screen.Y));
        var b = _viewport.ToView(new PointD(screen.Right, screen.Bottom));
        ZoomToRect(RectD.FromPoints(a, b));
    }

    /// <inheritdoc />
    public void SetSearchHits(IReadOnlyList<PreviewClone.Core.Abstractions.Pdf.PdfSearchHit> hits, int current) => _overlay?.SetSearchHits(hits, current);

    /// <inheritdoc />
    public void GoToPage(int pageIndex)
    {
        if (_document?.Payload is not PdfDocState pdf || pdf.PageCount == 0)
        {
            return;
        }

        pageIndex = Math.Clamp(pageIndex, 0, pdf.PageCount - 1);
        var changedSpread = _document.ViewState.ActiveIndex != pageIndex;
        _document.ViewState.ActiveIndex = pageIndex;
        if (_controller.Layout is { Mode: not PdfLayoutMode.ContinuousScroll })
        {
            Relayout(keepAnchor: false);
            _scroller.ChangeView(null, 0, null, true);
        }
        else if (_isZoomPending)
        {
            _pendingPage = pageIndex;
            _pendingCentre = null;
            ApplyScroller();
        }
        else if (_controller.GetPageRect(pageIndex) is { } rect)
        {
            _scroller.ChangeView(null, Math.Max(0, (rect.Y * _zoom) - _topInset - 16), null, !changedSpread || Math.Abs(pageIndex - _currentPage) > 3);
        }

        SetCurrentPage(pageIndex);
    }

    /// <inheritdoc />
    public void RotateView(double degrees)
    {
        _viewport.RotationCenter = new PointD(_visible.X + (_visible.Width / 2), _visible.Y + (_visible.Height / 2));
        _viewport.CanvasRotationDegrees = (_viewport.CanvasRotationDegrees + degrees) % 360;
        QueueRender();
    }

    /// <summary>
    /// Two-finger view rotation: DirectManipulation keeps pan and pinch-zoom (ManipulationModes.System) while the
    /// rotation component, which the ScrollViewer never consumes, raises ManipulationDelta on the content. The view
    /// follows the fingers live and snaps to the nearest quarter turn when the gesture ends.
    /// </summary>
    private void EnableRotationGesture()
    {
        try
        {
            _extent.ManipulationMode = ManipulationModes.System | ManipulationModes.Rotate | ManipulationModes.RotateInertia;
        }
        catch (ArgumentException ex)
        {
            _logger.LogInformation(ex, "Two-finger view rotation is unavailable on this system.");
            return;
        }

        _extent.ManipulationStarted += (_, _) => _gestureRotationStart = _viewport.CanvasRotationDegrees;
        _extent.ManipulationDelta += (_, e) =>
        {
            if (_document is not null && Math.Abs(e.Delta.Rotation) > 0.01)
            {
                RotateView(e.Delta.Rotation);
            }
        };
        _extent.ManipulationCompleted += (_, _) =>
        {
            var current = _viewport.CanvasRotationDegrees;
            if (_document is null || Math.Abs(current - _gestureRotationStart) < 0.01)
            {
                return;
            }

            var snapped = Math.Round(current / 90.0) * 90.0;
            RotateView(snapped - current);
        };
    }

    /// <inheritdoc />
    public void Invalidate()
    {
        if (!_relayoutQueued)
        {
            _relayoutQueued = true;
            DispatcherQueue.TryEnqueue(() => UiThread.Guard(() =>
            {
                _relayoutQueued = false;
                Relayout(keepAnchor: true);
            }));
        }
    }

    /// <inheritdoc />
    public IDocumentCoordinateMapper? GetMapper(int pageIndex) => _controller.GetMapper(pageIndex, _viewport);

    /// <inheritdoc />
    public int? HitTestPage(PointD screenPoint)
        => _document?.Kind == DocumentKind.Image ? ImageFrameIndex : _controller.HitTest(_viewport.ToView(screenPoint));

    /// <inheritdoc />
    public void RequestRender() => QueueRender();

    /// <inheritdoc />
    UIElement? IOverlayHost.InputElement => this;

    /// <inheritdoc />
    void IOverlayHost.SetCursor(Microsoft.UI.Input.InputSystemCursorShape? shape)
        => ProtectedCursor = shape is { } s ? Microsoft.UI.Input.InputSystemCursor.Create(s) : null;

    /// <inheritdoc />
    void IOverlayHost.RevealPage(int pageIndex)
    {
        if (_document?.Kind == DocumentKind.Pdf && pageIndex != _currentPage)
        {
            GoToPage(pageIndex);
        }
        else
        {
            RevealImageFrame(pageIndex);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _luminanceTimer?.Stop();
        _zoomTimer?.Stop();
        Observe(_document, false);
        _preferences.Changed -= OnPreferencesChanged;
        if (_engines.GpuDeviceProvider is { } gpu)
        {
            gpu.DeviceLost -= OnDeviceLost;
        }

        DestroyRenderer();
        Dispose3D();
        _controller.Dispose();
    }

    private double InitialZoom()
    {
        var available = new SizeD(Math.Max(1, ActualWidth), Math.Max(1, ActualHeight - _topInset));
        var fit = _controller.GetFitSize(_currentPage);
        if (_document?.Kind == DocumentKind.Pdf)
        {
            var widthFit = (available.Width - 48) / Math.Max(1, fit.Width - 32);
            var pageFit = ViewportTransform.ComputeFitZoom(fit, available);
            return Math.Clamp(Math.Max(pageFit, Math.Min(widthFit, 1.5)), 0.1, 4);
        }

        return Math.Clamp(Math.Min(EnlargesPictures ? 32 : 1.0 / RenderScale, FollowsSize ? ViewportTransform.ComputeFitZoom(fit, available, 0) * 0.999999 : ViewportTransform.ComputeFitZoom(fit, available, 8)), 0.01, 32);
    }

    private void SetZoom(double zoom)
    {
        _isAutomatic = false;
        zoom = Math.Clamp(zoom, _scroller.MinZoomFactor, _scroller.MaxZoomFactor);
        if (Math.Abs(zoom - _scroller.ZoomFactor) < 0.0001 && !_isZoomPending)
        {
            return;
        }

        WaitForZoom(zoom, new PointD(_visible.X + (_visible.Width / 2), _visible.Y + (_visible.Height / 2)));
    }

    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e)
    {
        ApplyScroller();
        if (e.IsIntermediate && _isManipulated && !_isZoomPending && !HasZoom && Environment.TickCount64 - _askedAt > OwnChange)
        {
            _isAutomatic = false; // the gesture began right after a zoom of the canvas, but this change is the user's
        }

        if (e.IsIntermediate || (_isZoomPending && !HasZoom))
        {
            return;
        }

        if (_isZoomPending)
        {
            EndPendingZoom();
            return;
        }

        if (FollowsSize && _isAutomatic && !HasZoom)
        {
            WaitForZoom(_pendingZoom, null); // a zoom that was asked for earlier came late
            return;
        }

        if (_pendingPage is not null || LayoutZoomChanged())
        {
            Relayout(keepAnchor: _pendingPage is null);
        }

        if (_pendingPage is { } page)
        {
            _pendingPage = null;
            GoToPage(page);
        }
    }

    private double _layoutZoom = 1;
    private CanvasView? _restore;
    private ColorRgba? _backdropOverride;

    /// <summary>Gives the canvas a backdrop of its own, for example black in full screen.</summary>
    /// <param name="color">The colour, or <see langword="null"/> for the one of the preferences.</param>
    public void SetBackdropOverride(ColorRgba? color)
    {
        if (_backdropOverride != color)
        {
            _backdropOverride = color;
            ApplyBackdrop();
        }
    }

    private bool LayoutZoomChanged() => Math.Abs(_layoutZoom - _zoom) > 0.0001;

    private void ApplyView(double zoom, double horizontalOffset, double verticalOffset)
    {
        _zoom = Math.Max(0.01, zoom);
        var width = Math.Max(1, ActualWidth);
        var height = Math.Max(1, ActualHeight);
        var contentW = _controller.ContentSize.Width * _zoom;
        var contentH = _controller.ContentSize.Height * _zoom;
        var x0 = contentW < width ? (width - contentW) / 2 : -horizontalOffset;
        var y0 = contentH < height ? (height - contentH) / 2 : -verticalOffset;
        var scale = RenderScale;
        _viewport.RasterizationScale = scale;
        _viewport.Zoom = _zoom;
        _viewport.Pan = new PointD(x0, y0);
        _visible = Math.Abs(_viewport.CanvasRotationDegrees) > 0.01
            ? new RectD(0, 0, _controller.ContentSize.Width, _controller.ContentSize.Height)
            : new RectD(-x0 / _zoom, -y0 / _zoom, width / _zoom, height / _zoom);
        ScrollOffsetChanged?.Invoke(this, verticalOffset);
        ZoomChanged?.Invoke(this, EventArgs.Empty);
        if (_controller.Layout is { Mode: PdfLayoutMode.ContinuousScroll })
        {
            SetCurrentPage(_controller.GetCurrentPage(_visible));
        }

        QueueRender();
    }

    private void SetCurrentPage(int page)
    {
        if (page != _currentPage)
        {
            _currentPage = page;
            if (_document is { Kind: DocumentKind.Pdf } doc && doc.ViewState.ActiveIndex != page)
            {
                doc.ViewState.ActiveIndex = page;
            }

            CurrentPageChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Recomputes the layout; when <paramref name="keepAnchor"/> the content under the viewport centre stays put.</summary>
    private void Relayout(bool keepAnchor)
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var anchor = keepAnchor ? CaptureAnchor() : null;
        _controller.UpdateLayout(new SizeD(ActualWidth, ActualHeight), _zoom, _topInset);
        _layoutZoom = _zoom;
        _extent.Width = _controller.ContentSize.Width;
        _extent.Height = _controller.ContentSize.Height;
        _scroller.UpdateLayout();
        if (anchor is { } a && ResolveAnchor(a) is { } point && _isZoomPending)
        {
            _pendingCentre = _pendingCentre is null ? null : point;
        }
        else if (anchor is { } b && ResolveAnchor(b) is { } place)
        {
            _scroller.ChangeView(Math.Max(0, (place.X * _zoom) - (ActualWidth / 2)), Math.Max(0, (place.Y * _zoom) - (ActualHeight / 2)), null, true);
        }

        ApplyScroller();
    }

    private (int Page, double Rx, double Ry)? CaptureAnchor()
    {
        if (_visible.IsEmpty || _document is null)
        {
            return null;
        }

        var centre = new PointD(_visible.X + (_visible.Width / 2), _visible.Y + (_visible.Height / 2));
        RectD? rect = _document.Kind == DocumentKind.Image
            ? _controller.ImagePlacement
            : _controller.GetPageRect(_controller.HitTest(centre) ?? _currentPage);
        if (rect is not { IsEmpty: false } r)
        {
            return null;
        }

        return (_document.Kind == DocumentKind.Image ? -1 : _controller.HitTest(centre) ?? _currentPage, (centre.X - r.X) / r.Width, (centre.Y - r.Y) / r.Height);
    }

    private PointD? ResolveAnchor((int Page, double Rx, double Ry) anchor)
    {
        RectD? rect = anchor.Page < 0 ? _controller.ImagePlacement : _controller.GetPageRect(anchor.Page);
        return rect is { IsEmpty: false } r ? new PointD(r.X + (anchor.Rx * r.Width), r.Y + (anchor.Ry * r.Height)) : null;
    }

    private void OnSizeOrScaleChanged()
    {
        ResizeRenderer();
        Relayout(keepAnchor: true);
        if (FollowsSize && _isAutomatic)
        {
            ShowFitted();
        }

        _viewport3D?.OnResized();
        if (_restore is { } view)
        {
            RestoreView(view);
        }
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            _isAutomatic = _isZoomPending = false; // the scroll viewer zooms by itself
        }

        if (_controller.Layout is not { Mode: not PdfLayoutMode.ContinuousScroll } || e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            return;
        }

        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        var atBottom = _scroller.VerticalOffset >= _scroller.ScrollableHeight - 1;
        var atTop = _scroller.VerticalOffset <= 1;
        if (delta < 0 && atBottom)
        {
            StepPage(1);
        }
        else if (delta > 0 && atTop)
        {
            StepPage(-1);
        }
    }

    private void OnOverlayWheel(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(this).Properties.MouseWheelDelta;
        if (e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control))
        {
            SetZoom(_zoom * (delta > 0 ? 1.1 : 1 / 1.1));
        }
        else
        {
            _scroller.ChangeView(null, Math.Max(0, _scroller.VerticalOffset - delta), null, true);
        }

        e.Handled = true;
    }

    private void OnScrollerKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_controller.Layout is null)
        {
            return;
        }

        var paged = _controller.Layout.Mode != PdfLayoutMode.ContinuousScroll;
        switch (e.Key)
        {
            case VirtualKey.Right when paged:
            case VirtualKey.PageDown when paged:
                StepPage(1);
                e.Handled = true;
                break;
            case VirtualKey.Left when paged:
            case VirtualKey.PageUp when paged:
                StepPage(-1);
                e.Handled = true;
                break;
            case VirtualKey.Home:
                GoToPage(0);
                e.Handled = true;
                break;
            case VirtualKey.End:
                GoToPage(_controller.PageCount - 1);
                e.Handled = true;
                break;
        }
    }

    private void StepPage(int direction)
    {
        var step = _controller.Layout is { Mode: PdfLayoutMode.TwoPages } ? 2 : 1;
        var target = Math.Clamp(_currentPage + (direction * step), 0, Math.Max(0, _controller.PageCount - 1));
        if (target != _currentPage)
        {
            GoToPage(target);
        }
    }

    private void Observe(PreviewDocument? document, bool subscribe)
    {
        if (document is null)
        {
            return;
        }

        if (subscribe)
        {
            document.PropertyChanged += OnDocumentChanged;
            document.ViewState.PropertyChanged += OnViewStateChanged;
            if (document.Payload is PdfDocState pdf)
            {
                pdf.PageOrder.CollectionChanged += OnPagesChanged;
            }
            else if (document.Payload is ImageDocState image)
            {
                image.Frames.CollectionChanged += OnPagesChanged;
                image.PropertyChanged += OnImageStateChanged;
            }

            if (document.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph)
            {
                graph.Changed += OnOverlayGraphChanged;
            }
        }
        else
        {
            document.PropertyChanged -= OnDocumentChanged;
            document.ViewState.PropertyChanged -= OnViewStateChanged;
            if (document.Payload is PdfDocState pdf)
            {
                pdf.PageOrder.CollectionChanged -= OnPagesChanged;
            }
            else if (document.Payload is ImageDocState image)
            {
                image.Frames.CollectionChanged -= OnPagesChanged;
                image.PropertyChanged -= OnImageStateChanged;
            }

            if (document.Overlay is PreviewClone.Overlay.OverlaySceneGraph graph)
            {
                graph.Changed -= OnOverlayGraphChanged;
            }
        }
    }

    private void OnDocumentChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PreviewDocument.Payload))
        {
            UiThread.Post(() =>
            {
                // A reload (Revert, redaction save) replaces the payload: observe the new one and drop stale tiles.
                if (_document is { } current)
                {
                    Observe(current, false);
                    Observe(current, true);
                }

                _controller.InvalidateContent();
                Invalidate();
            });
        }
    }

    private void OnViewStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(PdfViewState.UseDarkAppearance))
        {
            UiThread.Post(QueueRender);
            return;
        }

        if (e.PropertyName == nameof(PdfViewState.LayoutMode) || (e.PropertyName == nameof(DocumentViewState.ActiveIndex) && _document?.Kind == DocumentKind.Image))
        {
            UiThread.Post(() =>
            {
                Relayout(keepAnchor: false);
                if (_document?.Kind == DocumentKind.Pdf)
                {
                    GoToPage(_currentPage);
                }
            });
        }
    }

    private void OnPagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => UiThread.Post(() =>
    {
        Invalidate();
        if (FollowsSize && _isAutomatic && _document?.Kind == DocumentKind.Image)
        {
            ShowFitted(); // cropped or turned
        }
    });

    private void OnImageStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ImageDocState.Adjustments) or nameof(ImageDocState.GainMap) or nameof(ImageDocState.PeakHeadroom) or nameof(ImageDocState.IsHdrContent))
        {
            UiThread.Post(QueueRender);
        }
    }

    private void OnOverlayGraphChanged(object? sender, EventArgs e) => UiThread.Post(() => GlassGeometryChanged?.Invoke(this, EventArgs.Empty));

    private void OnPickPressed(object sender, PointerRoutedEventArgs e)
    {
        if ((_pick is null && _pagePick is null) || _document is null)
        {
            return;
        }

        UiThread.Guard(() =>
        {
            var point = e.GetCurrentPoint(this);
            if (!point.Properties.IsLeftButtonPressed && point.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse)
            {
                return;
            }

            var scale = RenderScale;
            var screen = new PointD(point.Position.X * scale, point.Position.Y * scale);
            if (HitTestPage(screen) is not { } page || GetMapper(page) is not { } mapper)
            {
                return;
            }

            e.Handled = true;
            var document = mapper.ToDocument(screen);
            if (_pagePick is { } pagePick ? pagePick(page, document) : _pick!(document))
            {
                SetPickHandler(null);
            }
        });
    }

    private void OnPreferencesChanged(object? sender, PreviewPreferences e) => UiThread.Post(() =>
    {
        ApplyBackdrop();
        if (_controller.SmoothTextAndLineArt != e.PdfSmoothTextAndLineArt)
        {
            // The tile hash includes the setting, so new tiles are requested on the next render.
            _controller.SmoothTextAndLineArt = e.PdfSmoothTextAndLineArt;
            QueueRender();
        }
    });

    private void OnDeviceLost(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        _logger.LogWarning("The GPU device was lost; recreating the canvas renderer.");
        DestroyRenderer();
        _failed = false;
        EnsureRenderer();
    });

    private void EnsureRenderer()
    {
        if (_renderer is not null || _disposed || _failed)
        {
            return;
        }

        var factory = _engines.CanvasRendererFactory;
        if (factory is null)
        {
            _failed = true;
            RendererFailed?.Invoke(this, "No canvas renderer is registered in this build, so documents can’t be drawn.");
            return;
        }

        try
        {
            _renderer = factory.Create();
            _renderer.SwapChainChanged += OnSwapChainChanged;
            _renderer.GlassLuminanceSampled += OnRendererGlassLuminance;
            _renderer.SetHdrState(_hdrState);
            _renderer.SetGlassScene(WithAccent(_glassScene));
            SwapChainPanelNative.SetSwapChain(_panel, _renderer.SwapChainHandle);
            Apply3DContent();
            ApplyBackdrop();
            ResizeRenderer();
            QueueRender();
            _logger.LogInformation("Canvas renderer created ({Mode}).", _renderer.OutputMode);
            RendererChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Creating the canvas renderer failed.");
            DestroyRenderer();
            _failed = true;
            RendererFailed?.Invoke(this, $"Direct3D 12 could not be initialised ({ex.Message}).");
        }
    }

    private void DestroyRenderer()
    {
        if (_renderer is null)
        {
            return;
        }

        _renderer.SwapChainChanged -= OnSwapChainChanged;
        _renderer.GlassLuminanceSampled -= OnRendererGlassLuminance;
        try
        {
            SwapChainPanelNative.SetSwapChain(_panel, 0);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Detaching the swap chain failed.");
        }

        Detach3DContent();
        _renderer.Dispose();
        _renderer = null;
        _renderQueued = false; // nobody answers any more
        RendererChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnRendererGlassLuminance(object? sender, IReadOnlyList<GlassLuminanceSample> samples) => GlassLuminanceSampled?.Invoke(this, samples);

    private void OnSwapChainChanged(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        if (_renderer is not null)
        {
            try
            {
                SwapChainPanelNative.SetSwapChain(_panel, _renderer.SwapChainHandle);
                QueueRender();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Re-attaching the swap chain failed.");
            }
        }
    });

    private void ResizeRenderer()
    {
        if (_renderer is null || ActualWidth <= 0 || ActualHeight <= 0)
        {
            return;
        }

        var sx = _panel.CompositionScaleX > 0 ? _panel.CompositionScaleX : 1f;
        var sy = _panel.CompositionScaleY > 0 ? _panel.CompositionScaleY : 1f;
        try
        {
            _renderer.Resize(Math.Max(1, (int)Math.Round(ActualWidth * sx)), Math.Max(1, (int)Math.Round(ActualHeight * sy)), sx, sy);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Resizing the canvas renderer failed.");
        }

        QueueRender();
    }

    private void ApplyBackdrop()
    {
        var preference = _preferences.Current.WindowBackdropColor;
        var color = _backdropOverride is { } own ? own : preference == PreviewPreferences.Default.WindowBackdropColor
            ? ThemeResources.Color(this, "CanvasBackdropColor", ActualTheme == ElementTheme.Dark ? Microsoft.UI.ColorHelper.FromArgb(255, 0x1E, 0x1E, 0x1E) : Microsoft.UI.ColorHelper.FromArgb(255, 0xEC, 0xEC, 0xEC)).ToColorRgba()
            : preference;
        Background = new SolidColorBrush(color.ToColor());
        try
        {
            _renderer?.SetBackdropColor(color);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Setting the backdrop colour failed.");
        }

        QueueRender();
    }

    private void QueueRender()
    {
        if (_renderQueued || _disposed)
        {
            return;
        }

        _renderQueued = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () => UiThread.Guard(RenderNow));
    }

    private void RenderNow()
    {
        if (!_disposed && _renderer is { } renderer && renderer.MustWait(() => DispatcherQueue.TryEnqueue(() => UiThread.Guard(RenderNow))))
        {
            return; // still queued
        }

        _renderQueued = false;
        if (_disposed)
        {
            return;
        }

        var scene = WithOverlayStrip(WithCanvasHighlights(_controller.BuildScene(_viewport, _visible)));
        if (_renderer is not null)
        {
            try
            {
                _renderer.SetScene(scene);
                _renderer.RenderFrame();
                ScheduleLuminancePoll();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Rendering a canvas frame failed; recreating the renderer.");
                DestroyRenderer();
                EnsureRenderer();
            }
        }

        _overlay?.OnViewChanged();
        ViewProjected?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Stamps the Windows accent colour on a scene that does not carry one (accent-filled capsules such as the active
    /// Markup button use it; GlassScene.AccentColor).
    /// </summary>
    private GlassScene WithAccent(GlassScene scene)
        => scene.AccentColor is not null
            ? scene
            : scene with { AccentColor = ThemeResources.Color(this, "SystemAccentColor", Microsoft.UI.ColorHelper.FromArgb(255, 0x00, 0x78, 0xD4)).ToColorRgba() with { A = 255 } };

    /// <summary>
    /// Rendering is on demand, so the glass pass's luminance readbacks of the last frame are delivered by polling the
    /// renderer on short ticks until none is in flight (icon colours then follow the final frame).
    /// </summary>
    private void ScheduleLuminancePoll()
    {
        if (_renderer is null || !_glassScene.Enabled)
        {
            return;
        }

        _luminancePolls = 0;
        if (_luminanceTimer is null)
        {
            _luminanceTimer = UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(16), isRepeating: true, static host => host.OnLuminanceTick());
        }

        _luminanceTimer.Start();
    }

    private void OnLuminanceTick()
    {
        var pending = false;
        try
        {
            pending = _renderer is { } renderer && !_disposed && renderer.PollGlassLuminance();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Polling the glass luminance failed.");
        }

        if (!pending || ++_luminancePolls > 30)
        {
            _luminanceTimer?.Stop();
        }
    }

    private void OnZoomTick()
    {
        if (_disposed || !_isZoomPending || _document is null || _is3DActive || ++_zoomTries > 80 || HasZoom)
        {
            _zoomTimer!.Stop();
            if (!_disposed && !_is3DActive && _isZoomPending)
            {
                EndPendingZoom();
            }

            _isZoomPending = false;
            return;
        }

        _scroller.UpdateLayout();
        ChangeZoom();
    }

    private void OnRestoreTick()
    {
        if (_disposed || _document is null || _is3DActive || _restore is not { } pending || ++_restoreTries > 60 || MoveTo(pending))
        {
            _restore = null;
            _restoreTimer?.Stop();
        }
    }
}
