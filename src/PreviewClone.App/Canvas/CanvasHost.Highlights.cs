using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.App.Canvas;

/// <content>
/// M2 dark-aware highlights: the overlay's highlight fills on pages shown in Dark Appearance are appended to the canvas scene
/// (after every page tile) as <see cref="CanvasHighlightLayer"/>s, so the D3D12 renderer screen-blends them against the real
/// page pixels. When the renderer cannot (no renderer, or no logic-op support) the overlay keeps painting them itself.
/// </content>
internal sealed partial class CanvasHost
{
    /// <summary>Returns <paramref name="scene"/> plus the overlay's canvas-composited highlight layers.</summary>
    /// <param name="scene">The scene built by the document controller.</param>
    /// <returns>The scene to render.</returns>
    private CanvasScene WithCanvasHighlights(CanvasScene scene)
    {
        if (_overlay is not ICanvasHighlightProvider provider)
        {
            return scene;
        }

        var supported = _renderer?.SupportsHighlightLayers == true;
        provider.CanvasDrawsDarkHighlights = supported;
        if (!supported)
        {
            return scene;
        }

        var layers = new List<CanvasLayer>(scene.Layers);
        var count = layers.Count;
        provider.AppendCanvasHighlights(layers);
        return layers.Count == count ? scene : new CanvasScene(layers, scene.Viewport);
    }
}
