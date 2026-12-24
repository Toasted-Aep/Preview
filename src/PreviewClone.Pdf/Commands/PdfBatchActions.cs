using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// The PDF page-level batch actions (registered as a singleton; the parameterless ones are also registered as
/// <see cref="IBatchableAction"/>). Crop needs the user's rectangle, so it is created per use with <see cref="CreateCrop"/>.
/// </summary>
public sealed class PdfBatchActions
{
    private readonly IPdfStructureEditor _editor;

    /// <summary>Initializes the actions.</summary>
    /// <param name="editor">The structure editor.</param>
    public PdfBatchActions(IPdfStructureEditor editor)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        RotateLeft = new PdfRotatePagesBatchAction(editor, -1);
        RotateRight = new PdfRotatePagesBatchAction(editor, 1);
        RemoveCrop = new PdfSetCropBoxBatchAction(editor, null);
    }

    /// <summary>Gets the action that rotates pages 90° counter-clockwise.</summary>
    public PdfRotatePagesBatchAction RotateLeft { get; }

    /// <summary>Gets the action that rotates pages 90° clockwise.</summary>
    public PdfRotatePagesBatchAction RotateRight { get; }

    /// <summary>Gets the action that removes the CropBox of pages.</summary>
    public PdfSetCropBoxBatchAction RemoveCrop { get; }

    /// <summary>Gets every parameterless action.</summary>
    public IReadOnlyList<IBatchableAction> All => [RotateLeft, RotateRight, RemoveCrop];

    /// <summary>Creates a rotation by any number of quarter turns.</summary>
    /// <param name="quarterTurnsClockwise">The rotation (negative = counter-clockwise).</param>
    /// <returns>The action.</returns>
    public PdfRotatePagesBatchAction CreateRotate(int quarterTurnsClockwise) => new(_editor, quarterTurnsClockwise);

    /// <summary>Creates a crop to <paramref name="cropBoxPoints"/> (PDF user space).</summary>
    /// <param name="cropBoxPoints">The crop box, or <see langword="null"/> to remove the crop.</param>
    /// <returns>The action.</returns>
    public PdfSetCropBoxBatchAction CreateCrop(RectD? cropBoxPoints) => new(_editor, cropBoxPoints);
}
