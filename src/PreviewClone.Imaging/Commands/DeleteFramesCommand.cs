using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>Deletes frames (GIF frames, TIFF pages, icon sizes) from a multi-frame image. At least one frame must remain.</summary>
public sealed class DeleteFramesCommand : ImageFramesCommand
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="frameIndices">The indices to delete (duplicates are ignored).</param>
    /// <exception cref="ArgumentOutOfRangeException">An index is out of range.</exception>
    /// <exception cref="InvalidOperationException">Every frame would be deleted.</exception>
    public DeleteFramesCommand(ImageDocState state, IReadOnlyList<int> frameIndices)
        : base(frameIndices is { Count: 1 } ? "Delete Frame" : "Delete Frames", state, CommandCategory.Structural)
    {
        ArgumentNullException.ThrowIfNull(frameIndices);
        var set = new SortedSet<int>();
        foreach (var index in frameIndices)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(index, nameof(frameIndices));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, state.Frames.Count, nameof(frameIndices));
            set.Add(index);
        }

        if (set.Count == 0)
        {
            throw new ArgumentException("At least one frame index is required.", nameof(frameIndices));
        }

        if (set.Count >= state.Frames.Count)
        {
            throw new InvalidOperationException("An image must keep at least one frame.");
        }

        FrameIndices = [.. set];
    }

    /// <summary>Gets the deleted indices in ascending order.</summary>
    public IReadOnlyList<int> FrameIndices { get; }

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        var deleted = new HashSet<int>(FrameIndices);
        var frames = before.Frames.Where((_, i) => !deleted.Contains(i)).ToArray();
        return before with { Frames = frames, GainMap = GainMapEdits.KeepIfFirstFrameUnchanged(before, frames) };
    }
}
