using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.RedactionTestHelpers;

namespace PreviewClone.Pdf.Tests;

public sealed class RedactionGraphicsTests(PdfFixture fixture)
{
    // GraphicsPage: blue rect (50,100)-(350,200), red square (400,300)-(420,320), 4 pt line y = 400 from x 50 to 350.
    private static readonly RectD AcrossFill = new(150, 50, 100, 200);
    private static readonly RectD AroundSquare = new(390, 290, 40, 40);
    private static readonly RectD AcrossLine = new(150, 380, 100, 40);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Paths_FullyInsideAreRemoved_PartiallyCoveredAreCutAroundTheRedaction()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.GraphicsPage()));

        var report = await RedactAsync(handle, (0, AcrossFill), (0, AroundSquare), (0, AcrossLine));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.Equal(1, report.PathsRemoved);
        Assert.Equal(2, report.PathsClipped);
        var objects = await ReadObjectsAsync(handle, 0);
        var paths = objects.Where(o => o.Type == PdfiumConstants.PageObjPath && !(o.Fill.R == 0 && o.Fill.G == 0 && o.Fill.B == 0)).ToList();
        Assert.DoesNotContain(paths, p => p.Fill.R == 255 && p.Fill.G == 0);
        var intruders = await handle.InvokeAsync(d => CountPathsInside(d.GetPage(0), [AcrossFill, AroundSquare, AcrossLine]), Ct);
        Assert.Equal(0, intruders);

        var blue = Assert.Single(paths, p => p.Fill.B > 200 && p.Fill.R < 80);
        Assert.True(blue.Bounds.Left <= 50.5 && blue.Bounds.Right >= 349.5, $"The cut fill lost its outer extent: {blue.Bounds}");
    }

    [Fact]
    public async Task CutFill_StillRendersOutsideTheRedaction()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.GraphicsPage()));
        await RedactAsync(handle, (0, AcrossFill));

        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var image = await reopened.RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct);

        var outside = image.GetPixel(100, 792 - 150);
        var inside = image.GetPixel(200, 792 - 150);
        Assert.True(outside[0] > 180 && outside[2] < 100, "The fill left of the redaction disappeared."); // BGRA: blue channel high
        Assert.True(inside[0] < 16 && inside[1] < 16 && inside[2] < 16, "The redaction is not black.");
    }

    [Fact]
    public async Task ImagePixelsUnderTheRedaction_AreZeroed_OthersAreKept()
    {
        var bytes = await TestPdfFactory.CreateAsync(fixture.Worker, new TestPage(640, 480, Image: true));
        var handle = fixture.Handle(await fixture.OpenAsync(bytes));
        var redaction = new RectD(200, 120, 200, 160); // image 64x48 px over 640x480 pt: 10 pt per pixel

        var report = await RedactAsync(handle, (0, redaction));

        Assert.Equal(1, report.ImagesModified);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var pixels = await reopened.InvokeAsync(d => ReadImagePixels(d.GetPage(0)), Ct);
        Assert.Equal((64, 48), (pixels.Width, pixels.Height));
        for (var y = 0; y < 48; y++)
        {
            for (var x = 0; x < 64; x++)
            {
                var (b, g, r) = pixels.Pixel(x, y);
                var pageX = (x * 10) + 5;
                var pageY = 480 - ((y * 10) + 5);
                if (redaction.Inflate(-5).Contains(new PointD(pageX, pageY)))
                {
                    Assert.True(b == 0 && g == 0 && r == 0, $"Pixel {x},{y} under the redaction is ({r},{g},{b}).");
                }
                else if (!redaction.Inflate(5).Contains(new PointD(pageX, pageY)))
                {
                    Assert.Equal(200, r);
                }
            }
        }
    }

    [Fact]
    public async Task FormXObject_ChildrenAreHoisted_RedactedTextGoneEverywhere_OtherChildrenStay()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.GraphicsPage()));
        var rect = await FindAsync(handle, 0, "FORMSECRET");
        var before = await ReadCharsAsync(handle, 0);

        var report = await RedactAsync(handle, (0, rect));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.Equal(10, report.GlyphsRemoved);
        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle);
        var text = await reopened.GetPageTextAsync(0, Ct);
        Assert.DoesNotContain("FORMSECRET", text, StringComparison.Ordinal);
        Assert.Contains("FormKeep", text, StringComparison.Ordinal);
        AssertSurvivorsUnmoved(before, await ReadCharsAsync(reopened, 0), [rect]);
        Assert.False(PdfRawInspector.ContainsText(bytes, "FORMSECRET"), "The form XObject's old content survived in the file.");
    }

    [Fact]
    public async Task IntersectingAnnotation_IsRemoved()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.GraphicsPage()));
        Assert.Single(await handle.GetLinksAsync(0, Ct));

        await RedactAsync(handle, (0, AroundSquare));

        Assert.Empty(await handle.GetLinksAsync(0, Ct));
        var (_, bytes) = await SaveAndReopenAsync(fixture, handle);
        Assert.False(PdfRawInspector.ContainsText(bytes, "example.invalid/secret"));
    }

    [Fact]
    public async Task ShadingCrossingARedaction_IsReportedAsUnsafe()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.ImagesPage()));

        var report = await RedactAsync(handle, (0, RedactionPdfs.ShadingRedaction));

        Assert.True(report.HasWarnings);
        Assert.Contains(report.Warnings, w => w.Contains("shading", StringComparison.OrdinalIgnoreCase));
        Assert.False(report.Verified);
    }

    private static int CountPathsInside(nint page, RectD[] redactions)
    {
        var count = 0;
        for (var i = 0; i < PdfiumNative.FPDFPage_CountObjects(page); i++)
        {
            var o = PdfiumNative.FPDFPage_GetObject(page, i);
            if (PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjPath && !IsBlackBox(o, redactions)
                && redactions.Any(r => PageRedactor.PathIntersects(o, r.Inflate(-0.5))))
            {
                count++;
            }
        }

        return count;
    }

    private static unsafe bool IsBlackBox(nint path, RectD[] redactions)
    {
        float l, b, r, t;
        uint cr, cg, cb, ca;
        PdfiumNative.FPDFPageObj_GetBounds(path, &l, &b, &r, &t);
        PdfiumNative.FPDFPageObj_GetFillColor(path, &cr, &cg, &cb, &ca);
        var bounds = RectD.FromLTRB(l, b, r, t);
        return cr == 0 && cg == 0 && cb == 0 && redactions.Any(x => x.IsNear(bounds, 0.01));
    }

    private static unsafe ImagePixels ReadImagePixels(nint page)
    {
        for (var i = 0; i < PdfiumNative.FPDFPage_CountObjects(page); i++)
        {
            var o = PdfiumNative.FPDFPage_GetObject(page, i);
            if (PdfiumNative.FPDFPageObj_GetType(o) != PdfiumConstants.PageObjImage)
            {
                continue;
            }

            var bitmap = PdfiumNative.FPDFImageObj_GetBitmap(o);
            Assert.NotEqual(0, bitmap);
            try
            {
                var width = PdfiumNative.FPDFBitmap_GetWidth(bitmap);
                var height = PdfiumNative.FPDFBitmap_GetHeight(bitmap);
                var stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
                var format = PdfiumNative.FPDFBitmap_GetFormat(bitmap);
                var bpp = format == PdfiumConstants.BitmapBgr ? 3 : format == PdfiumConstants.BitmapGray ? 1 : 4;
                var data = new ReadOnlySpan<byte>(PdfiumNative.FPDFBitmap_GetBuffer(bitmap), stride * height).ToArray();
                return new ImagePixels(width, height, stride, bpp, data);
            }
            finally
            {
                PdfiumNative.FPDFBitmap_Destroy(bitmap);
            }
        }

        throw new InvalidOperationException("The page has no image.");
    }

    private sealed record ImagePixels(int Width, int Height, int Stride, int BytesPerPixel, byte[] Data)
    {
        public (byte B, byte G, byte R) Pixel(int x, int y)
        {
            var o = (y * Stride) + (x * BytesPerPixel);
            return BytesPerPixel == 1 ? (Data[o], Data[o], Data[o]) : (Data[o], Data[o + 1], Data[o + 2]);
        }
    }
}
