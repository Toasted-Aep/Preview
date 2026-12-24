using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>
/// Delete with an active selection: makes the selected pixels fully transparent. Always introduces transparency, so
/// <see cref="ImageEditService"/> consults the alpha guardrail before creating it.
/// </summary>
public sealed class EraseSelectionCommand : ImageFramesCommand
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="selection">The selection in image pixels.</param>
    /// <param name="frameIndex">The frame to edit, or <see langword="null"/> for every frame.</param>
    public EraseSelectionCommand(ImageDocState state, SelectionMask selection, int? frameIndex = null)
        : base("Delete", state)
    {
        Selection = selection ?? throw new ArgumentNullException(nameof(selection));
        if (frameIndex is { } index)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index, nameof(frameIndex));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, state.Frames.Count, nameof(frameIndex));
        }

        FrameIndex = frameIndex;
    }

    /// <summary>Gets the erased selection.</summary>
    public SelectionMask Selection { get; }

    /// <summary>Gets the edited frame, or <see langword="null"/> for every frame.</summary>
    public int? FrameIndex { get; }

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        var frames = (ImageFrameBuffer[])before.Frames.Clone();
        for (var i = 0; i < frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            if (FrameIndex is null || FrameIndex == i)
            {
                frames[i] = PixelMasking.ClearInside(frames[i], Selection);
            }
        }

        return before with { Frames = frames, SourceHasAlpha = true };
    }
}
