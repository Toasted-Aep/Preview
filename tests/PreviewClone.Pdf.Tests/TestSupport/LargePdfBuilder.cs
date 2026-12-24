using System.Globalization;
using System.IO.Compression;
using System.Text;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>
/// Generates a long, realistic PDF by hand (deterministic, no PDFium involved) for lazy-open and streaming-search tests and
/// for the open-time benchmark: a balanced page tree whose intermediate nodes carry an inherited <c>/MediaBox</c> and
/// <c>/Rotate</c>, Flate-compressed text content on every page (about 40 lines of Helvetica), landscape pages, crop boxes,
/// <c>/Rotate</c> on page dictionaries, roman then decimal <c>/PageLabels</c>, link annotations and a few markup annotations.
/// </summary>
/// <remarks>
/// Page <c>i</c> (zero-based) contains the word <c>quantum</c> exactly <see cref="QuantumCount"/>(i) times and the
/// marker <c>page-marker-{i}</c> once. Rules: every 7th page is landscape (792×612), every 11th page has <c>/Rotate 90</c>
/// on the page, every 13th page has a crop box inset by 36 points, every 10th page has a link annotation to the next page,
/// pages with <c>i % 100 == 5</c> carry a highlight annotation, pages in the 6th group of 50 (300–349) inherit
/// <c>/Rotate 180</c> and an A4 media box from their parent node. The first 10 pages are labelled i…x, then 1, 2, ….
/// </remarks>
internal static class LargePdfBuilder
{
    private const int GroupSize = 50;
    private const int LinesPerPage = 40;

    private static readonly string[] s_words =
    [
        "lorem", "ipsum", "dolor", "sit", "amet", "consectetur", "adipiscing", "elit", "sed", "do", "eiusmod", "tempor",
        "incididunt", "ut", "labore", "et", "dolore", "magna", "aliqua", "enim", "ad", "minim", "veniam", "quis", "nostrud",
        "exercitation", "ullamco", "laboris", "nisi", "aliquip", "ex", "ea", "commodo", "consequat",
    ];

    /// <summary>Returns how many times page <paramref name="pageIndex"/> contains the word <c>quantum</c> (0–3).</summary>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <returns>The count.</returns>
    public static int QuantumCount(int pageIndex) => pageIndex % 9 == 0 ? 3 : pageIndex % 4 == 1 ? 1 : pageIndex % 17 == 2 ? 2 : 0;

    /// <summary>Returns whether page <paramref name="pageIndex"/> carries a highlight annotation.</summary>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <returns>Whether it does.</returns>
    public static bool HasHighlight(int pageIndex) => pageIndex % 100 == 5;

    /// <summary>Returns the expected page geometry (media box size, crop inset, quarter turns) of a page.</summary>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <returns>Width, height, whether a 36 pt crop inset applies, and the rotation in degrees.</returns>
    public static (double Width, double Height, bool Cropped, int Rotation) ExpectedGeometry(int pageIndex)
    {
        var inheritedGroup = pageIndex / GroupSize == 6;
        var (w, h) = inheritedGroup ? (595.0, 842.0) : pageIndex % 7 == 3 ? (792.0, 612.0) : (612.0, 792.0);
        var rotation = pageIndex % 11 == 4 ? 90 : inheritedGroup ? 180 : 0;
        return (w, h, pageIndex % 13 == 6, rotation);
    }

    /// <summary>Returns the expected label of a page.</summary>
    /// <param name="pageIndex">The zero-based page index.</param>
    /// <returns>The label.</returns>
    public static string ExpectedLabel(int pageIndex)
        => pageIndex < 10 ? ToRoman(pageIndex + 1) : (pageIndex - 9).ToString(CultureInfo.InvariantCulture);

