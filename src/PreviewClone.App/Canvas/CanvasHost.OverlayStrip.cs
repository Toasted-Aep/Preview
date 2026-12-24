using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Overlay.Geometry;

namespace PreviewClone.App.Canvas;

/// <content>
/// Markup under the glass toolbar: while the glass pass runs, the overlay's pixels in the strip under the toolbar are added to
/// the canvas scene as a <see cref="CanvasOverlayLayer"/>, so the glass blurs and refracts them like the page. With the
/// refraction off (<c>--no-transparency</c>, accessibility or power settings) there is no strip: the toolbar row is a nearly
/// opaque XAML surface above page and overlay alike.
/// </content>
internal sealed partial class CanvasHost
{
    /// <summary>Returns <paramref name="scene"/> plus the overlay pixels under the toolbar.</summary>
    /// <param name="scene">The scene to render.</param>
    /// <returns>The scene with the strip.</returns>
    private CanvasScene WithOverlayStrip(CanvasScene scene)
    {
        if (_overlay is not ICanvasOverlayStripProvider provider)
        {
            return scene;
        }

        var stripDips = _renderer?.SupportsOverlayLayers == true ? OverlayGlassGeometry.GetToolbarStripHeight(_glassScene) : 0;
        var scale = RenderScale;
        var height = (int)Math.Ceiling(Math.Min(stripDips, ActualHeight) * scale);
        provider.SetCanvasStrip(height, _glassScene.ToolbarBandHeightDips);
        if (height <= 0 || provider.RenderCanvasStrip((int)Math.Round(ActualWidth * scale)) is not { } pixels)
        {
            return scene;
        }

        return new CanvasScene([.. scene.Layers, new CanvasOverlayLayer(pixels, 0, 0)], scene.Viewport);
    }
}
