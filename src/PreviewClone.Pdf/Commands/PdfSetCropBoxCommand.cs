using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Pdf.Commands;

/// <summary>
/// Sets (Crop to Selection) or clears the CropBox of pages. A set crop is recorded in <see cref="PdfDocState.CropBoxes"/>;
/// clearing also removes the file's original crop from the page geometry. Undo restores each page's exact previous crop.
/// </summary>
public sealed class PdfSetCropBoxCommand : PdfStructureCommand
{
    private readonly Guid[] _pageIds;
    private List<PreviousCrop>? _previous;

    /// <summary>Initializes the command.</summary>
    /// <param name="document">The PDF document.</param>
    /// <param name="editor">The structure editor.</param>
    /// <param name="pageIds">The target pages.</param>
    /// <param name="cropBox">The crop box in PDF user space, or <see langword="null"/> to clear it.</param>
    /// <param name="description">The undo menu text.</param>
    public PdfSetCropBoxCommand(PreviewDocument document, IPdfStructureEditor editor, IReadOnlyList<Guid> pageIds, RectD? cropBox, string? description = null)
        : base(document, editor, description ?? (cropBox is null ? "Remove Crop" : "Crop"))
    {
        ArgumentNullException.ThrowIfNull(pageIds);
        _pageIds = [.. pageIds.Distinct()];
        CropBox = cropBox?.Normalize();
    }

    /// <summary>Gets the crop box applied by <see cref="ExecuteAsync"/>, or <see langword="null"/> when it clears.</summary>
    public RectD? CropBox { get; }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        var indices = ResolveIndices(_pageIds);
        var previous = indices.Select(i =>
        {
            var page = State.PageOrder[i];
            var hadEntry = State.CropBoxes.TryGetValue(page.Id, out var entry);
            return new PreviousCrop(page.Id, hadEntry, entry, page.Geometry);
        }).ToList();

        await Editor.SetCropBoxAsync(Handle, indices, CropBox, ct);
        _previous = previous;
        foreach (var index in indices)
        {
            var page = State.PageOrder[index];
            if (CropBox is { } crop)
            {
                // Keep the page's geometry in step with the native /CropBox (readers of PdfPageRef.Geometry see it too).
                State.CropBoxes[page.Id] = crop;
                State.PageOrder[index] = page with { Geometry = page.Geometry.WithCropBox(crop) };
            }
            else
            {
                State.CropBoxes.Remove(page.Id);
                State.PageOrder[index] = page with { Geometry = page.Geometry.WithCropBox(null) };
            }
        }
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        if (_previous is null)
        {
            throw new InvalidOperationException("The command has not been executed.");
        }

        // Pages that shared a previous crop are restored together (null = no crop).
        foreach (var group in _previous.GroupBy(p => p.EffectiveCrop))
        {
            var indices = group.Select(p => State.IndexOfPage(p.PageId)).Where(i => i >= 0).ToArray();
            if (indices.Length > 0)
            {
                await Editor.SetCropBoxAsync(Handle, indices, group.Key, ct);
            }
        }

        foreach (var previous in _previous)
        {
            var index = State.IndexOfPage(previous.PageId);
            if (index < 0)
            {
                continue;
            }

            if (previous.HadEntry)
            {
                State.CropBoxes[previous.PageId] = previous.Entry;
            }
            else
            {
                State.CropBoxes.Remove(previous.PageId);
            }

            State.PageOrder[index] = State.PageOrder[index] with { Geometry = previous.Geometry };
        }

        _previous = null;
    }

    private sealed record PreviousCrop(Guid PageId, bool HadEntry, RectD Entry, Core.Coordinates.PdfPageGeometry Geometry)
    {
        public RectD? EffectiveCrop => HadEntry ? Entry : Geometry.CropBox;
    }
}
