using Microsoft.UI.Dispatching;
using PreviewClone.Core.Session;

namespace PreviewClone.App.Glass;

/// <summary>
/// The Milestone 1 <see cref="IGlassSurfaceHost"/>: tracks capsules and the accessibility/power policy but never runs
/// the refraction pass, so capsules paint their Acrylic (or solid) fallback brushes.
/// </summary>
public sealed class FallbackGlassSurfaceHost : IGlassSurfaceHost, IDisposable
{
    private readonly GlassPolicyMonitor _monitor;
    private readonly DispatcherQueue _dispatcher;
    private readonly HashSet<IGlassSurface> _surfaces = [];

    /// <summary>Initializes the host for one window.</summary>
    /// <param name="monitor">The process-wide policy monitor.</param>
    /// <param name="dispatcher">The window's dispatcher (events are raised on it).</param>
    public FallbackGlassSurfaceHost(GlassPolicyMonitor monitor, DispatcherQueue dispatcher)
    {
        _monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _monitor.PolicyChanged += OnPolicyChanged;
    }

    /// <inheritdoc />
    public event EventHandler? AppearanceChanged;

    /// <inheritdoc />
    public LiquidGlassPolicy Policy => _monitor.Policy;

    /// <inheritdoc />
    public bool IsRefractionActive => false;

    /// <inheritdoc />
    public IReadOnlyCollection<IGlassSurface> Surfaces => _surfaces;

    /// <summary>Gets the last canvas scroll offset reported (drives scroll-edge separation in Milestone 2).</summary>
    public double CanvasScrollOffsetY { get; private set; }

    /// <inheritdoc />
    public void Register(IGlassSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surfaces.Add(surface);
    }

    /// <inheritdoc />
    public void Unregister(IGlassSurface surface)
    {
        ArgumentNullException.ThrowIfNull(surface);
        _surfaces.Remove(surface);
    }

    /// <inheritdoc />
    public void InvalidateSurface(IGlassSurface surface) => ArgumentNullException.ThrowIfNull(surface);

    /// <inheritdoc />
    public void SetCanvasScrollOffset(double scrollOffsetY) => CanvasScrollOffsetY = double.IsFinite(scrollOffsetY) ? scrollOffsetY : 0;

    /// <inheritdoc />
    public void Dispose()
    {
        _monitor.PolicyChanged -= OnPolicyChanged;
        _surfaces.Clear();
    }

    private void OnPolicyChanged(object? sender, EventArgs e)
    {
        if (_dispatcher.HasThreadAccess)
        {
            AppearanceChanged?.Invoke(this, EventArgs.Empty);
        }
        else
        {
            _dispatcher.TryEnqueue(() => Helpers.UiThread.Guard(() => AppearanceChanged?.Invoke(this, EventArgs.Empty)));
        }
    }
}
