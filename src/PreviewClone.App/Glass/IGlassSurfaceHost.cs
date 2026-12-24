using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.Core.Session;

namespace PreviewClone.App.Glass;

/// <summary>
/// One floating glass surface (a toolbar capsule, Markup pill or loupe chrome). While the Milestone 2 refraction pass
/// runs, the renderer draws the glass into the canvas swap chain beneath it and its own background is transparent;
/// otherwise it paints the Acrylic/solid fallback brush.
/// </summary>
public interface IGlassSurface
{
    /// <summary>Gets the capsule element (its bounds define the rounded-capsule SDF).</summary>
    FrameworkElement Element { get; }

    /// <summary>Gets the capsule corner radius in DIPs.</summary>
    CornerRadius CornerRadius { get; }

    /// <summary>Gets the placeholder layer under the icons (empty: the refraction pass draws into the canvas swap chain).</summary>
    Panel RefractionLayer { get; }

    /// <summary>Gets the capsule kind (selects the shape tuning of the refraction pass).</summary>
    Core.Abstractions.Rendering.GlassCapsuleKind Kind { get; }

    /// <summary>Gets a value indicating whether the capsule is drawn as solid accent with a glass rim (active Markup button).</summary>
    bool IsAccentFilled { get; }

    /// <summary>
    /// Applies the theme that keeps the icons legible over the content sampled under the glass: <see cref="ElementTheme.Light"/>
    /// (dark icons) over light content, <see cref="ElementTheme.Dark"/> (light icons) over dark content, or
    /// <see cref="ElementTheme.Default"/> to follow the window theme (refraction off).
    /// </summary>
    /// <param name="theme">The theme.</param>
    void ApplyContentTheme(ElementTheme theme);
}

/// <summary>
/// The Milestone 2 seam for the Hybrid Liquid Glass refraction pass (SPEC §3). Capsules register here; the host decides
/// whether refraction runs and tells capsules which fallback brush to use.
/// </summary>
/// <remarks>
/// The Milestone 1 implementation is <see cref="FallbackGlassSurfaceHost"/> (<see cref="IsRefractionActive"/> is always
/// <see langword="false"/>). The Milestone 2 implementation renders an SM 6.x refraction shader into a synchronized
/// <c>SwapChainPanel</c> sampling the canvas' offscreen FP16 texture under every registered surface.
/// </remarks>
public interface IGlassSurfaceHost
{
    /// <summary>Gets the current accessibility / power policy.</summary>
    LiquidGlassPolicy Policy { get; }

    /// <summary>Gets a value indicating whether the refraction pass is running (capsule backgrounds are then transparent).</summary>
    bool IsRefractionActive { get; }

    /// <summary>Gets the registered surfaces.</summary>
    IReadOnlyCollection<IGlassSurface> Surfaces { get; }

    /// <summary>Raised after <see cref="Policy"/> or <see cref="IsRefractionActive"/> changed.</summary>
    event EventHandler? AppearanceChanged;

    /// <summary>Registers a surface (on load).</summary>
    /// <param name="surface">The surface.</param>
    void Register(IGlassSurface surface);

    /// <summary>Unregisters a surface (on unload).</summary>
    /// <param name="surface">The surface.</param>
    void Unregister(IGlassSurface surface);

    /// <summary>Notifies the host that a surface moved or resized (the refraction pass re-reads its bounds).</summary>
    /// <param name="surface">The surface.</param>
    void InvalidateSurface(IGlassSurface surface);

    /// <summary>Notifies the host that the canvas scrolled (stronger top scroll-edge separation when &gt; 0).</summary>
    /// <param name="scrollOffsetY">The canvas scroll offset in DIPs.</param>
    void SetCanvasScrollOffset(double scrollOffsetY);
}
