using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>What a look at a file found out before PDFium gets it.</summary>
/// <param name="CanReadForm">Whether PDFium can read the interactive form; it is left alone otherwise.</param>
/// <param name="Refusal">Why the file must not be opened at all, or <see langword="null"/>.</param>
internal readonly record struct HostileFindings(bool CanReadForm, string? Refusal)
{
    /// <summary>Nothing was found, or the file could not be looked at.</summary>
    public static readonly HostileFindings None = new(true, null);
}

/// <summary>
/// Finds structures of a file that would keep PDFium busy without end, before PDFium sees them. A PDFium call cannot be
/// interrupted and all PDFs share its thread, so such a file must not get there. What this does not know is left to the
/// watchdog (<see cref="PdfiumHost"/>).
/// </summary>
internal static class HostileContent
{
    /// <summary>
    /// The most steps PDFium may take through the tree of form fields. It follows every path to a field and not every field
    /// once: 40 levels whose nodes share their children have 2^40 paths. The largest real forms have some ten thousand fields.
    /// </summary>
    public const int MaxFormSteps = 100_000;

    /// <summary>
    /// The most ranges a code table of a font may name. PDFium compares every character of the text with every range; real
    /// tables have about ten.
    /// </summary>
    public const int MaxCodeRanges = 2_000;

    /// <summary>
    /// The bytes PDFium may look through for the ends of streams that have none (about 100 MB/s): it starts at every such
    /// stream again and reads up to the end of the file.
    /// </summary>
    public const long MaxStreamSearch = 500_000_000;

    /// <summary>The depth to which PDFium follows the tree of form fields.</summary>
    private const int MaxFormDepth = 32;

    /// <summary>How much of a code table is looked at.</summary>
    private const int MaxTableBytes = 4_000_000;

    /// <summary>The most fonts whose code tables are looked at.</summary>
    private const int MaxFonts = 5_000;

    /// <summary>Returns whether PDFium can rebuild the object table of a damaged file in a reasonable time.</summary>
    /// <param name="data">The file.</param>
    /// <returns><see langword="false"/> when the file must not be opened.</returns>
    public static bool CanRebuild(ReadOnlySpan<byte> data)
    {
        // A cut-off file has one stream without an end.
        var last = data.LastIndexOf("endstream"u8);
        var rest = last < 0 ? data : data[(last + "endstream".Length)..];
        long searched = 0;
        for (var next = rest.IndexOf("stream"u8); next >= 0; next = rest.IndexOf("stream"u8))
        {
            rest = rest[(next + "stream".Length)..];
            searched += rest.Length;
            if (searched > MaxStreamSearch + (4L * data.Length))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Returns whether the code tables of the fonts of some pages have a sensible size.</summary>
    /// <param name="reader">The file.</param>
    /// <param name="pages">The pages.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="false"/> when the file must not be opened.</returns>
    public static bool CanReadFonts(PdfFileReader reader, IReadOnlyList<PdfDictionary> pages, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(pages);
        var seen = new HashSet<int>();
        var tables = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        foreach (var page in pages)
        {
            ct.ThrowIfCancellationRequested();
            if (reader.ResolveDictionary(reader.GetInherited(page, "Resources")) is not { } resources
                || reader.ResolveDictionary(resources["Font"]) is not { } fonts
                || !tables.Add(fonts))
            {
                continue;
            }

            foreach (var (_, value) in fonts.Entries)
            {
                if (value is PdfReference reference && (!seen.Add(reference.Number) || seen.Count > MaxFonts))
                {
                    continue;
                }

                if (reader.ResolveDictionary(value) is { } font && font.GetName("Subtype") == "Type0"
                    && reader.Resolve(font["Encoding"]) is PdfStream table
                    && PdfFilters.DecodeStart(table, reader.Resolve, MaxTableBytes) is { } text && CountCodeRanges(text) > MaxCodeRanges)
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>Counts the ranges between <c>begincodespacerange</c> and <c>endcodespacerange</c>.</summary>
    private static int CountCodeRanges(ReadOnlySpan<byte> table)
    {
        var count = 0;
        for (var start = table.IndexOf("begincodespacerange"u8); start >= 0; start = table.IndexOf("begincodespacerange"u8))
        {
            table = table[(start + "begincodespacerange".Length)..];
            var end = table.IndexOf("endcodespacerange"u8);
            var section = end < 0 ? table : table[..end];
            count += section.Count((byte)'<') / 2;
            table = table[section.Length..];
        }

        return count;
    }

    /// <summary>Returns whether PDFium can read the interactive form of a file in a reasonable time.</summary>
    /// <param name="reader">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="false"/> when the form has to be left alone.</returns>
    public static bool CanReadForm(PdfFileReader reader, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.GetCatalog() is not { } catalog
            || reader.ResolveDictionary(catalog["AcroForm"]) is not { } form
            || reader.Resolve(form["Fields"]) is not PdfArray fields)
        {
            return true;
        }

        // The same walk as CPDF_InteractiveForm::LoadField, with a limit.
        var pending = new Stack<(PdfObject? Field, int Level)>();
        var steps = 0;
        if (!Push(fields, 0))
        {
            return false;
        }

        while (pending.TryPop(out var next))
        {
            if ((++steps & 1023) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            if (next.Level < MaxFormDepth
                && reader.ResolveDictionary(next.Field) is { } field
                && reader.Resolve(field["Kids"]) is PdfArray { Count: > 0 } kids
                && reader.ResolveDictionary(kids[0]) is { } first
                && (first.ContainsKey("T") || first.ContainsKey("Kids"))
                && !Push(kids, next.Level + 1))
            {
                return false;
            }
        }

        return true;

        bool Push(PdfArray children, int level)
        {
            if (steps + pending.Count + (long)children.Count > MaxFormSteps)
            {
                return false;
            }

            foreach (var child in children.Items)
            {
                pending.Push((child, level));
            }

            return true;
        }
    }
}
