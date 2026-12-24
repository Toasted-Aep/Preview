using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using Windows.System;

namespace PreviewClone.App.Scene3D;

/// <summary>
/// Input tool plugged into the 3D viewport ahead of navigation (selection and gizmo drags, M4-DESIGN §7). Positions are in
/// physical viewport pixels.
/// </summary>
internal interface IScene3DViewportTool
{
    /// <summary>Handles a press; return <see langword="true"/> to take the drag (navigation then ignores it).</summary>
    /// <param name="view">The active document view.</param>
    /// <param name="pixel">The pointer position.</param>
    /// <param name="modifiers">The keyboard modifiers.</param>
    /// <returns>Whether the tool handled the press.</returns>
    bool OnPressed(Scene3DDocumentView view, PointD pixel, VirtualKeyModifiers modifiers);

    /// <summary>Continues a drag the tool took.</summary>
    /// <param name="view">The active document view.</param>
    /// <param name="pixel">The pointer position.</param>
    /// <param name="modifiers">The keyboard modifiers.</param>
    void OnMoved(Scene3DDocumentView view, PointD pixel, VirtualKeyModifiers modifiers);

    /// <summary>Ends a drag the tool took.</summary>
    /// <param name="view">The active document view.</param>
    /// <param name="pixel">The pointer position.</param>
    /// <param name="cancelled">Whether the drag was cancelled (capture lost).</param>
    void OnReleased(Scene3DDocumentView view, PointD pixel, bool cancelled);

    /// <summary>Hover feedback while no button is pressed.</summary>
    /// <param name="view">The active document view.</param>
    /// <param name="pixel">The pointer position.</param>
    void OnHover(Scene3DDocumentView view, PointD pixel);
}

/// <summary>
/// The 3D viewport of a canvas (M4-DESIGN §6): owns the per-viewport <see cref="IScene3DRenderer"/> whose canvas content the
/// <see cref="Canvas.CanvasHost"/> attaches to the shared D3D12 canvas, turns pointer input into orbit / pan / zoom through the
/// document's <see cref="OrbitCameraController"/> (left-drag orbits; right-, middle- or Shift+left-drag pans; wheel and pinch
/// zoom toward the cursor; double-click frames the clicked object), resolves click selection, drives the animation clock and
/// renders Cameras-sidebar thumbnails.
/// </summary>
internal sealed class Scene3DViewport : IDisposable
{
    private static int s_raytracerWarmedUp;

    private const double ClickSlopPixels = 4;

