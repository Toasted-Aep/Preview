using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.App.Overlay;

/// <summary>
/// Implemented by an <see cref="IOverlayPresenter"/> whose dark-aware highlight fills (M2-DESIGN §3) can be composited by the
/// D3D12 canvas with a true screen blend against the dark-appearance page pixels. The overlay layer sits above the canvas swap
/// chain and cannot read those pixels, so while <see cref="CanvasDrawsDarkHighlights"/> is set the presenter stops painting the
/// fills itself (no double draw) and the canvas host appends them to its scene as <see cref="CanvasHighlightLayer"/>s; the
/// presenter keeps hit-testing, selection chrome and editing.
/// </summary>
/// <remarks>Every member is called on the UI thread of the owning window.</remarks>
public interface ICanvasHighlightProvider
{
    /// <summary>
    /// Gets or sets a value indicating whether the canvas composites the dark-aware highlight fills (the canvas host sets it
    /// from <see cref="ICanvasRenderer.SupportsHighlightLayers"/> before every frame). When <see langword="false"/> the presenter
    /// paints them itself with its source-over fallback.
    /// </summary>
    bool CanvasDrawsDarkHighlights { get; set; }

    /// <summary>
    /// Appends one <see cref="CanvasHighlightLayer"/> (quads in view DIPs) per dark-aware highlight fill on the displayed pages
    /// that are shown in Dark Appearance. Appends nothing while <see cref="CanvasDrawsDarkHighlights"/> is <see langword="false"/>.
    /// </summary>
    /// <param name="layers">The scene layers to append to (after the page tiles).</param>
    void AppendCanvasHighlights(ICollection<CanvasLayer> layers);
}
