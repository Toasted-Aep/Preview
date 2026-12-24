using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>Extract single frame: copies one frame of a multi-frame image into a new payload.</summary>
public static class ImageFrameExtraction
{
    /// <summary>Returns a new single-frame payload holding a copy of frame <paramref name="frameIndex"/>.</summary>
    /// <param name="state">The source payload.</param>
    /// <param name="frameIndex">The frame to extract.</param>
    /// <returns>The new payload (source format, profile, alpha, HDR and resolution carried over; no frame delay).</returns>
    public static ImageDocState ExtractFrame(ImageDocState state, int frameIndex)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameIndex, state.Frames.Count);
        var frame = state.Frames[frameIndex].Clone();
        frame.FrameDelay = null;
        return new ImageDocState([frame])
        {
            SourceFormatId = state.SourceFormatId,
            SourceHasAlpha = state.SourceHasAlpha,
            SourceProfile = state.SourceProfile,
            IsHdrContent = state.IsHdrContent,
            PeakHeadroom = state.PeakHeadroom,
            GainMap = frameIndex == 0 ? state.GainMap : null,
            DpiX = state.DpiX,
            DpiY = state.DpiY,
        };
    }
}
