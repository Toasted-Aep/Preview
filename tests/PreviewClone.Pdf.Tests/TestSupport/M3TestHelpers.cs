using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>Rendering, pixel counting and save/reopen helpers of the Milestone 3 tests.</summary>
internal static class M3TestHelpers
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>Renders a page at one pixel per point (annotations and form widgets included by default).</summary>
    public static Task<ImageFrameBuffer> RenderAsync(PdfiumDocumentHandle handle, int page = 0, PdfRenderFlags flags = PdfRenderRequest.DefaultDisplayFlags)
        => handle.RenderAsync(new PdfRenderRequest(page, 1.0, null, flags, PdfRenderPurpose.Display), Ct);

    /// <summary>Counts the pixels inside a PDF-space rectangle (y up) that satisfy a BGRA predicate.</summary>
    public static int Count(ImageFrameBuffer image, double left, double bottom, double right, double top, Func<byte, byte, byte, bool> bgr, double pageHeight = 792)
    {
        var count = 0;
        for (var y = Math.Max(0, (int)Math.Ceiling(pageHeight - top)); y < Math.Min(image.Height, (int)Math.Floor(pageHeight - bottom)); y++)
        {
            for (var x = Math.Max(0, (int)Math.Ceiling(left)); x < Math.Min(image.Width, (int)Math.Floor(right)); x++)
            {
                var p = image.GetPixel(x, y);
                if (bgr(p[0], p[1], p[2]))
                {
                    count++;
                }
            }
        }

        return count;
    }

    /// <summary>Returns the BGR of the pixel at a PDF-space point.</summary>
    public static (byte B, byte G, byte R) PixelAt(ImageFrameBuffer image, double x, double y, double pageHeight = 792)
    {
        var p = image.GetPixel((int)x, (int)(pageHeight - y));
        return (p[0], p[1], p[2]);
    }

    /// <summary>A predicate for "ink": clearly darker than the white paper.</summary>
    public static bool Dark(byte b, byte g, byte r) => b < 160 && g < 160 && r < 160;

    /// <summary>Saves the document, reopens the file and returns the new handle and the written bytes.</summary>
    public static async Task<(PdfiumDocumentHandle Handle, byte[] Bytes)> SaveAndReopenAsync(PdfFixture fixture, PdfiumDocumentHandle handle, PdfSaveOptions? options = null)
    {
        var path = fixture.NewPath("saved.pdf");
        await fixture.Editor.SaveAsync(handle, path, options ?? PdfSaveOptions.Default, Ct);
        var reopened = await fixture.OpenAsync(path);
        return (fixture.Handle(reopened), await File.ReadAllBytesAsync(path, Ct));
    }
}