    /// <summary>Builds the PDF.</summary>
    /// <param name="pageCount">The number of pages (≥ 1).</param>
    /// <returns>The file bytes.</returns>
    public static byte[] Build(int pageCount)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageCount, 1);
        var objects = new List<byte[]?>();
        int Reserve()
        {
            objects.Add(null);
            return objects.Count;
        }

        void Set(int id, string body) => objects[id - 1] = Encoding.Latin1.GetBytes(body);

        var catalog = Reserve();
        var root = Reserve();
        var font = Reserve();
        Set(font, "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var serif = Reserve();
        Set(serif, "<< /Type /Font /Subtype /Type1 /BaseFont /Times-Roman /Encoding /WinAnsiEncoding >>");
        var groupCount = (pageCount + GroupSize - 1) / GroupSize;
        var groups = new int[groupCount];
        for (var g = 0; g < groupCount; g++)
        {
            groups[g] = Reserve();
        }

        var pageIds = new int[pageCount];
        for (var i = 0; i < pageCount; i++)
        {
            pageIds[i] = Reserve();
        }

        for (var i = 0; i < pageCount; i++)
        {
            var content = Reserve();
            var compressed = Deflate(Encoding.Latin1.GetBytes(PageContent(i)));
            var header = Encoding.Latin1.GetBytes($"<< /Length {compressed.Length} /Filter /FlateDecode >>\nstream\n");
            objects[content - 1] = [.. header, .. compressed, .. "\nendstream"u8];

            var annots = new List<int>();
            if (i % 10 == 0 && i + 1 < pageCount)
            {
                var link = Reserve();
                Set(link, $"<< /Type /Annot /Subtype /Link /Rect [72 40 200 60] /Border [0 0 0] /Dest [{pageIds[i + 1]} 0 R /XYZ 0 792 0] >>");
                annots.Add(link);
            }

            if (HasHighlight(i))
            {
                var highlight = Reserve();
                Set(highlight, "<< /Type /Annot /Subtype /Highlight /Rect [70 700 300 720] /QuadPoints [70 720 300 720 70 700 300 700] "
                    + $"/C [1 0.85 0] /CA 1 /T (Fixture) /Contents (Generated highlight {i}) /NM (fixture-highlight-{i}) /F 4 >>");
                annots.Add(highlight);
            }

            var (w, h, cropped, _) = ExpectedGeometry(i);
            var page = new StringBuilder($"<< /Type /Page /Parent {groups[i / GroupSize]} 0 R /Contents {content} 0 R");
            if (i / GroupSize != 6)
            {
                page.Append(CultureInfo.InvariantCulture, $" /MediaBox [0 0 {w} {h}]");
            }

            if (cropped)
            {
                page.Append(CultureInfo.InvariantCulture, $" /CropBox [36 36 {w - 36} {h - 36}]");
            }

            if (i % 11 == 4)
            {
                page.Append(" /Rotate 90");
            }

            if (annots.Count > 0)
            {
                page.Append(" /Annots [").Append(string.Join(' ', annots.Select(a => $"{a} 0 R"))).Append(']');
            }

            page.Append(" >>");
            Set(pageIds[i], page.ToString());
        }

        for (var g = 0; g < groupCount; g++)
        {
            var first = g * GroupSize;
            var count = Math.Min(GroupSize, pageCount - first);
            var kids = string.Join(' ', Enumerable.Range(first, count).Select(i => $"{pageIds[i]} 0 R"));
            var inherited = g == 6 ? " /MediaBox [0 0 595 842] /Rotate 180" : string.Empty;
            Set(groups[g], $"<< /Type /Pages /Parent {root} 0 R /Kids [{kids}] /Count {count}{inherited} >>");
        }

        Set(root, $"<< /Type /Pages /Kids [{string.Join(' ', groups.Select(g => $"{g} 0 R"))}] /Count {pageCount} /MediaBox [0 0 612 792] "
            + $"/Resources << /Font << /F1 {font} 0 R /F2 {serif} 0 R >> >> >>");
        var labels = pageCount > 10 ? "/PageLabels << /Nums [0 << /S /r >> 10 << /S /D >>] >>" : "/PageLabels << /Nums [0 << /S /r >>] >>";
        Set(catalog, $"<< /Type /Catalog /Pages {root} 0 R {labels} >>");
        return Write(objects, catalog);
    }

    /// <summary>
    /// The content of one page, shaped like typeset output (kerned <c>TJ</c> arrays, font switches, a ruled table and a
    /// clipped graphic) so that content parsing costs about as much as in real long documents.
    /// </summary>
    private static string PageContent(int pageIndex)
    {
        var builder = new StringBuilder(24 * 1024);
        var random = new Random(pageIndex * 7919 + 17);

        // A ruled table in the lower part of the page: filled header cells, grid lines, colour and width changes.
        builder.Append("q 0.5 w 0.2 0.2 0.2 RG\n");
        for (var row = 0; row < 8; row++)
        {
            for (var col = 0; col < 6; col++)
            {
                var x = 72 + (col * 78);
                var y = 60 + (row * 14);
                builder.Append(CultureInfo.InvariantCulture, $"{0.85 + (row % 2 * 0.1):F2} g {x} {y} 78 14 re B\n");
            }
        }

        for (var i = 0; i < 24; i++)
        {
            builder.Append(CultureInfo.InvariantCulture, $"{72 + (i * 19.5):F1} 52 m {72 + (i * 19.5):F1} 58 l S\n");
        }

        builder.Append("Q\nq 120 180 m 220 230 l 320 180 l h W n 0.3 0.5 0.8 rg 1 0 0 1 120 180 cm 0 0 200 50 re f Q\n");

        builder.Append("BT /F1 10 Tf 12 TL 72 740 Td\n");
        var quantum = QuantumCount(pageIndex);
        for (var line = 0; line < LinesPerPage; line++)
        {
            var words = new List<string>(12);
            if (line == 0)
            {
                words.Add($"page-marker-{pageIndex}");
            }

            while (words.Count < 11)
            {
                words.Add(s_words[random.Next(s_words.Length)]);
            }

            // Spread the quantum occurrences over lines 3, 17 and 31.
            if (quantum > 0 && line is 3 or 17 or 31)
            {
                words[5] = "quantum";
                quantum--;
            }

            if (line % 10 == 9)
            {
                builder.Append(line % 20 == 9 ? "/F2 10 Tf\n" : "/F1 10 Tf\n");
            }

            // Kerned TJ array: inter-word gaps of a quarter em; long filler words are split into kerned fragments.
            builder.Append('[');
            for (var w = 0; w < words.Count; w++)
            {
                var word = words[w];
                if (w > 0)
                {
                    builder.Append(" -250 ");
                }

                if (word.Length > 6 && word != "quantum" && !word.StartsWith("page-marker", StringComparison.Ordinal))
                {
                    var cut = word.Length / 2;
                    builder.Append('(').Append(word[..cut]).Append(")12(").Append(word[cut..]).Append(')');
                }
                else
                {
                    builder.Append('(').Append(word).Append(')');
                }
            }

            builder.Append("] TJ T*\n");
        }

        return builder.Append("ET\n").ToString();
    }

    private static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var zlib = new ZLibStream(output, CompressionLevel.Fastest, leaveOpen: true))
        {
            zlib.Write(data);
        }

        return output.ToArray();
    }

    private static byte[] Write(List<byte[]?> objects, int root)
    {
        using var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new long[objects.Count];
        for (var i = 0; i < objects.Count; i++)
        {
            offsets[i] = output.Position;
            Write($"{i + 1} 0 obj\n");
            output.Write(objects[i] ?? throw new InvalidOperationException($"Object {i + 1} was reserved but never set."));
            Write("\nendobj\n");
        }

        var xref = output.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Write($"{offset:D10} 00000 n \n");
        }

        Write($"trailer\n<< /Size {objects.Count + 1} /Root {root} 0 R >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private static string ToRoman(int value)
    {
        string[] romans = ["", "i", "ii", "iii", "iv", "v", "vi", "vii", "viii", "ix", "x"];
        return romans[value];
    }
}
