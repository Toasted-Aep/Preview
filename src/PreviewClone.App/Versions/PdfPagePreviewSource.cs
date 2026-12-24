using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Versions;

/// <summary>PDF pages rendered by the PDF engine through the document's handle (pages in display order, with annotations).</summary>
internal sealed class PdfPagePreviewSource : IPagePreviewSource
{
    private const double MaxPixelsPerPoint = 6;
    private readonly IPdfDocumentHandle _handle;
    private readonly PdfDocState _pdf;

    /// <summary>Initializes a new instance of the <see cref="PdfPagePreviewSource"/> class.</summary>
    /// <param name="handle">The engine handle of the document.</param>
    /// <param name="pdf">The document's PDF state (page order and effective geometry).</param>
    public PdfPagePreviewSource(IPdfDocumentHandle handle, PdfDocState pdf)
    {
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _pdf = pdf ?? throw new ArgumentNullException(nameof(pdf));
    }

    /// <inheritdoc />
    public int PageCount => Math.Min(_pdf.PageCount, _handle.PageCount);

    /// <inheritdoc />
    public bool IsPaper => true;

    /// <inheritdoc />
    public SizeD GetPageSize(int index)
    {
        var size = _pdf.GetEffectiveGeometry(_pdf.PageOrder[index]).DisplaySizePoints;
        return size.Width > 0 && size.Height > 0 ? size : new SizeD(612, 792);
    }

    /// <inheritdoc />
    public Task<ImageFrameBuffer> RenderAsync(int index, int pixelWidth, CancellationToken ct)
    {
        var size = GetPageSize(index);
        var ppp = Math.Clamp(pixelWidth / size.Width, 0.05, MaxPixelsPerPoint);
        return _handle.RenderAsync(new PdfRenderRequest(index, ppp, null, PdfRenderRequest.DefaultDisplayFlags, PdfRenderPurpose.Display), ct);
    }
}
