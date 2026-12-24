using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    /// <summary>The longest side of the sample an image is classified from (M2-DESIGN §3: at most 64×64).</summary>
    public const int ImageSampleMaxSide = 64;

    /// <summary>Images with more source pixels than this are sampled from a matrix-sized rendering instead.</summary>
    private const long MaxDecodePixels = 40_000_000;

    /// <summary>Form XObject nesting limit (malformed files can nest absurdly deep).</summary>
    private const int MaxFormDepth = 32;

    /// <summary>
    /// Finds every image object on a page, recursing into form XObjects, with its rotated quad in page user space and its
    /// <see cref="ImageContentClass"/> from a point-sampled (≤ 64×64) rendering, and every qualifying chromatic filled path
    /// (<see cref="ImageContentClass.ChromaticFill"/>, M2-DESIGN §3 bucket 3) with its exact page-space outline. The document
    /// is never modified.
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <param name="ct">A cancellation token, checked between objects.</param>
    /// <returns>The regions in painting order.</returns>
    public IReadOnlyList<PdfImageRegion> ReadImageRegions(int index, CancellationToken ct)
    {
        using var pin = PinPage(index);
        var page = pin.Page;
        var regions = new List<PdfImageRegion>();
        var pageArea = (double)PdfiumNative.FPDF_GetPageWidthF(page) * PdfiumNative.FPDF_GetPageHeightF(page);
        var budget = new ChromaticFillBudget();
        var count = PdfiumNative.FPDFPage_CountObjects(page);
        for (var i = 0; i < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            VisitImages(page, PdfiumNative.FPDFPage_GetObject(page, i), Matrix2D.Identity, null, 0, index, pageArea, regions, budget, ct);
        }

        if (budget.Exceeded)
        {
            // Too many (or too complex) chromatic fills: the page falls back to two buckets rather than keeping some of them.
            regions.RemoveAll(r => r.Class == ImageContentClass.ChromaticFill);
        }

        return regions;
    }

    /// <summary>Reads the matrix of a page object (relative to its page or containing form).</summary>
    /// <param name="pageObject">The page object.</param>
    /// <returns>The matrix, identity on failure.</returns>
    internal static Matrix2D GetObjectMatrix(nint pageObject)
    {
        FsMatrix m;
        return PdfiumNative.FPDFPageObj_GetMatrix(pageObject, &m) != 0
            ? new Matrix2D(m.A, m.B, m.C, m.D, m.E, m.F)
            : Matrix2D.Identity;
    }

    /// <summary>Returns the four page-space corners of an image placed by <paramref name="imageToPage"/> (unit square).</summary>
    /// <param name="imageToPage">The image matrix composed with its form matrices.</param>
    /// <returns>The quad.</returns>
    internal static PointD[] UnitSquareQuad(Matrix2D imageToPage) =>
    [
        imageToPage.Transform(new PointD(0, 0)),
        imageToPage.Transform(new PointD(1, 0)),
        imageToPage.Transform(new PointD(1, 1)),
        imageToPage.Transform(new PointD(0, 1)),
    ];

    /// <summary>
    /// Point-samples a PDFium bitmap down to at most <paramref name="maxSide"/> pixels per side (nearest neighbour keeps a
    /// bilevel scan bilevel; averaging would invent grey levels and misclassify it).
    /// </summary>
    /// <param name="bitmap">The <c>FPDF_BITMAP</c>.</param>
    /// <param name="maxSide">The longest output side.</param>
    /// <returns>A straight-alpha BGRA sample, or <see langword="null"/> for an unsupported bitmap format.</returns>
    internal static ImageFrameBuffer? SampleBitmap(nint bitmap, int maxSide)
    {
        var width = PdfiumNative.FPDFBitmap_GetWidth(bitmap);
        var height = PdfiumNative.FPDFBitmap_GetHeight(bitmap);
        var stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
        var format = PdfiumNative.FPDFBitmap_GetFormat(bitmap);
        var source = (byte*)PdfiumNative.FPDFBitmap_GetBuffer(bitmap);
        var bytesPerPixel = format switch
        {
            PdfiumConstants.BitmapGray => 1,
            PdfiumConstants.BitmapBgr => 3,
            PdfiumConstants.BitmapBgrx or PdfiumConstants.BitmapBgra => 4,
            _ => 0,
        };
        if (width <= 0 || height <= 0 || source is null || bytesPerPixel == 0 || stride < width * bytesPerPixel)
        {
            return null;
        }

        var scale = Math.Min(1.0, maxSide / (double)Math.Max(width, height));
        var outWidth = Math.Clamp((int)Math.Round(width * scale), 1, maxSide);
        var outHeight = Math.Clamp((int)Math.Round(height * scale), 1, maxSide);
        var sample = ImageFrameBuffer.Create(outWidth, outHeight, PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < outHeight; y++)
        {
            var sy = Math.Min(height - 1, (int)((y + 0.5) * height / outHeight));
            var row = sample.GetRow(y);
            var sourceRow = source + ((long)sy * stride);
            for (var x = 0; x < outWidth; x++)
            {
                var sx = Math.Min(width - 1, (int)((x + 0.5) * width / outWidth));
                var p = sourceRow + (sx * bytesPerPixel);
                var o = x * 4;
                if (bytesPerPixel == 1)
                {
                    row[o] = row[o + 1] = row[o + 2] = p[0];
                    row[o + 3] = 255;
                }
                else
                {
                    row[o] = p[0];
                    row[o + 1] = p[1];
                    row[o + 2] = p[2];
                    row[o + 3] = format == PdfiumConstants.BitmapBgra ? p[3] : (byte)255;
                }
            }
        }

        return sample;
    }

    /// <summary>Intersects two optional clip rectangles (<see langword="null"/> = unclipped).</summary>
    /// <param name="a">The first clip.</param>
    /// <param name="b">The second clip.</param>
    /// <returns>The intersection.</returns>
    internal static RectD? IntersectClips(RectD? a, RectD? b)
        => a is { } x ? (b is { } y ? x.Intersect(y) : x) : b;

    // `parent` maps the object's containing stream space to the page; `inheritedClip` is the page-space clip of the enclosing
    // form objects (PDFium keeps a form object's own clip on the form object, not on its children).
    private void VisitImages(nint page, nint pageObject, Matrix2D parent, RectD? inheritedClip, int depth, int pageIndex, double pageArea, List<PdfImageRegion> regions, ChromaticFillBudget budget, CancellationToken ct)
    {
        if (pageObject == 0)
        {
            return;
        }

        switch (PdfiumNative.FPDFPageObj_GetType(pageObject))
        {
            case PdfiumConstants.PageObjImage:
                {
                    var imageToPage = GetObjectMatrix(pageObject) * parent;
                    if (Math.Abs(imageToPage.Determinant) < 1e-9)
                    {
                        return;
                    }

                    var quad = UnitSquareQuad(imageToPage);
                    var bounds = RectD.BoundingBox(quad);
                    var sample = SampleImage(page, pageObject, bounds);
                    var contentClass = sample is null ? ImageContentClass.Unknown : ImageContentClassifier.Classify(sample);
                    var region = PdfImageRegion.FromQuad(pageIndex, quad, contentClass);
                    var clip = IntersectClips(inheritedClip, ReadClipBounds(pageObject, parent));
                    regions.Add(clip is null ? region : region with { Clip = clip });
                    break;
                }

            case PdfiumConstants.PageObjPath:
                {
                    if (!budget.Exceeded && ReadChromaticFill(pageObject, parent, inheritedClip, pageIndex, pageArea) is { } fill && budget.TryAdd(fill))
                    {
                        regions.Add(fill);
                    }

                    break;
                }

            case PdfiumConstants.PageObjForm when depth < MaxFormDepth:
                {
                    var formToPage = GetObjectMatrix(pageObject) * parent;
                    var formClip = IntersectClips(inheritedClip, ReadClipBounds(pageObject, parent));
                    var count = PdfiumNative.FPDFFormObj_CountObjects(pageObject);
                    for (var i = 0; i < count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        VisitImages(page, PdfiumNative.FPDFFormObj_GetObject(pageObject, (uint)i), formToPage, formClip, depth + 1, pageIndex, pageArea, regions, budget, ct);
                    }

                    break;
                }
        }
    }

    private ImageFrameBuffer? SampleImage(nint page, nint imageObject, RectD pageBounds)
    {
        uint width, height;
        nint bitmap = 0;
        if (PdfiumNative.FPDFImageObj_GetImagePixelSize(imageObject, &width, &height) != 0 && width > 0 && height > 0
            && (long)width * height <= MaxDecodePixels)
        {
            bitmap = PdfiumNative.FPDFImageObj_GetBitmap(imageObject);
        }

        if (bitmap == 0 && pageBounds.Width * pageBounds.Height <= MaxDecodePixels)
        {
            // Undecodable as a plain bitmap (or huge): a matrix-sized rendering (about one pixel per point) still classifies.
            bitmap = PdfiumNative.FPDFImageObj_GetRenderedBitmap(Handle, page, imageObject);
        }

        if (bitmap == 0)
        {
            return null;
        }

        try
        {
            return SampleBitmap(bitmap, ImageSampleMaxSide);
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(bitmap);
        }
    }
}
