using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Imaging.Commands;

/// <summary>The outcome of asking for an image edit command.</summary>
/// <param name="Command">The command to push onto the document's undo stack, or <see langword="null"/> when the alpha guardrail blocked it.</param>
/// <param name="Guardrail">The alpha guardrail decision.</param>
public sealed record ImageEditResult(IDocumentCommand? Command, AlphaGuardrailDecision Guardrail)
{
    /// <summary>Gets a value indicating whether the caller must offer Convert to PNG / Cancel before editing.</summary>
    public bool RequiresConversionToPng => Guardrail.IsConversionRequired;

    /// <summary>Creates an allowed result.</summary>
    /// <param name="command">The command.</param>
    /// <returns>The result.</returns>
    public static ImageEditResult Allowed(IDocumentCommand command) => new(command ?? throw new ArgumentNullException(nameof(command)), AlphaGuardrailDecision.NotRequired);
}

/// <summary>
/// Creates the undoable image edit commands for a document. Edits that would introduce transparency (Delete with a
/// selection, non-rectangular crop) consult <see cref="IAlphaGuardrail"/> first and, for opaque source formats such as
/// JPEG and BMP, return <see cref="ImageEditResult.RequiresConversionToPng"/> instead of a command; after the user
/// confirms, push <see cref="CreateConvertToPng"/> and ask again. Nothing here mutates the document; the caller pushes
/// the returned command onto <see cref="PreviewDocument.UndoStack"/>.
/// </summary>
public sealed class ImageEditService
{
    private readonly IImageTransformService _transforms;
    private readonly IAlphaGuardrail _guardrail;

    /// <summary>Initializes a new instance.</summary>
    /// <param name="transforms">The transform service.</param>
    /// <param name="guardrail">The alpha guardrail.</param>
    public ImageEditService(IImageTransformService transforms, IAlphaGuardrail guardrail)
    {
        _transforms = transforms ?? throw new ArgumentNullException(nameof(transforms));
        _guardrail = guardrail ?? throw new ArgumentNullException(nameof(guardrail));
    }

    /// <summary>Creates a rotation by quarter turns (Rotate Left = -1, Rotate Right = 1).</summary>
    /// <param name="document">An image document.</param>
    /// <param name="quarterTurnsClockwise">The quarter turns clockwise.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreateRotate(PreviewDocument document, int quarterTurnsClockwise)
        => new RotateImageCommand(GetState(document), quarterTurnsClockwise, _transforms);

    /// <summary>Creates a horizontal or vertical flip.</summary>
    /// <param name="document">An image document.</param>
    /// <param name="axis">The mirror axis.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreateFlip(PreviewDocument document, FlipAxis axis)
        => new FlipImageCommand(GetState(document), axis, _transforms);

    /// <summary>Creates an Adjust Size command from a calculator result.</summary>
    /// <param name="document">An image document.</param>
    /// <param name="result">The <see cref="AdjustSizeCalculator"/> result.</param>
    /// <param name="filter">The resampling filter.</param>
    /// <returns>The command, or <see langword="null"/> when the result changes nothing.</returns>
    public IDocumentCommand? CreateResize(PreviewDocument document, AdjustSizeResult result, ResampleFilter filter = ResampleFilter.Lanczos)
    {
        ArgumentNullException.ThrowIfNull(result);
        return result.IsNoOp ? null : ResizeImageCommand.FromAdjustSize(GetState(document), result, _transforms, filter);
    }

    /// <summary>Creates a crop (Ctrl+K). A non-rectangular <paramref name="mask"/> makes the outside transparent and goes through the guardrail.</summary>
    /// <param name="document">An image document.</param>
    /// <param name="rect">The crop rectangle in image pixels.</param>
    /// <param name="mask">An optional ellipse, lasso or bitmap selection.</param>
    /// <returns>The command, or a guardrail block.</returns>
    public ImageEditResult CreateCrop(PreviewDocument document, PixelRect rect, SelectionMask? mask = null)
    {
        var command = new CropImageCommand(GetState(document), rect, _transforms, mask);
        return command.IntroducesTransparency ? Guard(document, command) : ImageEditResult.Allowed(command);
    }

