using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <summary>An image object of a page as PDFium sees it, in depth-first content order (images in form XObjects included).</summary>
/// <param name="Ordinal">The zero-based position among the page's image objects.</param>
/// <param name="Object">The <c>FPDF_PAGEOBJECT</c> (valid while the page stays loaded).</param>
/// <param name="ImageToPage">The image-space (unit square) to page-space matrix, enclosing forms included.</param>
/// <param name="PixelWidth">The image width in samples.</param>
/// <param name="PixelHeight">The image height in samples.</param>
/// <param name="Mcid">The marked-content id of the image or of its nearest enclosing form object, or <see langword="null"/>.</param>
/// <param name="Filter">The first filter of the image stream, or <see langword="null"/>.</param>
internal readonly record struct NativeImageObject(int Ordinal, nint Object, Matrix2D ImageToPage, int PixelWidth, int PixelHeight, int? Mcid, string? Filter);

internal sealed unsafe partial class NativeDocument
{
    /// <summary>Lists the image objects of a page in depth-first content order (the order the managed placement walk uses).</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The image objects.</returns>
    public IReadOnlyList<NativeImageObject> ReadImageObjects(int index)
    {
        var page = GetPage(index);
        var images = new List<NativeImageObject>();
        var count = PdfiumNative.FPDFPage_CountObjects(page);
        for (var i = 0; i < count; i++)
        {
            CollectImages(PdfiumNative.FPDFPage_GetObject(page, i), Matrix2D.Identity, null, 0, images);
        }

        return images;
    }

    /// <summary>Returns the image object at an ordinal of <see cref="ReadImageObjects"/>.</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="ordinal">The ordinal.</param>
    /// <returns>The image object.</returns>
    /// <exception cref="ArgumentOutOfRangeException">The page has no image at that position.</exception>
    public NativeImageObject GetImageObject(int pageIndex, int ordinal)
    {
        var images = ReadImageObjects(pageIndex);
        return ordinal >= 0 && ordinal < images.Count
            ? images[ordinal]
            : throw new ArgumentOutOfRangeException(nameof(ordinal), ordinal, $"Page {pageIndex + 1} has no image object {ordinal} (it has {images.Count}).");
    }

    /// <summary>Decodes an image object's samples (without its masks) to straight-alpha BGRA.</summary>
    /// <param name="image">The image object.</param>
    /// <returns>The pixels.</returns>
    /// <exception cref="InvalidDataException">The image cannot be decoded.</exception>
    public static ImageFrameBuffer DecodeImageObject(nint image)
    {
        uint width, height;
        if (PdfiumNative.FPDFImageObj_GetImagePixelSize(image, &width, &height) != 0 && (long)width * height > MaxDecodePixels)
        {
            throw new InvalidDataException($"The image is too large to edit ({width} x {height} samples).");
        }

        var bitmap = PdfiumNative.FPDFImageObj_GetBitmap(image);
        if (bitmap == 0)
        {
            throw new InvalidDataException("PDFium could not decode the image.");
        }

        try
        {
            var w = PdfiumNative.FPDFBitmap_GetWidth(bitmap);
            var h = PdfiumNative.FPDFBitmap_GetHeight(bitmap);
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
            if (w <= 0 || h <= 0 || source is null || bytesPerPixel == 0)
            {
                throw new InvalidDataException("The image has an unsupported pixel format.");
            }

            var result = ImageFrameBuffer.Create(w, h, PixelFormatKind.Bgra8Straight);
            for (var y = 0; y < h; y++)
            {
                var row = result.GetRow(y);
                var s = source + ((long)y * stride);
                for (var x = 0; x < w; x++)
                {
                    var p = s + (x * bytesPerPixel);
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

            return result;
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(bitmap);
        }
    }

    private static void CollectImages(nint pageObject, Matrix2D parent, int? inheritedMcid, int depth, List<NativeImageObject> images)
    {
        if (pageObject == 0)
        {
            return;
        }

        var mcid = PdfiumNative.FPDFPageObj_GetMarkedContentID(pageObject);
        int? own = mcid >= 0 ? mcid : inheritedMcid;
        switch (PdfiumNative.FPDFPageObj_GetType(pageObject))
        {
            case PdfiumConstants.PageObjImage:
                {
                    uint width, height;
                    if (PdfiumNative.FPDFImageObj_GetImagePixelSize(pageObject, &width, &height) == 0)
                    {
                        width = height = 0;
                    }

                    images.Add(new NativeImageObject(
                        images.Count,
                        pageObject,
                        GetObjectMatrix(pageObject) * parent,
                        (int)Math.Min(width, int.MaxValue),
                        (int)Math.Min(height, int.MaxValue),
                        own,
                        ReadFirstFilter(pageObject)));
                    break;
                }

            case PdfiumConstants.PageObjForm when depth < MaxFormDepth:
                {
                    var matrix = GetObjectMatrix(pageObject) * parent;
                    var children = PdfiumNative.FPDFFormObj_CountObjects(pageObject);
                    for (var i = 0; i < children; i++)
                    {
                        CollectImages(PdfiumNative.FPDFFormObj_GetObject(pageObject, (uint)i), matrix, own, depth + 1, images);
                    }

                    break;
                }
        }
    }

    private static string? ReadFirstFilter(nint image)
    {
        if (PdfiumNative.FPDFImageObj_GetImageFilterCount(image) <= 0)
        {
            return null;
        }

        var name = NativeText.ReadUtf8((buffer, length) => PdfiumNative.FPDFImageObj_GetImageFilter(image, 0, buffer, length));
        return name.Length == 0 ? null : name;
    }
}