    private readonly EngineServices _engines;
    private readonly IPreferencesStore _preferences;
    private readonly ILogger _logger;
    private readonly Func<double> _scale;
    private readonly Action _requestRender;
    private readonly Grid _input = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), Visibility = Visibility.Collapsed, IsTabStop = true };
    private readonly Stopwatch _clock = new();
    private readonly ViewportGesture _gesture = new();
    private IScene3DRenderer? _renderer;
    private Scene3DDocumentView? _view;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _animation;
    private uint? _pointer;
    private bool _failed;
    private Border? _readout;
    private TextBlock? _readoutText;
    private bool _disposed;
    private SceneSnapshot? _shownSnapshot;
    private long _frameSerial;

    /// <summary>Initializes the viewport.</summary>
    /// <param name="engines">The engine services.</param>
    /// <param name="preferences">The preferences.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="scale">Returns the canvas composition scale (physical pixels per DIP).</param>
    /// <param name="requestRender">Queues a canvas frame on the UI thread.</param>
    public Scene3DViewport(EngineServices engines, IPreferencesStore preferences, ILogger logger, Func<double> scale, Action requestRender)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scale = scale ?? throw new ArgumentNullException(nameof(scale));
        _requestRender = requestRender ?? throw new ArgumentNullException(nameof(requestRender));
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_input, "3D viewport");
        _input.PointerPressed += OnPointerPressed;
        _input.PointerMoved += OnPointerMoved;
        _input.PointerReleased += OnPointerReleased;
        _input.PointerCaptureLost += OnPointerCaptureLost;
        _input.PointerCanceled += OnPointerCaptureLost;
        _input.PointerWheelChanged += OnPointerWheelChanged;
        _input.DoubleTapped += OnDoubleTapped;
        _input.ManipulationMode = ManipulationModes.Scale;
        _input.ManipulationDelta += OnManipulationDelta;
        _input.KeyDown += OnKeyDown;
        _input.SizeChanged += (_, _) => OnResized();
        _preferences.Changed += OnPreferencesChanged;
        RendererBridge.StormProbeCompleted += OnStormProbeCompleted;
    }

    /// <summary>Raised when the active view changed or its renderer availability changed (toolbar and sidebar follow).</summary>
    public event EventHandler? ActiveViewChanged;

    /// <summary>Raised when the viewport cannot render (no 3D renderer, device failure), with the message.</summary>
    public event EventHandler<string>? Failed;

    /// <summary>Raised after a frame request was issued (camera thumbnails and badges follow).</summary>
    public event EventHandler? FrameRequested;

    /// <summary>Raised on a right-click that did not pan (the context menu), with the position in DIPs.</summary>
    public event EventHandler<Windows.Foundation.Point>? ContextRequested;

    /// <summary>Gets the canvas composition scale (physical pixels per DIP).</summary>
    public double CompositionScale => _scale();

    /// <summary>Gets the transparent input layer laid over the canvas while a 3D document is shown.</summary>
    public UIElement InputLayer => _input;

    /// <summary>Gets the active document view, or <see langword="null"/>.</summary>
    public Scene3DDocumentView? View => _view;

    /// <summary>Gets the renderer, or <see langword="null"/> before the first 3D document.</summary>
    public IScene3DRenderer? Renderer => _renderer;

    /// <summary>Gets the canvas content to attach while a 3D document is shown, or <see langword="null"/>.</summary>
    public ICanvasContent? Content => _view is not null ? _renderer?.CanvasContent : null;

    /// <summary>Gets the viewport size in physical pixels.</summary>
    public SizeD ViewportPixels
    {
        get
        {
            var scale = _scale();
            return new SizeD(Math.Max(1, Math.Round(_input.ActualWidth * scale)), Math.Max(1, Math.Round(_input.ActualHeight * scale)));
        }
    }

    /// <summary>Gets the viewport aspect ratio.</summary>
    public double Aspect
    {
        get
        {
            var size = ViewportPixels;
            return size.Width / Math.Max(1, size.Height);
        }
    }

    /// <summary>Gets or sets the input tool that sees presses before navigation (selection / gizmos), or <see langword="null"/>.</summary>
    public IScene3DViewportTool? Tool { get; set; }

    /// <summary>Gets or sets the gizmo overlay provider of the frame request, or <see langword="null"/> for none.</summary>
    public Func<Scene3DDocumentView, GizmoOverlay?>? GizmoProvider { get; set; }

    /// <summary>Shows a document: a 3D document becomes the active view; any other document detaches the viewport.</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    /// <returns>Whether a 3D document is shown.</returns>
    public bool Show(PreviewDocument? document)
    {
        var view = Scene3DDocumentView.Get(document, _engines, _preferences, _logger);
        if (ReferenceEquals(view, _view))
        {
            return view is not null;
        }

        if (_view is not null)
        {
            _view.FrameInvalidated -= OnFrameInvalidated;
            _view.SceneChanged -= OnSceneChanged;
            _view.Clock?.Pause();
        }

        _view = view;
        StopAnimation();
        _input.Visibility = view is null ? Visibility.Collapsed : Visibility.Visible;
        if (view is null)
        {
            _shownSnapshot = null;
            if (_renderer is not null)
            {
                RendererBridge.Connect(_renderer, null, null, _preferences.Current.Default3DEnvironment);
            }

            ActiveViewChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        if (EnsureRenderer() is { } renderer)
        {
            if (_engines.Scene3DEngine is { } engine)
            {
                RendererBridge.ProbeStorm(engine, _logger);
            }

            WarmUpRaytracer();

            RendererBridge.Connect(renderer, view.Session, _engines.Scene3DEngine, _preferences.Current.Default3DEnvironment);
            if (!renderer.IsAvailable(view.Backend, out _))
            {
                // The default renderer is unavailable here (Settings › 3D): fall back to Direct3D 12 PBR (M4-DESIGN §6).
                view.Backend = RendererBackend3D.Direct3D12Pbr;
            }

            UseSnapshot(renderer, view.Snapshot);
        }

        view.FrameInvalidated += OnFrameInvalidated;
        view.SceneChanged += OnSceneChanged;
        view.EnsureFramed(Aspect);
        ActiveViewChanged?.Invoke(this, EventArgs.Empty);
        RenderFrame();
        return true;
    }

    /// <summary>Returns whether a backend can render the active document, with the reason when it cannot.</summary>
    /// <param name="backend">The backend.</param>
    /// <param name="reason">Why it is unavailable.</param>
    /// <returns>Whether it is available.</returns>
    public bool IsBackendAvailable(RendererBackend3D backend, out string? reason)
    {
        if (_renderer is null)
        {
            reason = "The 3D renderer is not available.";
            return backend == RendererBackend3D.Direct3D12Pbr && _engines.Scene3DRendererFactory is not null;
        }

        return _renderer.IsAvailable(backend, out reason);
    }

    /// <summary>
    /// Probes DXR once per process on a pool thread when the first 3D document opens. On hardware the probe also starts the
    /// driver warm-up (the first-ever Intel pipeline compile takes about 30 s), so the first traced frame does not wait.
    /// </summary>
    private void WarmUpRaytracer()
    {
        if (Interlocked.Exchange(ref s_raytracerWarmedUp, 1) != 0 || _engines.Scene3DRendererFactory is not { } factory)
        {
            return;
        }

        var logger = _logger;
        _ = Task.Run(() =>
        {
            try
            {
                if (!factory.IsAvailable(RendererBackend3D.Raytracer, out var reason))
                {
                    logger.LogInformation("Raytracer unavailable: {Reason}", reason);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                logger.LogWarning(ex, "Probing the raytracer failed.");
            }
        });
    }

    /// <summary>Builds the frame request of the active view and hands it to the renderer (it redraws the canvas).</summary>
    public void RenderFrame()
    {
        if (_disposed || _view is not { } view || _renderer is not { } renderer)
        {
            return;
        }

        var size = ViewportPixels;
        if (size.Width < 2 || size.Height < 2)
        {
            return;
        }

        view.EnsureFramed(size.Width / size.Height);
        view.ViewportPixels = size;
        GizmoOverlay? gizmo = null;
        try
        {
            gizmo = GizmoProvider?.Invoke(view);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "The gizmo provider failed.");
        }

        var request = new Scene3DFrameRequest(
            view.Orbit.Camera,
            size,
            view.TimeCode,
            view.Appearance,
            view.EffectiveEnvironment,
            view.Backend,
            view.Selection.ToArray(),
            gizmo,
            Progressive: true)
        {
            ShowGrid = view.ShowGrid,
        };
        try
        {
            renderer.Render(request);
            _frameSerial++;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
        {
            _logger.LogWarning(ex, "Submitting a 3D frame failed.");
        }

        FrameRequested?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Zoom In (Ctrl+Plus): dollies toward the viewport centre.</summary>
    public void ZoomIn() => ZoomCentered(OrbitCameraController.DefaultWheelZoomFactor);

    /// <summary>Zoom Out (Ctrl+Minus): dollies away from the viewport centre.</summary>
    public void ZoomOut() => ZoomCentered(1.0 / OrbitCameraController.DefaultWheelZoomFactor);

    /// <summary>Zoom to Fit (Ctrl+0): frames the whole scene.</summary>
    public void ZoomToFit() => _view?.FrameAll(Aspect);

    /// <summary>Zoom to Selection (Ctrl+3): frames the selection.</summary>
    public void ZoomToSelection() => _view?.FrameSelection(Aspect);

    /// <summary>Picks the object under a point of the input layer.</summary>
    /// <param name="dip">The point in DIPs relative to the viewport.</param>
    /// <param name="mode">The pick mode.</param>
    /// <returns>The hit, or <see langword="null"/>.</returns>
    public ScenePickResult? Pick(Windows.Foundation.Point dip, PickMode mode)
    {
        if (_renderer is null || _view is null)
        {
            return null;
        }

        var scale = _scale();
        try
        {
            return _renderer.Pick(new PointD(dip.X * scale, dip.Y * scale), mode);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
        {
            _logger.LogDebug(ex, "Picking failed.");
            return null;
        }
    }

    /// <summary>Renders a small thumbnail through a scene camera (Cameras sidebar; low-res PBR, M4-DESIGN §8).</summary>
    /// <param name="camera">The camera.</param>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="ct">Cancellation.</param>
    /// <returns>The BGRA8 premultiplied thumbnail, or <see langword="null"/> when it cannot be rendered.</returns>
    public async Task<ImageFrameBuffer?> RenderCameraThumbnailAsync(SceneCamera camera, int width, int height, CancellationToken ct)
    {
        if (_renderer is not { } renderer || _view is not { } view)
        {
            return null;
        }

        CameraState state;
        try
        {
            state = CameraState.FromSceneCamera(camera, view.WorldOf(camera.Path));
        }
        catch (ArgumentException ex)
        {
            _logger.LogDebug(ex, "Camera {Path} has no usable pose.", camera.Path);
            return null;
        }

        var request = new Scene3DOfflineRequest(
            state,
            width,
            height,
            view.TimeCode,
            view.Appearance with { PhotorealRendering = false },
            view.Environment,
            RendererBackend3D.Direct3D12Pbr,
            RaytraceQuality.Draft,
            TransparentBackground: false,
            PixelFormatKind.Bgra8Premultiplied)
        {
            ShowGrid = view.ShowGrid,
        };
        try
        {
            return await renderer.RenderToImageAsync(request, null, ct).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Rendering the thumbnail of {Path} failed.", camera.Path);
            return null;
        }
    }

    /// <summary>Shows the numeric readout of a gizmo drag next to the cursor, or hides it.</summary>
    /// <param name="text">The text, or <see langword="null"/> / empty to hide it.</param>
    /// <param name="dip">The cursor position in DIPs relative to the viewport.</param>
    public void ShowReadout(string? text, PointD dip)
    {
        if (string.IsNullOrEmpty(text))
        {
            if (_readout is not null)
            {
                _readout.Visibility = Visibility.Collapsed;
            }

            return;
        }

        if (_readout is null || _readoutText is null)
        {
            _readoutText = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Microsoft.UI.Colors.White) };
            _readout = new Border
            {
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Padding = new Thickness(8, 3, 8, 4),
                CornerRadius = new CornerRadius(6),
                Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xCC, 0x1D, 0x1D, 0x1F)),
                IsHitTestVisible = false,
                Child = _readoutText,
            };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_readout, "Gizmo readout");
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetLiveSetting(_readout, Microsoft.UI.Xaml.Automation.Peers.AutomationLiveSetting.Polite);
            _input.Children.Add(_readout);
        }

        _readoutText.Text = text;
        var x = Math.Clamp(dip.X + 18, 0, Math.Max(0, _input.ActualWidth - 160));
        var y = Math.Clamp(dip.Y + 18, 0, Math.Max(0, _input.ActualHeight - 28));
        _readout.Margin = new Thickness(x, y, 0, 0);
        _readout.Visibility = Visibility.Visible;
    }

    /// <summary>Moves keyboard focus to the 3D view (Space, W/E/R/Q and the arrow keys then reach it).</summary>
    /// <param name="state">How focus is being set.</param>
    public void Focus(FocusState state = FocusState.Programmatic)
    {
        if (_input.Visibility == Visibility.Visible)
        {
            _input.Focus(state);
        }
    }

    /// <summary>Re-renders after the canvas size or DPI changed.</summary>
    public void OnResized()
    {
        if (_view is not null)
        {
            RenderFrame();
        }
    }

    /// <summary>Releases the renderer (detach the canvas content first).</summary>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        StopAnimation();
        _preferences.Changed -= OnPreferencesChanged;
        RendererBridge.StormProbeCompleted -= OnStormProbeCompleted;
        if (_view is not null)
        {
            _view.FrameInvalidated -= OnFrameInvalidated;
            _view.SceneChanged -= OnSceneChanged;
            _view = null;
        }

        if (_renderer is not null)
        {
            _renderer.CanvasContent.RedrawRequested -= OnRedrawRequested;
            _renderer.Dispose();
            _renderer = null;
        }
    }

    private static VirtualKeyModifiers Modifiers()
    {
        var modifiers = VirtualKeyModifiers.None;
        if (IsDown(VirtualKey.Shift))
        {
            modifiers |= VirtualKeyModifiers.Shift;
        }

        if (IsDown(VirtualKey.Control))
        {
            modifiers |= VirtualKeyModifiers.Control;
        }

        if (IsDown(VirtualKey.Menu))
        {
            modifiers |= VirtualKeyModifiers.Menu;
        }

        return modifiers;

        static bool IsDown(VirtualKey key)
            => (InputKeyboardSource.GetKeyStateForCurrentThread(key) & Windows.UI.Core.CoreVirtualKeyStates.Down) != 0;
    }

    private IScene3DRenderer? EnsureRenderer()
    {
        if (_renderer is not null || _failed)
        {
            return _renderer;
        }

        if (_engines.Scene3DRendererFactory is not { } factory)
        {
            _failed = true;
            Failed?.Invoke(this, "No 3D renderer is registered in this build, so 3D scenes can’t be drawn.");
            return null;
        }

        try
        {
            _renderer = factory.Create(RendererBackend3D.Direct3D12Pbr);
            _renderer.CanvasContent.RedrawRequested += OnRedrawRequested;
            _logger.LogInformation("3D viewport renderer created ({Backend}).", _renderer.Backend);
            return _renderer;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _failed = true;
            _logger.LogError(ex, "Creating the 3D renderer failed.");
            Failed?.Invoke(this, $"The 3D renderer could not be created ({ex.Message}).");
            return null;
        }
    }

    private void UseSnapshot(IScene3DRenderer renderer, SceneSnapshot snapshot)
    {
        if (ReferenceEquals(snapshot, _shownSnapshot))
        {
            return;
        }

        try
        {
            renderer.SetScene(snapshot);
            _shownSnapshot = snapshot;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
        {
            _logger.LogError(ex, "Uploading the 3D scene failed.");
            Failed?.Invoke(this, $"The 3D scene could not be prepared for drawing ({ex.Message}).");
        }
    }

    private void OnRedrawRequested(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        if (!_disposed && _view is not null)
        {
            _requestRender();
        }
    });

    private void OnFrameInvalidated(object? sender, EventArgs e)
    {
        if (_view?.Clock is { IsPlaying: true })
        {
            StartAnimation();
        }

        RenderFrame();
    }

    private void OnSceneChanged(object? sender, SceneChange change)
    {
        if (_renderer is { } renderer && _view is { } view && !ReferenceEquals(view.Snapshot, _shownSnapshot))
        {
            try
            {
                renderer.ApplyChange(change, view.Snapshot);
                _shownSnapshot = view.Snapshot;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not ObjectDisposedException)
            {
                _logger.LogWarning(ex, "Applying a 3D scene change failed; re-uploading the scene.");
                _shownSnapshot = null;
                UseSnapshot(renderer, view.Snapshot);
            }

            if (change.Has(SceneChangeKind.Stage) || change.Has(SceneChangeKind.Topology))
            {
                RendererBridge.Connect(renderer, view.Session, _engines.Scene3DEngine, _preferences.Current.Default3DEnvironment);
                ActiveViewChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void OnPreferencesChanged(object? sender, PreviewPreferences e) => UiThread.Post(() =>
    {
        if (_renderer is not null && _view is not null)
        {
            RendererBridge.Connect(_renderer, _view.Session, _engines.Scene3DEngine, e.Default3DEnvironment);
            RenderFrame();
        }
    });

    private void OnStormProbeCompleted(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        if (_renderer is not null && _view is not null)
        {
            RendererBridge.Connect(_renderer, _view.Session, _engines.Scene3DEngine, _preferences.Current.Default3DEnvironment);
            ActiveViewChanged?.Invoke(this, EventArgs.Empty);
        }
    });

    private void StartAnimation()
    {
        _animation ??= UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(16), isRepeating: true, static viewport => viewport.OnAnimationTick());
        if (!_animation.IsRunning)
        {
            _clock.Restart();
            _animation.Start();
        }
    }

    private void StopAnimation()
    {
        _animation?.Stop();
        _clock.Reset();
    }

    private void OnAnimationTick()
    {
        var elapsed = _clock.Elapsed;
        _clock.Restart();
        if (_view is null || !_view.Tick(elapsed))
        {
            StopAnimation();
        }
    }

    private void ZoomCentered(double factor)
    {
        if (_view is not { } view)
        {
            return;
        }

        var size = ViewportPixels;
        if (view.Orbit.Zoom(factor, new PointD(size.Width / 2, size.Height / 2), size))
        {
            view.OnNavigated();
        }
    }

    private PointD ToPixel(PointerRoutedEventArgs e)
    {
        var position = e.GetCurrentPoint(_input).Position;
        var scale = _scale();
        return new PointD(position.X * scale, position.Y * scale);
    }

    private static ViewportModifiers ToGesture(VirtualKeyModifiers modifiers)
        => (modifiers.HasFlag(VirtualKeyModifiers.Shift) ? ViewportModifiers.Shift : ViewportModifiers.None)
           | (modifiers.HasFlag(VirtualKeyModifiers.Menu) ? ViewportModifiers.Alt : ViewportModifiers.None)
           | (modifiers.HasFlag(VirtualKeyModifiers.Control) ? ViewportModifiers.Control : ViewportModifiers.None);

    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_view is not { } view || _pointer is not null)
        {
            return;
        }

        var point = e.GetCurrentPoint(_input);
        var props = point.Properties;
        var buttons = (props.IsLeftButtonPressed || point.PointerDeviceType != PointerDeviceType.Mouse ? ViewportButtons.Primary : ViewportButtons.None)
            | (props.IsRightButtonPressed ? ViewportButtons.Secondary : ViewportButtons.None)
            | (props.IsMiddleButtonPressed ? ViewportButtons.Middle : ViewportButtons.None);
        _input.Focus(FocusState.Pointer);
        if (PressAt(view, ToPixel(e), buttons, Modifiers()))
        {
            _pointer = e.Pointer.PointerId;
            _input.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_view is not { } view)
        {
            return;
        }

        var pixel = ToPixel(e);
        if (_pointer != e.Pointer.PointerId)
        {
            if (_pointer is null && e.Pointer.PointerDeviceType == PointerDeviceType.Mouse)
            {
                try
                {
                    Tool?.OnHover(view, pixel);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    _logger.LogDebug(ex, "The 3D viewport tool failed on hover.");
                }
            }

            return;
        }

        e.Handled = true;
        MoveTo(view, pixel, Modifiers());
    }

    private void OnPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId || _view is not { } view)
        {
            return;
        }

        var pixel = ToPixel(e);
        _pointer = null;
        _input.ReleasePointerCapture(e.Pointer);
        e.Handled = true;
        ReleaseAt(view, pixel);
    }

    private void OnPointerCaptureLost(object sender, PointerRoutedEventArgs e)
    {
        if (_pointer != e.Pointer.PointerId)
        {
            return;
        }

        _pointer = null;
        if (_gesture.Cancel() && _view is { } view)
        {
            Tool?.OnReleased(view, ToPixel(e), cancelled: true);
        }
    }

    /// <summary>
    /// Starts a gesture: the tool sees a primary press first, then <see cref="ViewportGesture"/> decides between orbit, pan and
    /// click. The pointer handlers and the scripted test steps share this path (press, <see cref="MoveTo"/>, <see cref="ReleaseAt"/>).
    /// </summary>
    /// <param name="view">The document view.</param>
    /// <param name="pixel">The position in physical viewport pixels.</param>
    /// <param name="buttons">The buttons held.</param>
    /// <param name="modifiers">The keyboard modifiers held.</param>
    /// <returns>Whether a gesture started (capture the pointer).</returns>
    internal bool PressAt(Scene3DDocumentView view, PointD pixel, ViewportButtons buttons, VirtualKeyModifiers modifiers)
    {
        var toolTookPress = false;
        if (buttons.HasFlag(ViewportButtons.Primary) && Tool is { } tool)
        {
            try
            {
                toolTookPress = tool.OnPressed(view, pixel, modifiers);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "The 3D viewport tool failed on press.");
            }
        }

        return _gesture.Press(pixel, buttons, ToGesture(modifiers), toolTookPress);
    }

    /// <summary>Continues the gesture <see cref="PressAt"/> started.</summary>
    /// <param name="view">The document view.</param>
    /// <param name="pixel">The position in physical viewport pixels.</param>
    /// <param name="modifiers">The keyboard modifiers held now.</param>
    internal void MoveTo(Scene3DDocumentView view, PointD pixel, VirtualKeyModifiers modifiers)
    {
        var kind = _gesture.Kind;
        var moveCamera = _gesture.Move(pixel, ClickSlopPixels * _scale(), out var delta);
        if (kind == ViewportDragKind.Tool)
        {
            Tool?.OnMoved(view, pixel, modifiers);
        }
        else if (moveCamera && (kind == ViewportDragKind.Pan ? view.Orbit.Pan(delta.X, delta.Y, ViewportPixels.Height) : view.Orbit.Orbit(delta.X, delta.Y)))
        {
            view.OnNavigated();
        }
    }

    /// <summary>Ends the gesture: a click selects, a right-click opens the context menu, a tool drag commits.</summary>
    /// <param name="view">The document view.</param>
    /// <param name="pixel">The position in physical viewport pixels.</param>
    internal void ReleaseAt(Scene3DDocumentView view, PointD pixel)
    {
        var scale = _scale();
        var dip = new Windows.Foundation.Point(pixel.X / scale, pixel.Y / scale);
        switch (_gesture.Release())
        {
            case ViewportReleaseAction.Tool:
                Tool?.OnReleased(view, pixel, cancelled: false);
                break;
            case ViewportReleaseAction.Click:
                Click(view, dip, _gesture.Modifiers);
                break;
            case ViewportReleaseAction.ContextMenu:
                ContextRequested?.Invoke(this, dip);
                break;
        }
    }

    private void Click(Scene3DDocumentView view, Windows.Foundation.Point dip, ViewportModifiers modifiers)
    {
        // Click selection (M4-DESIGN §7): click = group, Alt = exact sub-mesh, Alt+Shift = bound material, Shift adds.
        var mode = SceneSelection.GetPickMode(modifiers);
        var adds = SceneSelection.AddsToSelection(modifiers);
        if (Pick(dip, mode) is not { } hit)
        {
            if (!modifiers.HasFlag(ViewportModifiers.Shift))
            {
                view.Select([]);
            }

            return;
        }

        var path = mode switch
        {
            PickMode.Material => hit.MaterialPath ?? hit.PrimPath,
            PickMode.SubMesh => hit.SubsetPath ?? hit.PrimPath,
            _ => view.ResolveClickSelection(hit.PrimPath, adds),
        };
        if (adds)
        {
            view.ToggleSelection(path);
        }
        else
        {
            view.Select([path]);
        }
    }

    /// <summary>Keyboard navigation while the viewport has focus: arrow keys orbit, Shift+arrow keys pan, Page Up / Page Down zoom.</summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        const double OrbitStep = 24;
        const double PanStep = 40;
        var modifiers = Modifiers();
        if (_view is not { } view || e.Handled || (modifiers & (VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu)) != 0)
        {
            return;
        }

        var (x, y) = e.Key switch
        {
            VirtualKey.Left => (-1, 0),
            VirtualKey.Right => (1, 0),
            VirtualKey.Up => (0, -1),
            VirtualKey.Down => (0, 1),
            _ => (0, 0),
        };
        if (e.Key is VirtualKey.PageUp or VirtualKey.PageDown)
        {
            e.Handled = true;
            ZoomCentered(e.Key == VirtualKey.PageUp ? OrbitCameraController.DefaultWheelZoomFactor : 1.0 / OrbitCameraController.DefaultWheelZoomFactor);
            return;
        }

        if (x == 0 && y == 0)
        {
            return;
        }

        e.Handled = true;
        var scale = _scale();
        // The view moves toward the arrow: the scene then moves the other way, as when dragging against it.
        var moved = modifiers.HasFlag(VirtualKeyModifiers.Shift)
            ? view.Orbit.Pan(-x * PanStep * scale, -y * PanStep * scale, ViewportPixels.Height)
            : view.Orbit.Orbit(-x * OrbitStep, -y * OrbitStep);
        if (moved)
        {
            view.OnNavigated();
        }
    }

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_view is not { } view)
        {
            return;
        }

        var props = e.GetCurrentPoint(_input).Properties;
        var delta = props.IsHorizontalMouseWheel ? 0 : props.MouseWheelDelta;
        e.Handled = true;
        if (delta != 0 && view.Orbit.ZoomByWheel(delta, ToPixel(e), ViewportPixels))
        {
            view.OnNavigated();
        }
    }

    private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        if (_view is not { } view || e.PointerDeviceType == PointerDeviceType.Mouse)
        {
            return;
        }

        var scale = e.Delta.Scale;
        if (scale > 0.01 && Math.Abs(scale - 1) > 1e-4)
        {
            var s = _scale();
            var centre = new PointD(e.Position.X * s, e.Position.Y * s);
            if (view.Orbit.Zoom(1.0 / scale, centre, ViewportPixels))
            {
                view.OnNavigated();
            }
        }

        e.Handled = true;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_view is not { } view)
        {
            return;
        }

        e.Handled = true;
        var hit = Pick(e.GetPosition(_input), PickMode.Group);
        if (hit is not null)
        {
            var path = view.Selection.Count == 1 && ScenePath.IsDescendantOf(hit.PrimPath, view.Selection[0], includeSelf: true)
                ? view.Selection[0]
                : view.ResolveClickSelection(hit.PrimPath, adds: true);
            view.FramePrim(path, Aspect);
        }
        else
        {
            view.FrameAll(Aspect);
        }
    }
}
