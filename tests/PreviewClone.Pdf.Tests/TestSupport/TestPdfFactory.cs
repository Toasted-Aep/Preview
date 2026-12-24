using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>A text run drawn with the standard Helvetica font (baseline origin in PDF user space).</summary>
public sealed record TestTextRun(string Text, double X, double Y, float FontSize = 24);

/// <summary>A generated page: size in points, text runs, optional full-page image and /Rotate quarter turns.</summary>
public sealed record TestPage(double Width, double Height, IReadOnlyList<TestTextRun>? Text = null, bool Image = false, int QuarterTurns = 0);

/// <summary>Builds fixture PDFs through PDFium itself (on the worker thread): pages of any size, text objects, images.</summary>
internal static unsafe class TestPdfFactory
{
    /// <summary>Three pages of different sizes and orientations with searchable text.</summary>
    public static TestPage[] StandardPages =>
    [
        new(612, 792, [new("Hello World from PDFium", 72, 700)]),
        new(595, 842, [new("The quick brown fox jumps over the lazy dog", 72, 700, 18)]),
        new(792, 612, [new("hello again", 72, 500)]),
    ];

    public static Task<byte[]> CreateAsync(PdfiumWorker worker, params TestPage[] pages)
        => worker.InvokeAsync(() => Build(pages));

    private static byte[] Build(TestPage[] pages)
    {
        var document = NativeDocument.CreateNew();
        try
        {
            for (var i = 0; i < pages.Length; i++)
            {
                var spec = pages[i];
                if (spec.Image)
                {
                    document.AppendImagePage(CreateGradient(64, 48), new SizeD(spec.Width, spec.Height));
                    continue;
                }

                var page = PdfiumNative.FPDFPage_New(document.Handle, i, spec.Width, spec.Height);
                Assert.NotEqual(0, page);
                try
                {
                    foreach (var run in spec.Text ?? [])
                    {
                        AddText(document.Handle, page, run);
                    }

                    if (spec.QuarterTurns != 0)
                    {
                        PdfiumNative.FPDFPage_SetRotation(page, ((spec.QuarterTurns % 4) + 4) % 4);
                    }

                    Assert.NotEqual(0, PdfiumNative.FPDFPage_GenerateContent(page));
                }
                finally
                {
                    PdfiumNative.FPDF_ClosePage(page);
                }
            }

            return document.SaveToArray();
        }
        finally
        {
            document.ReleaseOnWorker();
        }
    }

    private static void AddText(nint document, nint page, TestTextRun run)
    {
        nint text;
        fixed (byte* font = "Helvetica\0"u8)
        {
            text = PdfiumNative.FPDFPageObj_NewTextObj(document, font, run.FontSize);
        }

        Assert.NotEqual(0, text);
        fixed (char* chars = run.Text)
        {
            Assert.NotEqual(0, PdfiumNative.FPDFText_SetText(text, chars));
        }

        PdfiumNative.FPDFPageObj_SetFillColor(text, 0, 0, 0, 255);
        PdfiumNative.FPDFPageObj_Transform(text, 1, 0, 0, 1, run.X, run.Y);
        Assert.NotEqual(0, PdfiumNative.FPDFPage_InsertObject(page, text));
    }

    private static PdfiumBitmapData CreateGradient(int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[stride * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * stride) + (x * 4);
                pixels[o] = (byte)(x * 255 / width);
                pixels[o + 1] = (byte)(y * 255 / height);
                pixels[o + 2] = 200;
                pixels[o + 3] = 255;
            }
        }

        return new PdfiumBitmapData(width, height, PdfiumConstants.BitmapBgrx, stride, pixels);
    }
}
