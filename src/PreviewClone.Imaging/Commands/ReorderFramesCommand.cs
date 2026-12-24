using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>Reorders the frames of a multi-frame image (thumbnail sidebar drag and drop).</summary>
public sealed class ReorderFramesCommand : ImageFramesCommand
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="newOrder">A permutation: <c>newOrder[i]</c> is the current index of the frame that moves to position <c>i</c>.</param>
    /// <exception cref="ArgumentException"><paramref name="newOrder"/> is not a permutation of the frame indices.</exception>
    public ReorderFramesCommand(ImageDocState state, IReadOnlyList<int> newOrder)
        : base("Reorder Frames", state, CommandCategory.Structural)
    {
        ArgumentNullException.ThrowIfNull(newOrder);
        var count = state.Frames.Count;
        if (newOrder.Count != count || newOrder.Distinct().Count() != count || newOrder.Any(i => i < 0 || i >= count))
        {
            throw new ArgumentException("The new order must be a permutation of the current frame indices.", nameof(newOrder));
        }

        NewOrder = [.. newOrder];
    }

    /// <summary>Gets the permutation.</summary>
    public IReadOnlyList<int> NewOrder { get; }

    /// <summary>Creates the command that moves one frame to a new position.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="from">The current index.</param>
    /// <param name="to">The destination index.</param>
    /// <returns>The command.</returns>
    public static ReorderFramesCommand Move(ImageDocState state, int from, int to)
    {
        ArgumentNullException.ThrowIfNull(state);
        var order = Enumerable.Range(0, state.Frames.Count).ToList();
        ArgumentOutOfRangeException.ThrowIfNegative(from);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(from, order.Count);
        ArgumentOutOfRangeException.ThrowIfNegative(to);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(to, order.Count);
        order.RemoveAt(from);
        order.Insert(to, from);
        return new ReorderFramesCommand(state, order);
    }

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        var frames = NewOrder.Select(i => before.Frames[i]).ToArray();
        return before with { Frames = frames, GainMap = GainMapEdits.KeepIfFirstFrameUnchanged(before, frames) };
    }
}
