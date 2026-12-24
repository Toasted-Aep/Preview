using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// Page-level batch crop for <see cref="BatchCommandRouter"/>: applies one CropBox (in PDF user space) to the target pages of
/// every selected PDF, or removes the crop when the rectangle is <see langword="null"/>.
/// </summary>
/// <remarks>
/// The rectangle is clipped to each page's MediaBox; pages it does not overlap are left alone. Pages whose clipped boxes
/// differ get separate <see cref="PdfSetCropBoxCommand"/>s combined into one <see cref="CompositeCommand"/>, so the document
/// still receives a single undo step.
/// </remarks>
public sealed class PdfSetCropBoxBatchAction : IBatchableAction
{
    private readonly IPdfStructureEditor _editor;

    /// <summary>Initializes the action.</summary>
    /// <param name="editor">The structure editor.</param>
    /// <param name="cropBoxPoints">The crop box in PDF user space, or <see langword="null"/> to remove the crop.</param>
    public PdfSetCropBoxBatchAction(IPdfStructureEditor editor, RectD? cropBoxPoints)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        if (cropBoxPoints is { } crop && (crop.Normalize().IsEmpty || !double.IsFinite(crop.X) || !double.IsFinite(crop.Y)
            || !double.IsFinite(crop.Width) || !double.IsFinite(crop.Height)))
        {
            throw new ArgumentException("The crop box must be a finite, non-empty rectangle.", nameof(cropBoxPoints));
        }

        CropBox = cropBoxPoints?.Normalize();
    }

    /// <summary>Gets the requested crop box, or <see langword="null"/> to remove the crop.</summary>
    public RectD? CropBox { get; }

    /// <inheritdoc />
    public string Name => CropBox is null ? "Remove Crop" : "Crop";

    /// <inheritdoc />
    public bool AppliesTo(PreviewDocument doc) => PdfBatchTargets.CanEdit(doc, DocumentCapabilities.Crop);

    /// <inheritdoc />
    public ValueTask<IDocumentCommand?> CreateCommandAsync(PreviewDocument doc, IReadOnlyList<Guid> pageIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(doc);
        ct.ThrowIfCancellationRequested();
        var state = (PdfDocState)doc.Payload;
        var targets = PdfBatchTargets.Resolve(doc, pageIds);
        if (CropBox is not { } crop)
        {
            var cropped = targets.Where(id => state.FindPage(id) is { } page && state.GetEffectiveGeometry(page).CropBox is not null).ToArray();
            return ValueTask.FromResult<IDocumentCommand?>(cropped.Length == 0 ? null : new PdfSetCropBoxCommand(doc, _editor, cropped, null, Name));
        }

        var groups = new List<(RectD Box, List<Guid> Pages)>();
        foreach (var id in targets)
        {
            var page = state.FindPage(id);
            if (page is null)
            {
                continue;
            }

            var clipped = Intersect(crop, page.Geometry.MediaBox.Normalize());
            if (clipped is not { } box)
            {
                continue;
            }

            var group = groups.FindIndex(g => g.Box.IsNear(box, 1e-6));
            if (group < 0)
            {
                groups.Add((box, [id]));
            }
            else
            {
                groups[group].Pages.Add(id);
            }
        }

        IDocumentCommand? command = groups.Count switch
        {
            0 => null,
            1 => new PdfSetCropBoxCommand(doc, _editor, groups[0].Pages, groups[0].Box, Name),
            _ => new CompositeCommand(Name, groups.Select(g => (IDocumentCommand)new PdfSetCropBoxCommand(doc, _editor, g.Pages, g.Box, Name)), CommandCategory.Structural),
        };
        return ValueTask.FromResult(command);
    }

    private static RectD? Intersect(RectD a, RectD b)
    {
        var left = Math.Max(a.Left, b.Left);
        var top = Math.Max(a.Top, b.Top);
        var right = Math.Min(a.Right, b.Right);
        var bottom = Math.Min(a.Bottom, b.Bottom);
        return right - left >= 1 && bottom - top >= 1 ? new RectD(left, top, right - left, bottom - top) : null;
    }
}