    /// <summary>
    /// Creates Remove Background (M3) from a subject mask, honouring the alpha guardrail: when the source format cannot
    /// store alpha (JPEG, BMP, ...) the result carries no command and <see cref="ImageEditResult.RequiresConversionToPng"/>
    /// until the caller has asked the user and passes <paramref name="convertToPngIfRequired"/> = <see langword="true"/>
    /// ("Convert to PNG"); the command is then "Convert to PNG" + "Remove Background" as one undo step. Cancel = do nothing.
    /// </summary>
    /// <param name="document">An image document.</param>
    /// <param name="mask">The subject mask (255 = keep) for the frame.</param>
    /// <param name="frameIndex">The frame to edit (the current frame).</param>
    /// <param name="convertToPngIfRequired">The user's guardrail decision: convert the document to PNG first when needed.</param>
    /// <returns>The command, or the guardrail decision without a command.</returns>
    public ImageEditResult CreateRemoveBackground(PreviewDocument document, AlphaMask mask, int frameIndex = 0, bool convertToPngIfRequired = false)
    {
        ArgumentNullException.ThrowIfNull(mask);
        var command = new RemoveBackgroundCommand(GetState(document), mask, frameIndex);
        var decision = _guardrail.Evaluate(document, CommandCategory.Raster, introducesTransparency: true);
        if (!decision.IsConversionRequired)
        {
            return new ImageEditResult(command, decision);
        }

        return convertToPngIfRequired
            ? new ImageEditResult(new CompositeCommand(command.Description, [CreateConvertToPng(document), command], CommandCategory.Raster), decision)
            : new ImageEditResult(null, decision);
    }

    /// <summary>
    /// Runs foreground extraction on the frame through the Vision Service and creates Remove Background (see
    /// <see cref="CreateRemoveBackground(PreviewDocument, AlphaMask, int, bool)"/>). The guardrail is evaluated first, so the
    /// model does not run when the caller still has to ask the user.
    /// </summary>
    /// <param name="document">An image document.</param>
    /// <param name="vision">The Vision Service.</param>
    /// <param name="frameIndex">The frame to edit.</param>
    /// <param name="convertToPngIfRequired">The user's guardrail decision.</param>
    /// <param name="options">The extraction options, or <see langword="null"/> for the defaults.</param>
    /// <param name="ct">The cancellation token (Esc).</param>
    /// <returns>The result.</returns>
    public async Task<ImageEditResult> CreateRemoveBackgroundAsync(
        PreviewDocument document,
        IVisionService vision,
        int frameIndex = 0,
        bool convertToPngIfRequired = false,
        ForegroundOptions? options = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(vision);
        var state = GetState(document);
        ArgumentOutOfRangeException.ThrowIfNegative(frameIndex);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(frameIndex, state.Frames.Count);
        var decision = _guardrail.Evaluate(document, CommandCategory.Raster, introducesTransparency: true);
        if (decision.IsConversionRequired && !convertToPngIfRequired)
        {
            return new ImageEditResult(null, decision);
        }

        var frame = state.Frames[frameIndex];
        var mask = await vision.ExtractForegroundAsync(frame, options ?? ForegroundOptions.Default, ct).ConfigureAwait(true);
        ct.ThrowIfCancellationRequested();
        return CreateRemoveBackground(document, mask, frameIndex, convertToPngIfRequired);
    }

    /// <summary>Creates Delete-to-transparency for a selection.</summary>
    /// <param name="document">An image document.</param>
    /// <param name="selection">The selection in image pixels.</param>
    /// <param name="frameIndex">The frame to edit, or <see langword="null"/> for every frame.</param>
    /// <returns>The command, or a guardrail block.</returns>
    public ImageEditResult CreateEraseSelection(PreviewDocument document, SelectionMask selection, int? frameIndex = null)
        => Guard(document, new EraseSelectionCommand(GetState(document), selection, frameIndex));

    /// <summary>Creates the undoable "Convert to PNG" step that lets transparency-introducing edits proceed.</summary>
    /// <param name="document">An image document.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreateConvertToPng(PreviewDocument document)
    {
        var state = GetState(document);
        return new PropertyChangeCommand<string?>("Convert to PNG", CommandCategory.Raster, () => state.SourceFormatId, v => state.SourceFormatId = v, WellKnownFormatIds.Png);
    }

    /// <summary>Creates deletion of frames.</summary>
    /// <param name="document">A multi-frame image document.</param>
    /// <param name="frameIndices">The frames to delete.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreateDeleteFrames(PreviewDocument document, IReadOnlyList<int> frameIndices)
        => new DeleteFramesCommand(GetState(document), frameIndices);

    /// <summary>Creates a frame reorder.</summary>
    /// <param name="document">A multi-frame image document.</param>
    /// <param name="newOrder">The permutation.</param>
    /// <returns>The command.</returns>
    public IDocumentCommand CreateReorderFrames(PreviewDocument document, IReadOnlyList<int> newOrder)
        => new ReorderFramesCommand(GetState(document), newOrder);

    private ImageEditResult Guard(PreviewDocument document, IDocumentCommand command)
    {
        var decision = _guardrail.Evaluate(document, CommandCategory.Raster, introducesTransparency: true);
        return decision.IsConversionRequired ? new ImageEditResult(null, decision) : new ImageEditResult(command, decision);
    }

    private static ImageDocState GetState(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.IsReadOnly)
        {
            throw new InvalidOperationException($"\"{document.DisplayName}\" is read-only.");
        }

        return document.GetPayload<ImageDocState>();
    }
}
