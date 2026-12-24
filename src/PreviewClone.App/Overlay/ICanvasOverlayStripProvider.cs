using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Overlay;

/// <summary>
/// Implemented by an <see cref="IOverlayPresenter"/> whose content under the glass toolbar can be drawn by the D3D12 canvas. The
/// overlay layer sits above the canvas swap chain, so markup scrolled under the translucent toolbar would show sharp on top of
/// it. The canvas host therefore reserves a strip at the top of the canvas: the presenter leaves the strip out of its own
/// layer and hands its pixels to the host, which adds them to the scene as a <see cref="CanvasOverlayLayer"/> under the glass.
/// Pointer input, hit-testing and editing stay with the presenter and do not depend on the strip.
/// </summary>
/// <remarks>Every member is called on the UI thread of the owning window.</remarks>
public interface ICanvasOverlayStripProvider
{
    /// <summary>Sets the strip the canvas draws (the canvas host calls it before every frame).</summary>
    /// <param name="heightPixels">The strip height in canvas pixels from the top, or 0 when the presenter draws everything.</param>
    /// <param name="toolbarBandDips">
    /// The height of the toolbar band in DIPs. The inline text editor is a live XAML control that cannot be blurred, so it is
    /// clipped there; it stays visible beside the Markup pill below the band.
    /// </param>
    void SetCanvasStrip(int heightPixels, double toolbarBandDips);

    /// <summary>Renders the overlay content of the strip for the current view.</summary>
    /// <param name="widthPixels">The canvas width in pixels.</param>
    /// <returns>
    /// The pixels (<see cref="PixelFormatKind.Bgra8Premultiplied"/>; the same instance while nothing changed), or
    /// <see langword="null"/> when the strip is empty.
    /// </returns>
    ImageFrameBuffer? RenderCanvasStrip(int widthPixels);
}
