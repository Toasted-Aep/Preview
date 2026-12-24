using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Commands;

/// <summary>Rotates every frame by quarter turns (pixel-exact); odd turns swap the horizontal and vertical resolution.</summary>
public sealed class RotateImageCommand : ImageFramesCommand
{
    private readonly IImageTransformService _transforms;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="state">The image payload.</param>
    /// <param name="quarterTurnsClockwise">Quarter turns clockwise (negative values rotate counter-clockwise).</param>
    /// <param name="transforms">The transform service.</param>
    public RotateImageCommand(ImageDocState state, int quarterTurnsClockwise, IImageTransformService transforms)
        : base(Describe(quarterTurnsClockwise), state)
    {
        _transforms = transforms ?? throw new ArgumentNullException(nameof(transforms));
        QuarterTurnsClockwise = Normalize(quarterTurnsClockwise);
    }

    /// <summary>Gets the normalised number of clockwise quarter turns (0 to 3).</summary>
    public int QuarterTurnsClockwise { get; }

    internal override ImageStateSnapshot Apply(ImageStateSnapshot before, CancellationToken ct)
    {
        if (QuarterTurnsClockwise == 0)
        {
            return before;
        }

        var frames = new ImageFrameBuffer[before.Frames.Length];
        for (var i = 0; i < frames.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            frames[i] = _transforms.Rotate90(before.Frames[i], QuarterTurnsClockwise);
        }

        var swap = QuarterTurnsClockwise % 2 == 1;
        return before with
        {
            Frames = frames,
            DpiX = swap ? before.DpiY : before.DpiX,
            DpiY = swap ? before.DpiX : before.DpiY,
            Selection = null,
            GainMap = GainMapEdits.Rotate(before.GainMap, QuarterTurnsClockwise, _transforms),
        };
    }

    private static int Normalize(int turns) => ((turns % 4) + 4) % 4;

    private static string Describe(int turns) => Normalize(turns) switch
    {
        1 => "Rotate Right",
        2 => "Rotate 180°",
        3 => "Rotate Left",
        _ => "Rotate",
    };
}
