using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Vision.Tests.TestSupport;

/// <summary>A one-page fake PDF handle: page text with 10 pt wide characters on 14 pt lines from the top, optional image regions
/// and a render callback. Exposes a public <c>long Revision</c> like the PDFium handle.</summary>
internal sealed class FakePdfHandle(PdfPageGeometry geometry, string text) : IPdfDocumentHandle
{
    public const double CharWidth = 10;
    public const double LineHeight = 14;
    public const double Margin = 20;

    public long Revision { get; set; }

    public string Text { get; set; } = text;

    public IReadOnlyList<PdfImageRegion> Regions { get; set; } = [];

    public Func<PdfRenderRequest, ImageFrameBuffer>? Render { get; set; }

    public int RenderCount { get; private set; }

    public int PageCount => 1;

    public Task<PdfPageGeometry> GetPageGeometryAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult(geometry);

    public Task<string?> GetPageLabelAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task<ImageFrameBuffer> RenderAsync(PdfRenderRequest request, CancellationToken ct = default)
    {
        RenderCount++;
        var (w, h) = request.GetPagePixelSize(geometry.DisplaySizePoints);
        return Task.FromResult(Render?.Invoke(request) ?? TestImages.Page(w, h));
    }

    public Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult(Text);

    /// <summary>Character <c>i</c> sits in column (i − line start) of its line, lines stacked from the top of the page.</summary>
    public Task<IReadOnlyList<RectD>> GetTextRectsAsync(int pageIndex, int start, int count, CancellationToken ct = default)
    {
        var lineStart = Text.LastIndexOf('\n', Math.Max(0, start - 1)) + 1;
        if (start == 0)
        {
            lineStart = 0;
        }

        var line = Text[..start].Count(c => c == '\n');
        var top = geometry.MediaBox.Height - Margin - (line * LineHeight);
        var x = Margin + ((start - lineStart) * CharWidth);
        return Task.FromResult<IReadOnlyList<RectD>>([RectD.FromLTRB(x, top - 12, x + (count * CharWidth), top)]);
    }

    public Task<IReadOnlyList<PdfImageRegion>> GetImageRegionsAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult(Regions);

    public Task<IReadOnlyList<PdfSearchHit>> SearchAsync(string query, PdfSearchOptions options, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<PdfOutlineNode>> GetOutlineAsync(CancellationToken ct = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<PdfLinkInfo>> GetLinksAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<PdfFormFieldInfo>> GetFormFieldsAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<PdfSecurityInfo> GetSecurityAsync(CancellationToken ct = default) => throw new NotSupportedException();

    public Task<int> GetTextCharIndexAtAsync(int pageIndex, PointD point, CancellationToken ct = default) => throw new NotSupportedException();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public static PdfImageRegion FullPageImage(PdfPageGeometry page, ImageContentClass cls = ImageContentClass.ContinuousTone)
    {
        var b = page.MediaBox;
        return new PdfImageRegion(0, [b.BottomLeft, b.BottomRight, b.TopRight, b.TopLeft], b, cls);
    }
}
