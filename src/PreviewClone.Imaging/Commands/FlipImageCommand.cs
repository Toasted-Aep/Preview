using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>Mirrors every frame horizontally or vertically (pixel-exact).</summary>
public sealed class FlipImageCommand : ImageFramesCommand
{
    private readonly IImageTransformService _transforms;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="axis">The mirror axis.</param>
    /// <param name="transforms">The transform service.</param>
    public FlipImageCommand(ImageDocState state, FlipAxis axis, IImageTransformService transforms)
        : base(axis == FlipAxis.Horizontal ? "Flip Horizontal" : "Flip Vertical", state)
    {
        _transforms = transforms ?? throw new ArgumentNullException(nameof(transforms));
        Axis = axis;
    }

    /// <summary>Gets the mirror axis.</summary>
    public FlipAxis Axis { get; }

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        var frames = new ImageFrameBuffer[before.Frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            frames[i] = _transforms.Flip(before.Frames[i], Axis);
        }

        return before with { Frames = frames, Selection = null, GainMap = GainMapEdits.Flip(before.GainMap, Axis, _transforms) };
    }
}
