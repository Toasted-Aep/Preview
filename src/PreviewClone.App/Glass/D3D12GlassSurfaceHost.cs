using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;
using Windows.Foundation;
using CoreGlassCapsule = PreviewClone.Core.Abstractions.Rendering.GlassCapsule;

namespace PreviewClone.App.Glass;

/// <summary>
/// The Milestone 2 <see cref="IGlassSurfaceHost"/> (M2-DESIGN §2, "one swap chain, same frame"). It measures every
/// registered surface relative to the canvas <see cref="Microsoft.UI.Xaml.Controls.SwapChainPanel"/> (which spans the
/// canvas column including the area under the 52 DIP toolbar row), adds the loupe lenses of the visible pages, and hands
/// the resulting <see cref="GlassScene"/> to <see cref="ICanvasRenderer.SetGlassScene"/> through the canvas host, so the
/// renderer refracts the canvas into the same back buffer before Present. Scenes are rebuilt on layout, size, scroll,
/// policy and theme changes and sent only when they differ.
/// </summary>
/// <remarks>
/// <para>Refraction counts as active (capsule backgrounds turn transparent) only after the renderer has delivered a
/// <see cref="ICanvasRenderer.GlassLuminanceSampled"/> batch for an enabled scene, which proves its glass pass runs; a
/// renderer without the pass keeps the Milestone 1 fallback brushes instead of leaving bare icons. Device loss resets
/// the handshake.</para>
/// <para>Icon foregrounds follow the sampled luminance with hysteresis (dark icons over light content, light icons over
/// dark content). Samples arrive on the render thread and are marshalled to the UI thread. When
/// <see cref="LiquidGlassPolicy.UseRefraction"/> is false (transparency off, High Contrast, Energy Saver) the scene is
/// sent with <c>Enabled = false</c> and capsules switch back to the solid brushes immediately.</para>
/// </remarks>
internal sealed class D3D12GlassSurfaceHost : IGlassSurfaceHost, IDisposable
{
    /// <summary>Encoded (sRGB) luminance above which icons turn dark.</summary>
    public const double LightContentThreshold = 0.62;

    /// <summary>Encoded (sRGB) luminance below which icons turn light (the gap is the hysteresis band).</summary>
    public const double DarkContentThreshold = 0.48;

    private readonly GlassPolicyMonitor _monitor;
    private readonly DispatcherQueue _dispatcher;
    private readonly FrameworkElement _root;
    private readonly ILogger _logger;
    private readonly List<IGlassSurface> _surfaces = [];
    private readonly Dictionary<IGlassSurface, int> _ids = [];
    private readonly Dictionary<int, ElementTheme> _contentThemes = [];
    private CanvasHost? _canvas;
    private GlassScene _lastScene = GlassScene.Disabled;
    private int _nextId = 1;
    private double _scrollOffset;
    private double _toolbarBand = GlassScene.DefaultToolbarBandHeightDips;
    private bool _passConfirmed;
    private bool _rebuildQueued;
    private long _animateUntil;
    private bool _animating;
    private bool _disposed;

