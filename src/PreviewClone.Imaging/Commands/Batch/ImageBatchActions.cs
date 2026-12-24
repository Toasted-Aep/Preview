using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Imaging.Commands.Batch;

/// <summary>Base class of batch actions that apply to writable image documents (one command per document).</summary>
public abstract class ImageBatchAction : IBatchableAction
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="name">The action name shown in menus and batch results.</param>
    /// <param name="transforms">The transform service.</param>
    protected ImageBatchAction(string name, IImageTransformService transforms)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Transforms = transforms ?? throw new ArgumentNullException(nameof(transforms));
    }

    /// <inheritdoc />
    public string Name { get; }

    /// <summary>Gets the transform service.</summary>
    protected IImageTransformService Transforms { get; }

    /// <inheritdoc />
    public bool AppliesTo(PreviewDocument doc)
        => doc is { Kind: DocumentKind.Image, IsReadOnly: false, IsDisposed: false, Payload: ImageDocState { Frames.Count: > 0 } };

    /// <inheritdoc />
    /// <remarks>Page identifiers are ignored: image edits apply to every frame of the document.</remarks>
    public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ct.ThrowIfCancellationRequested();
        return ValueTask.FromResult(AppliesTo(doc) ? CreateCommand(doc.GetPayload<ImageDocState>()) : null);
    }

    /// <summary>Creates the command for one document's payload.</summary>
    /// <param name="state">The payload.</param>
    /// <returns>The command, or <see langword="null"/> when there is nothing to do.</returns>
    protected abstract IDocumentCommand? CreateCommand(ImageDocState state);
}

/// <summary>Rotate Left / Rotate Right / Rotate 180 applied to every selected image.</summary>
public sealed class RotateImageBatchAction : ImageBatchAction
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="quarterTurnsClockwise">The quarter turns clockwise (-1 = Rotate Left, 1 = Rotate Right).</param>
    /// <param name="transforms">The transform service.</param>
    public RotateImageBatchAction(int quarterTurnsClockwise, IImageTransformService transforms)
        : base((((quarterTurnsClockwise % 4) + 4) % 4) switch { 1 => "Rotate Right", 2 => "Rotate 180°", 3 => "Rotate Left", _ => "Rotate" }, transforms)
    {
        QuarterTurnsClockwise = quarterTurnsClockwise;
    }

    /// <summary>Gets the quarter turns clockwise.</summary>
    public int QuarterTurnsClockwise { get; }

    /// <inheritdoc />
    protected override IDocumentCommand? CreateCommand(ImageDocState state)
        => ((QuarterTurnsClockwise % 4) + 4) % 4 == 0 ? null : new RotateImageCommand(state, QuarterTurnsClockwise, Transforms);
}

/// <summary>Flip Horizontal / Flip Vertical applied to every selected image.</summary>
public sealed class FlipImageBatchAction : ImageBatchAction
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="axis">The mirror axis.</param>
    /// <param name="transforms">The transform service.</param>
    public FlipImageBatchAction(FlipAxis axis, IImageTransformService transforms)
        : base(axis == FlipAxis.Horizontal ? "Flip Horizontal" : "Flip Vertical", transforms)
    {
        Axis = axis;
    }

    /// <summary>Gets the mirror axis.</summary>
    public FlipAxis Axis { get; }

    /// <inheritdoc />
    protected override IDocumentCommand? CreateCommand(ImageDocState state) => new FlipImageCommand(state, Axis, Transforms);
}

/// <summary>The Adjust Size settings applied to every image of a batch (each image keeps its own aspect ratio and DPI basis).</summary>
/// <param name="Width">The requested width in <paramref name="Unit"/>.</param>
/// <param name="Height">The requested height in <paramref name="Unit"/>.</param>
/// <param name="Unit">The unit of the width and height.</param>
/// <param name="Resolution">The requested resolution in DPI, or <see langword="null"/> to keep each image's resolution.</param>
public sealed record ResizeImageSpec(double Width, double Height, LengthUnit Unit, double? Resolution = null)
{
    /// <summary>Gets a value indicating whether the aspect ratio is kept (the width drives).</summary>
    public bool ScaleProportionally { get; init; } = true;

    /// <summary>Gets a value indicating whether pixels are resampled (otherwise only the DPI changes).</summary>
    public bool Resample { get; init; } = true;

    /// <summary>Gets the driving field when scaling proportionally.</summary>
    public AdjustSizeDriver Driver { get; init; } = AdjustSizeDriver.Width;

    /// <summary>Gets an optional Fit-into preset that overrides the width and height.</summary>
    public AdjustSizeFitPreset? FitPreset { get; init; }

    /// <summary>Gets the resampling filter.</summary>
    public ResampleFilter Filter { get; init; } = ResampleFilter.Lanczos;
}

/// <summary>Adjust Size applied to every selected image through <see cref="AdjustSizeCalculator"/>.</summary>
public sealed class ResizeImageBatchAction : ImageBatchAction
{
    private readonly AdjustSizeCalculator _calculator = new();

    /// <summary>Initializes a new instance.</summary>
    /// <param name="spec">The settings.</param>
    /// <param name="transforms">The transform service.</param>
    public ResizeImageBatchAction(ResizeImageSpec spec, IImageTransformService transforms)
        : base("Adjust Size", transforms)
    {
        Spec = spec ?? throw new ArgumentNullException(nameof(spec));
    }

    /// <summary>Gets the settings.</summary>
    public ResizeImageSpec Spec { get; }

    /// <summary>Computes the result for one payload.</summary>
    /// <param name="state">The payload.</param>
    /// <returns>The calculator result.</returns>
    public AdjustSizeResult Calculate(ImageDocState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var request = new AdjustSizeRequest(state.PixelWidth, state.PixelHeight, state.DpiX, state.DpiY, Spec.Width, Spec.Height, Spec.Unit, Spec.Resolution ?? state.DpiX)
        {
            ScaleProportionally = Spec.ScaleProportionally,
            Resample = Spec.Resample,
            Driver = Spec.Driver,
            FitPreset = Spec.FitPreset,
            BytesPerPixel = state.Frames[0].BytesPerPixel,
            FrameCount = state.Frames.Count,
        };
        return _calculator.Calculate(request);
    }

    /// <inheritdoc />
    protected override IDocumentCommand? CreateCommand(ImageDocState state)
    {
        var result = Calculate(state);
        return result.IsNoOp ? null : ResizeImageCommand.FromAdjustSize(state, result, Transforms, Spec.Filter);
    }
}
