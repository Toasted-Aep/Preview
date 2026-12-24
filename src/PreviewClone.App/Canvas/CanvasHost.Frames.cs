using PreviewClone.Core.Documents;

namespace PreviewClone.App.Canvas;

/// <content>
/// Per-frame image markup: for a multi-frame image (GIF frames, TIFF pages, icon sizes) the overlay "page" of the canvas
/// is the active frame (<see cref="DocumentViewState.ActiveIndex"/>), so the overlay draws, hit-tests and creates markup on
/// that frame only, and revealing markup of another frame switches the canvas to it.
/// </content>
internal sealed partial class CanvasHost
{
    /// <summary>Gets the overlay page index of the shown image: the active frame, clamped to the frames (0 for other documents).</summary>
    private int ImageFrameIndex => _document is { Payload: ImageDocState image } doc
        ? Math.Clamp(doc.ViewState.ActiveIndex, 0, Math.Max(0, image.Frames.Count - 1))
        : 0;

    /// <summary>Makes <paramref name="frameIndex"/> the shown frame of a multi-frame image (no-op for other documents).</summary>
    /// <param name="frameIndex">The frame (overlay page) index.</param>
    private void RevealImageFrame(int frameIndex)
    {
        if (_document is { Payload: ImageDocState image } doc && frameIndex >= 0 && frameIndex < image.Frames.Count && doc.ViewState.ActiveIndex != frameIndex)
        {
            // OnViewStateChanged relayouts the canvas for the new frame; the overlay follows in OnViewChanged.
            doc.ViewState.ActiveIndex = frameIndex;
        }
    }
}
