using PreviewClone.Core.Color;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>
/// Base class of undoable edits that replace the frames (and possibly the resolution) of an <see cref="ImageDocState"/>.
/// The state before the first execution is captured by reference and the result is computed once, so undo restores
/// byte-identical pixels and redo does not recompute. Frame buffers are never mutated in place by these commands.
/// </summary>
public abstract class ImageFramesCommand : DocumentCommand
{
    private ImageStateSnapshot? _before;
    private ImageStateSnapshot? _after;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="description">The undo menu text.</param>
    /// <param name="state">The image payload to edit.</param>
    /// <param name="category">The undo category.</param>
    protected ImageFramesCommand(string description, ImageDocState state, CommandCategory category = CommandCategory.Raster)
        : base(description, category)
    {
        State = state ?? throw new ArgumentNullException(nameof(state));
    }

    /// <summary>Gets the edited payload.</summary>
    public ImageDocState State { get; }

    /// <inheritdoc />
    /// <exception cref="ImageTooLargeException">The result does not fit into memory; the document is unchanged.</exception>
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_after is null)
        {
            // The pixel work (resampling, rotating a large or multi-frame image) runs on the thread pool; the result is
            // applied on the calling context because Restore mutates observable state bound to the UI.
            var before = ImageStateSnapshot.Capture(State);
            try
            {
                _after = await Task.Run(() => Apply(before, ct), ct).ConfigureAwait(true);
            }
            catch (OutOfMemoryException ex)
            {
                // Nothing was changed yet: only this edit fails, not the App.
                throw ImageTooLargeException.NotEnoughMemory(ex);
            }

            _before = before;
        }

        _after.Restore(State);
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_before is null)
        {
            throw new InvalidOperationException("The command has not been executed.");
        }

        _before.Restore(State);
        return ValueTask.CompletedTask;
    }

    /// <summary>Computes the edited state from <paramref name="before"/> (called once, on first execution).</summary>
    /// <param name="before">The state before the edit.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>The state after the edit.</returns>
    internal abstract ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct);
}

/// <summary>The parts of an <see cref="ImageDocState"/> that frame edits change.</summary>
/// <param name="Frames">The frames (by reference).</param>
/// <param name="DpiX">The horizontal resolution.</param>
/// <param name="DpiY">The vertical resolution.</param>
/// <param name="Selection">The active selection.</param>
/// <param name="SourceHasAlpha">Whether the image has transparency.</param>
/// <param name="GainMap">The gain map of the first frame, kept aligned by geometry edits.</param>
/// <param name="IsHdrContent">Whether the image shows HDR content (cleared when Remove Background drops a gain map).</param>
/// <param name="PeakHeadroom">The peak headroom (at least 1).</param>
internal sealed record ImageStateSnapshot(ImageFrameBuffer[] Frames, double DpiX, double DpiY, SelectionMask? Selection, bool SourceHasAlpha, GainMapImage? GainMap = null, bool IsHdrContent = false, double PeakHeadroom = 1.0)
{
    /// <summary>Captures the current state.</summary>
    public static ImageStateSnapshot Capture(ImageDocState state)
        => new([.. state.Frames], state.DpiX, state.DpiY, state.ActiveSelection, state.SourceHasAlpha, state.GainMap, state.IsHdrContent, state.PeakHeadroom);

    /// <summary>Writes this snapshot into <paramref name="state"/> with minimal collection notifications.</summary>
    public void Restore(ImageDocState state)
    {
        var frames = state.Frames;
        var common = Math.Min(frames.Count, Frames.Length);
        for (var i = 0; i < common; i++)
        {
            if (!ReferenceEquals(frames[i], Frames[i]))
            {
                frames[i] = Frames[i];
            }
        }

        while (frames.Count > Frames.Length)
        {
            frames.RemoveAt(frames.Count - 1);
        }

        for (var i = common; i < Frames.Length; i++)
        {
            frames.Add(Frames[i]);
        }

        state.DpiX = DpiX;
        state.DpiY = DpiY;
        state.ActiveSelection = Selection;
        state.SourceHasAlpha = SourceHasAlpha;
        if (!ReferenceEquals(state.GainMap, GainMap))
        {
            state.GainMap = GainMap;
        }

        state.IsHdrContent = IsHdrContent;
        state.PeakHeadroom = Math.Max(1.0, PeakHeadroom);
    }
}
