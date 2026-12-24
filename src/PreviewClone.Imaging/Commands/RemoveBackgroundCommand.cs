using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Imaging.Subject;

namespace PreviewClone.Imaging.Commands;

/// <summary>
/// Remove Background (M3): applies a subject mask as alpha to one frame (premultiplied BGRA8, or the frame's FP16/FP32
/// format for HDR frames). Undo restores the original frame object, so pixels come back exactly.
/// </summary>
/// <remarks>
/// <para>Adding alpha drops an Ultra HDR / ISO 21496-1 <b>gain map</b>: the recovery map describes the opaque base image
/// and has no alpha of its own, and no gain-map container in this app can carry transparency (JPEG has no alpha; the
/// alpha guardrail converts to PNG, which stores no gain map). The document then shows and saves the SDR base rendition
/// with alpha; Undo brings the gain map (and its HDR headroom) back.</para>
/// <para>The frame is EXIF-normalised already (the decoder applies the orientation), so the mask computed on it lines up
/// pixel for pixel; a mask of another size is resampled bilinearly.</para>
/// </remarks>
public sealed class RemoveBackgroundCommand : ImageFramesCommand
{
    /// <summary>Initializes a new instance of the <see cref="RemoveBackgroundCommand"/> class.</summary>
    /// <param name="state">The image state.</param>
    /// <param name="mask">The subject mask (255 = keep).</param>
    /// <param name="frameIndex">The frame to edit.</param>
    public RemoveBackgroundCommand(ImageDocState state, AlphaMask mask, int frameIndex = 0)
        : base("Remove Background", state)
    {
        Mask = mask ?? throw new ArgumentNullException(nameof(mask));
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameIndex, state.Frames.Count);
        FrameIndex = frameIndex;
    }

    /// <summary>Gets the subject mask.</summary>
    public AlphaMask Mask { get; }

    /// <summary>Gets the edited frame index.</summary>
    public int FrameIndex { get; }

    /// <inheritdoc />
    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var frames = (ImageFrameBuffer[])before.Frames.Clone();
        frames[FrameIndex] = SubjectCutout.ApplyMask(frames[FrameIndex], Mask);
        ct.ThrowIfCancellationRequested();

        // The gain map belongs to frame 0. Without it an 8-bit base image is SDR; float frames keep their own HDR content.
        var dropsGainMap = FrameIndex == 0 && before.GainMap is not null;
        var droppedGainMap = dropsGainMap && !frames[FrameIndex].Format.IsFloatingPoint();
        return before with
        {
            Frames = frames,
            SourceHasAlpha = true,
            GainMap = dropsGainMap ? null : before.GainMap,
            IsHdrContent = droppedGainMap ? false : before.IsHdrContent,
            PeakHeadroom = droppedGainMap ? 1.0 : before.PeakHeadroom,
        };
    }
}
