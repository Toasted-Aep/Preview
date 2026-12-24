using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Alternate text of PDF figures (M3-DESIGN §5): in a tagged PDF the text is the <c>/Alt</c> of the <c>Figure</c> structure
/// element that owns the image object's marked-content id (looked up through the parent tree, the structure tree and the
/// role map). Untagged documents report <see cref="PdfAltTextResult.NotTagged"/>; no structure is fabricated. PDFium has no
/// setter for structure elements, so writes are a small incremental update of the element followed by a reload (the open
/// document keeps its handle). Images are addressed like <see cref="PdfiumImageObjectEditor"/> does.
/// </summary>
public sealed class PdfiumAltTextService : IPdfAltTextService
{
    /// <inheritdoc/>
    public Task<bool> IsTaggedAsync(IPdfDocumentHandle handle, CancellationToken ct = default)
        => Resolve(handle).ReadFileAsync((_, reader) => PdfFileStructure.HasStructureTree(reader), ct);

    /// <inheritdoc/>
    public Task<string?> GetFigureAltTextAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ValidatePage(document, image.PageIndex);
        return document.ReadFileAsync(
            (d, reader) =>
            {
                var native = d.GetImageObject(image.PageIndex, image.ObjectIndex);
                if (native.Mcid is not { } mcid || PdfFileStructure.FindFigure(reader, image.PageIndex, mcid) is not { } figure)
                {
                    return null;
                }

                return reader.Resolve(figure.Element["Alt"]) is PdfString alt ? alt.ToText() : null;
            },
            ct);
    }

    /// <inheritdoc/>
    /// <exception cref="NotSupportedException">The document is encrypted and its key cannot be derived (the new text would have to be encrypted).</exception>
    public Task<PdfAltTextResult> SetFigureAltTextAsync(IPdfDocumentHandle handle, PdfImageObjectRef image, string? altText, CancellationToken ct = default)
    {
        var document = Resolve(handle);
        ValidatePage(document, image.PageIndex);
        return document.EditFileAsync(
            (d, update) =>
            {
                var reader = update.Reader;
                if (!PdfFileStructure.HasStructureTree(reader))
                {
                    return PdfAltTextResult.NotTagged;
                }

                var native = d.GetImageObject(image.PageIndex, image.ObjectIndex);
                if (native.Mcid is not { } mcid || PdfFileStructure.FindFigure(reader, image.PageIndex, mcid) is not { } figure)
                {
                    return PdfAltTextResult.NoFigure;
                }

                var text = altText?.Trim();
                if (string.IsNullOrEmpty(text))
                {
                    if (!figure.Element.ContainsKey("Alt"))
                    {
                        return PdfAltTextResult.Written;
                    }

                    figure.Element["Alt"] = null;
                }
                else
                {
                    update.RequirePlainText();
                    figure.Element["Alt"] = PdfIncrementalUpdate.TextString(text);
                }

                update.Replace(figure.Number, reader.GetObject(figure.Number) ?? figure.Element);
                return PdfAltTextResult.Written;
            },
            ct);
    }

    private static void ValidatePage(PdfiumDocumentHandle document, int pageIndex)
    {
        if (pageIndex < 0 || pageIndex >= document.PageCount)
        {
            throw new ArgumentOutOfRangeException(nameof(pageIndex), pageIndex, $"The document has {document.PageCount} page(s).");
        }
    }

    private static PdfiumDocumentHandle Resolve(IPdfDocumentHandle handle)
    {
        ArgumentNullException.ThrowIfNull(handle);
        return handle as PdfiumDocumentHandle
            ?? throw new ArgumentException("The handle was not created by the PDFium engine.", nameof(handle));
    }
}
