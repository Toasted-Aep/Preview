using System.Text;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <summary>The outcome of <see cref="NativeDocument.EmbedInvisibleText"/>.</summary>
/// <param name="WordsAdded">Words written as invisible text.</param>
/// <param name="WordsSkippedNative">Words skipped because the page already has text there.</param>
/// <param name="Unencodable">
/// Words the standard Helvetica font (WinAnsi) cannot encode; not written here, the save path adds them through
/// <see cref="InvisibleTextPatch"/>.
/// </param>
internal sealed record InvisibleTextReport(int WordsAdded, int WordsSkippedNative, IReadOnlyList<InvisibleWord> Unencodable);

internal sealed unsafe partial class NativeDocument
{
    private static readonly Encoding StrictWinAnsi = CreateStrictWinAnsi();

    /// <summary>
    /// Embeds OCR text layers as invisible text (M3-DESIGN §3, Export › "Embed recognised text"): one text object per word in
    /// the standard Helvetica font, text render mode 3 (neither filled nor stroked), with a matrix that maps the word's advance
    /// onto its quad (rotation included) so text extraction, search and selection find it where the word is drawn. The objects
    /// are appended, so PDFium writes them into a new content stream and the page's existing streams stay byte for byte.
    /// Words over existing text are skipped (native text always wins); words WinAnsi cannot encode are returned in
    /// <see cref="InvisibleTextReport.Unencodable"/> for <see cref="InvisibleTextPatch"/>.
    /// </summary>
    /// <param name="layers">Text layers in PDF page points (other spaces are ignored).</param>
    /// <returns>What was written.</returns>
    public InvisibleTextReport EmbedInvisibleText(IReadOnlyList<TextLayer> layers)
    {
        ArgumentNullException.ThrowIfNull(layers);
        EnsureAlive();
        var added = 0;
        var native = 0;
        var unencodable = new List<InvisibleWord>();
        nint font;
        fixed (byte* name = "Helvetica\0"u8)
        {
            font = PdfiumNative.FPDFText_LoadStandardFont(Handle, name);
        }

        if (font == 0)
        {
            throw new InvalidOperationException("PDFium could not load the standard Helvetica font.");
        }

        try
        {
            foreach (var layer in layers.Where(l => l is { Space: CoordinateSpaceKind.PdfPagePoints, IsEmpty: false }).GroupBy(l => l.PageIndex))
            {
                if (layer.Key < 0 || layer.Key >= PageCount)
                {
                    continue;
                }

                using var pin = PinPage(layer.Key);
                var textPage = GetTextPage(layer.Key);
                var pageAdded = 0;
                foreach (var word in layer.SelectMany(l => l.Lines).SelectMany(l => l.Words))
                {
                    var text = word.Text.Trim();
                    if (text.Length == 0 || !word.Quad.IsFinite || word.Quad.Width < 1e-3 || word.Quad.Height < 1e-3)
                    {
                        continue;
                    }

                    if (HasNativeTextAt(textPage, word.Quad))
                    {
                        native++;
                        continue;
                    }

                    if (!CanEncodeWinAnsi(text))
                    {
                        unencodable.Add(new InvisibleWord(layer.Key, text, word.Quad));
                        continue;
                    }

                    AddInvisibleWord(pin.Page, font, text, word.Quad);
                    pageAdded++;
                }

                if (pageAdded > 0 && PdfiumNative.FPDFPage_GenerateContent(pin.Page) == 0)
                {
                    throw new InvalidOperationException($"PDFium could not write the recognised text of page {layer.Key + 1}.");
                }

                added += pageAdded;
            }
        }
        finally
        {
            PdfiumNative.FPDFFont_Close(font);
            InvalidatePages();
        }

        return new InvisibleTextReport(added, native, unencodable);
    }

    /// <summary>Returns the matrix that maps a unit-size text run of <paramref name="advance"/> em onto a word quad.</summary>
    /// <param name="quad">The word quad (PDF page points; TopLeft starts the top edge in reading order).</param>
    /// <param name="advance">The text's advance width at font size 1.</param>
    /// <returns>The text matrix: x along the baseline scaled to the quad width, y the quad height (one em), baseline above the bottom edge by the descent.</returns>
    internal static Matrix2D InvisibleWordMatrix(QuadD quad, double advance)
    {
        var bottom = quad.BottomRight - quad.BottomLeft;
        var width = Math.Sqrt((bottom.X * bottom.X) + (bottom.Y * bottom.Y));
        var ux = bottom.X / width;
        var uy = bottom.Y / width;

        // The up direction is the bottom edge turned counter-clockwise, oriented towards the top edge.
        var (nx, ny) = (-uy, ux);
        var toTop = quad.TopLeft - quad.BottomLeft;
        if ((toTop.X * nx) + (toTop.Y * ny) < 0)
        {
            (nx, ny) = (uy, -ux);
        }

        var height = Math.Abs((toTop.X * nx) + (toTop.Y * ny));
        var scale = width / Math.Max(advance, 1e-6);
        const double descent = 0.21;
        return new Matrix2D(ux * scale, uy * scale, nx * height, ny * height, quad.BottomLeft.X + (nx * height * descent), quad.BottomLeft.Y + (ny * height * descent));
    }

    private static bool CanEncodeWinAnsi(string text)
    {
        try
        {
            StrictWinAnsi.GetByteCount(text);
            return true;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    private static Encoding CreateStrictWinAnsi()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1252, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static bool HasNativeTextAt(nint textPage, QuadD quad)
    {
        if (textPage == 0)
        {
            return false;
        }

        var center = quad.Center;
        var tolerance = Math.Max(0.5, Math.Min(quad.Width, quad.Height) * 0.25);
        return PdfiumNative.FPDFText_GetCharIndexAtPos(textPage, center.X, center.Y, tolerance, tolerance) >= 0;
    }

    private void AddInvisibleWord(nint page, nint font, string text, QuadD quad)
    {
        var obj = PdfiumNative.FPDFPageObj_CreateTextObj(Handle, font, 1f);
        if (obj == 0)
        {
            throw new InvalidOperationException("PDFium could not create a text object.");
        }

        var inserted = false;
        try
        {
            fixed (char* chars = text)
            {
                if (PdfiumNative.FPDFText_SetText(obj, chars) == 0)
                {
                    throw new InvalidOperationException("PDFium could not set the recognised text.");
                }
            }

            PdfiumNative.FPDFTextObj_SetTextRenderMode(obj, PdfiumConstants.TextRenderModeInvisible);
            var advance = text.Sum(AppearanceStreams.HelveticaWidth) / 1000.0;
            var m = InvisibleWordMatrix(quad, advance);
            PdfiumNative.FPDFPageObj_Transform(obj, m.M11, m.M12, m.M21, m.M22, m.OffsetX, m.OffsetY);
            if (PdfiumNative.FPDFPage_InsertObject(page, obj) == 0)
            {
                throw new InvalidOperationException("PDFium could not add the recognised text to the page.");
            }

            inserted = true;
        }
        finally
        {
            if (!inserted)
            {
                PdfiumNative.FPDFPageObj_Destroy(obj);
            }
        }
    }
}