    /// <summary>Initializes the host for one window.</summary>
    /// <param name="monitor">The process-wide policy monitor.</param>
    /// <param name="dispatcher">The window's dispatcher.</param>
    /// <param name="root">The window's root element (layout and theme changes).</param>
    /// <param name="logger">The logger.</param>
    public D3D12GlassSurfaceHost(GlassPolicyMonitor monitor, DispatcherQueue dispatcher, FrameworkElement root, ILogger logger)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _root = root ?? throw new ArgumentNullException(nameof(root));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _monitor.PolicyChanged += OnPolicyChanged;
        _root.LayoutUpdated += OnLayoutUpdated;
        _root.ActualThemeChanged += OnThemeChanged;
    }

    /// <inheritdoc />
    public event EventHandler? AppearanceChanged;

    /// <inheritdoc />
    public LiquidGlassPolicy Policy => _monitor.Policy;

    /// <inheritdoc />
    public bool IsRefractionActive => _passConfirmed && !_isSuspended && Policy.UseRefraction && _canvas is { HasRenderer: true };

    /// <inheritdoc />
    public IReadOnlyCollection<IGlassSurface> Surfaces => _surfaces;

    /// <summary>Gets the last scene handed to the renderer.</summary>
    public GlassScene LastScene => _lastScene;

    /// <summary>Connects the window's canvas (the panel the capsules are measured against and the renderer seam).</summary>
    /// <param name="canvas">The canvas host.</param>
    public void AttachCanvas(CanvasHost canvas)
    {
        ArgumentNullException.ThrowIfNull(canvas);
        DetachCanvas();
        _canvas = canvas;
        canvas.GlassLuminanceSampled += OnLuminanceSampled;
        canvas.RendererChanged += OnRendererChanged;
        canvas.GlassGeometryChanged += OnGeometryChanged;
        canvas.ZoomChanged += OnGeometryChanged;
        QueueRebuild();
    }

    /// <summary>While something else covers the canvas, no glass can be drawn into it: the capsules become acrylic.</summary>
    /// <param name="isSuspended">Whether the canvas is covered.</param>
    public void SetSuspended(bool isSuspended)
    {
        if (_isSuspended != isSuspended)
        {
            _isSuspended = isSuspended;
            QueueRebuild();
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool _isSuspended;

    /// <summary>Sets the height of the toolbar band (title row plus tab strip) that gets the scroll-edge separation.</summary>
    /// <param name="heightDips">The height in DIPs.</param>
    public void SetToolbarBandHeight(double heightDips)
    {
        if (double.IsFinite(heightDips) && Math.Abs(heightDips - _toolbarBand) > 0.25)
        {
            _toolbarBand = Math.Max(0, heightDips);
            QueueRebuild();
        }
    }

    /// <summary>Re-measures the capsules every frame for <paramref name="duration"/> (render-transform animations).</summary>
    /// <param name="duration">How long to follow.</param>
    public void TrackAnimation(TimeSpan duration)
    {
        _animateUntil = Math.Max(_animateUntil, Environment.TickCount64 + (long)duration.TotalMilliseconds + 32);
        if (!_animating)
        {
            _animating = true;
            CompositionTarget.Rendering += OnRendering;
        }
    }

    /// <inheritdoc />
    public void Register(IGlassSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (!_surfaces.Contains(surface))
        {
            _surfaces.Add(surface);
            _ids[surface] = _nextId++;
        }

        QueueRebuild();
    }

    /// <inheritdoc />
    public void Unregister(IGlassSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        if (_surfaces.Remove(surface) && _ids.Remove(surface, out var id))
        {
            _contentThemes.Remove(id);
        }

        QueueRebuild();
    }

    /// <inheritdoc />
    public void InvalidateSurface(IGlassSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        QueueRebuild();
    }

    /// <inheritdoc />
    public void SetCanvasScrollOffset(double scrollOffsetY)
    {
        var offset = double.IsFinite(scrollOffsetY) ? Math.Max(0, scrollOffsetY) : 0;
        if (Math.Abs(offset - _scrollOffset) > 0.01)
        {
            _scrollOffset = offset;
            QueueRebuild();
        }
    }

    /// <summary>Builds and sends the scene now (normally coalesced onto the dispatcher).</summary>
    public void Rebuild()
    {
        _rebuildQueued = false;
        if (_disposed || _canvas is not { } canvas)
        {
            return;
        }

        var policy = Policy;
        var capsules = new List<CoreGlassCapsule>();
        var used = new HashSet<int>();
        if (policy.UseRefraction)
        {
            foreach (var surface in _surfaces)
            {
                if (_ids.TryGetValue(surface, out var id) && Measure(surface, canvas.PanelElement) is { } bounds)
                {
                    var radius = Math.Max(surface.CornerRadius.TopLeft, surface.CornerRadius.BottomRight);
                    capsules.Add(new CoreGlassCapsule(id, bounds, radius, surface.Kind, surface.IsAccentFilled));
                    used.Add(id);
                }
            }

            try
            {
                capsules.AddRange(canvas.GetLoupeCapsules(used));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Measuring the loupe lenses failed.");
            }
        }

        var scene = new GlassScene(capsules, policy.Intensity, _scrollOffset, _toolbarBand, _root.ActualTheme == ElementTheme.Dark, policy.UseRefraction);
        if (SameScene(scene, _lastScene))
        {
            return;
        }

        _lastScene = scene;
        canvas.SetGlassScene(scene);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _monitor.PolicyChanged -= OnPolicyChanged;
        _root.LayoutUpdated -= OnLayoutUpdated;
        _root.ActualThemeChanged -= OnThemeChanged;
        if (_animating)
        {
            _animating = false;
            CompositionTarget.Rendering -= OnRendering;
        }

        DetachCanvas();
        _surfaces.Clear();
        _ids.Clear();
    }

    /// <summary>Returns the surface bounds in panel DIPs, or <see langword="null"/> when it is not shown.</summary>
    private static RectD? Measure(IGlassSurface surface, UIElement panel)
    {
        var element = surface.Element;
        if (element.XamlRoot is null || element.ActualWidth <= 0 || element.ActualHeight <= 0 || !IsShown(element))
        {
            return null;
        }

        try
        {
            var r = element.TransformToVisual(panel).TransformBounds(new Rect(0, 0, element.ActualWidth, element.ActualHeight));
            return r.Width > 0 && r.Height > 0 && double.IsFinite(r.X) && double.IsFinite(r.Y) ? new RectD(r.X, r.Y, r.Width, r.Height) : null;
        }
        catch (ArgumentException)
        {
            // Not in the same visual tree (being unloaded).
            return null;
        }
    }

    private static bool IsShown(DependencyObject element)
    {
        for (var current = element; current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (current is UIElement { Visibility: Visibility.Collapsed } or UIElement { Opacity: <= 0.01 })
            {
                return false;
            }
        }

        return true;
    }

    private static bool SameScene(GlassScene a, GlassScene b)
    {
        if (a.Enabled != b.Enabled || a.DarkTheme != b.DarkTheme || Math.Abs(a.Intensity - b.Intensity) > 1e-4
            || Math.Abs(a.ScrollOffsetY - b.ScrollOffsetY) > 0.01 || Math.Abs(a.ToolbarBandHeightDips - b.ToolbarBandHeightDips) > 0.01
            || a.Capsules.Count != b.Capsules.Count)
        {
            return false;
        }

        for (var i = 0; i < a.Capsules.Count; i++)
        {
            if (!Equals(a.Capsules[i], b.Capsules[i]))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Forgets the canvas; the capsules become acrylic.</summary>
    public void DetachCanvas()
    {
        if (_canvas is { } canvas)
        {
            canvas.GlassLuminanceSampled -= OnLuminanceSampled;
            canvas.RendererChanged -= OnRendererChanged;
            canvas.GlassGeometryChanged -= OnGeometryChanged;
            canvas.ZoomChanged -= OnGeometryChanged;
            _canvas = null;
        }
    }

    private void QueueRebuild()
    {
        if (_rebuildQueued || _disposed)
        {
            return;
        }

        _rebuildQueued = true;
        _dispatcher.TryEnqueue(DispatcherQueuePriority.Low, () => UiThread.Guard(Rebuild));
    }

    private void OnLayoutUpdated(object? sender, object e) => QueueRebuild();

    private void OnGeometryChanged(object? sender, EventArgs e) => QueueRebuild();

    private void OnThemeChanged(FrameworkElement sender, object args)
    {
        _contentThemes.Clear();
        QueueRebuild();
    }

    private void OnRendering(object? sender, object e)
    {
        UiThread.Guard(Rebuild);
        if (Environment.TickCount64 > _animateUntil && _animating)
        {
            _animating = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void OnPolicyChanged(object? sender, EventArgs e) => _dispatcher.TryEnqueue(() => UiThread.Guard(() =>
    {
        _logger.LogInformation("Liquid Glass: refraction {State} (intensity {Intensity:0.00}).", Policy.UseRefraction ? "enabled" : "disabled by policy", Policy.Intensity);
        if (!Policy.UseRefraction)
        {
            ResetContentThemes();
        }

        Rebuild();
        AppearanceChanged?.Invoke(this, EventArgs.Empty);
    }));

    private void OnRendererChanged(object? sender, EventArgs e)
    {
        if (_passConfirmed)
        {
            _passConfirmed = false;
            ResetContentThemes();
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }

        _lastScene = GlassScene.Disabled;
        QueueRebuild();
    }

    private void OnLuminanceSampled(object? sender, IReadOnlyList<GlassLuminanceSample> samples)
    {
        var copy = samples.ToArray();
        _dispatcher.TryEnqueue(() => UiThread.Guard(() => ApplySamples(copy)));
    }

    private void ApplySamples(IReadOnlyList<GlassLuminanceSample> samples)
    {
        if (_disposed || !_lastScene.Enabled || !Policy.UseRefraction)
        {
            return;
        }

        if (!_passConfirmed)
        {
            _passConfirmed = true;
            _logger.LogInformation("Liquid Glass: the renderer's refraction pass is running ({Count} capsules); capsule backgrounds are now transparent.", samples.Count);
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }

        foreach (var sample in samples)
        {
            var surface = _ids.FirstOrDefault(p => p.Value == sample.CapsuleId).Key;
            if (surface is null || !double.IsFinite(sample.AverageLuminance))
            {
                continue;
            }

            var encoded = ColorSpaces.LinearToSrgb(Math.Clamp(sample.AverageLuminance, 0, 1));
            var current = _contentThemes.TryGetValue(sample.CapsuleId, out var theme) ? theme : ElementTheme.Default;
            var next = encoded > LightContentThreshold ? ElementTheme.Light
                : encoded < DarkContentThreshold ? ElementTheme.Dark
                : current;
            if (next != current)
            {
                _contentThemes[sample.CapsuleId] = next;
                surface.ApplyContentTheme(next);
            }
        }
    }

    private void ResetContentThemes()
    {
        foreach (var surface in _surfaces)
        {
            surface.ApplyContentTheme(ElementTheme.Default);
        }

        _contentThemes.Clear();
    }
}
