using System.Globalization;
using System.IO.Compression;
using System.Text;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>A recognised word waiting to be written as invisible text.</summary>
/// <param name="PageIndex">The zero-based page index.</param>
/// <param name="Text">The word (trimmed).</param>
/// <param name="Quad">The word quad in PDF page points.</param>
internal readonly record struct InvisibleWord(int PageIndex, string Text, QuadD Quad);

/// <summary>
/// Writes recognised words that the standard Helvetica font's WinAnsi encoding cannot represent (Turkish ğ/ş/ı, Polish,
/// Czech, Greek, Cyrillic, CJK, …) as invisible text through a managed incremental update (M3-DESIGN §3): per page, one
/// appended content stream in text render mode 3 and simple, non-embedded Helvetica fonts whose <c>/Differences</c> name each
/// code <c>uniXXXX</c> and whose <c>/ToUnicode</c> CMap maps it back, so text extraction, search and selection return the
/// recognised characters. Nothing is painted, so the glyphs' absence from the standard font does not matter.
/// </summary>
/// <remarks>
/// Each font holds up to 254 distinct characters (code 32 is never used, so word spacing cannot apply); a page that needs more
/// gets further fonts. The page's existing content is wrapped in <c>q</c>/<c>Q</c> (two tiny added streams) so the words are
/// placed in default user space whatever the content leaves on the graphics-state stack. New stream data is plain text, so the
/// patch is refused (<see cref="NotSupportedException"/>) for encrypted files whose key is not known.
/// </remarks>
internal static class InvisibleTextPatch
{
    /// <summary>The resource-name prefix of the added fonts.</summary>
    public const string FontPrefix = "PCOcr";

    private static readonly int[] CodePool = [.. Enumerable.Range(1, 255).Where(c => c != ' ')];

    /// <summary>Records the content streams, fonts and page edits that add <paramref name="words"/> as invisible text.</summary>
    /// <param name="update">The incremental update of the saved file.</param>
    /// <param name="words">The words (pages that do not exist and empty words are ignored).</param>
    /// <returns>The number of words written.</returns>
    /// <exception cref="NotSupportedException">The file is encrypted and its key is not known.</exception>
    public static int Apply(PdfIncrementalUpdate update, IReadOnlyList<InvisibleWord> words)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(words);
        if (words.Count == 0)
        {
            return 0;
        }

        update.RequirePlainText();
        var reader = update.Reader;
        var pages = PdfFileStructure.GetPageRefs(reader);
        var written = 0;
        foreach (var group in words.GroupBy(w => w.PageIndex))
        {
            if (group.Key < 0 || group.Key >= pages.Count)
            {
                continue;
            }

            var (pageNumber, page) = pages[group.Key];
            var resources = Copy(reader.ResolveDictionary(reader.GetInherited(page, "Resources")));
            var fonts = Copy(reader.ResolveDictionary(resources["Font"]));
            var content = new StringBuilder("Q\nBT\n3 Tr\n");
            var fontCodes = new List<(string Name, Dictionary<int, int> Codes)>();
            string? selected = null;
            var pageWritten = 0;
            foreach (var word in group)
            {
                var runes = word.Text.EnumerateRunes().Select(r => r.Value).ToArray();
                var distinct = runes.Distinct().ToArray();
                if (runes.Length == 0 || distinct.Length > CodePool.Length || !word.Quad.IsFinite)
                {
                    continue;
                }

                (string Name, Dictionary<int, int> Codes)? current = fontCodes.Count > 0 ? fontCodes[^1] : null;
                if (current is not { } font || font.Codes.Count + distinct.Count(r => !font.Codes.ContainsKey(r)) > CodePool.Length)
                {
                    font = (UniqueName(fonts, fontCodes.Select(f => f.Name)), new Dictionary<int, int>());
                    fontCodes.Add(font);
                }

                var hex = new StringBuilder(runes.Length * 2);
                var advance = 0.0;
                foreach (var rune in runes)
                {
                    if (!font.Codes.TryGetValue(rune, out var code))
                    {
                        code = CodePool[font.Codes.Count];
                        font.Codes[rune] = code;
                    }

                    hex.Append(code.ToString("X2", CultureInfo.InvariantCulture));
                    advance += Width(rune);
                }

                if (selected != font.Name)
                {
                    content.Append(CultureInfo.InvariantCulture, $"/{font.Name} 1 Tf\n");
                    selected = font.Name;
                }

                var m = NativeDocument.InvisibleWordMatrix(word.Quad, advance / 1000.0);
                content.Append(CultureInfo.InvariantCulture, $"{AppearanceStreams.Num(m.M11)} {AppearanceStreams.Num(m.M12)} {AppearanceStreams.Num(m.M21)} {AppearanceStreams.Num(m.M22)} {AppearanceStreams.Num(m.OffsetX)} {AppearanceStreams.Num(m.OffsetY)} Tm <{hex}> Tj\n");
                pageWritten++;
            }

            if (pageWritten == 0)
            {
                continue;
            }

            content.Append("ET\n");
            foreach (var (name, codes) in fontCodes)
            {
                fonts[name] = update.Add(CreateFont(update, codes));
            }

            resources["Font"] = fonts;
            page["Resources"] = resources;
            var contents = new PdfArray();
            contents.Items.Add(update.Add(FlateStream(new PdfDictionary(), "q\n")));
            switch (reader.Resolve(page["Contents"]))
            {
                case PdfArray existing:
                    contents.Items.AddRange(existing.Items);
                    break;
                case PdfStream when page["Contents"] is PdfReference single:
                    contents.Items.Add(single);
                    break;
            }

            contents.Items.Add(update.Add(FlateStream(new PdfDictionary(), content.ToString())));
            page["Contents"] = contents;
            update.Replace(pageNumber, page);
            written += pageWritten;
        }

        return written;
    }

    /// <summary>The advance width (1/1000 em) the fonts declare for a character.</summary>
    private static double Width(int rune) => rune <= char.MaxValue ? AppearanceStreams.HelveticaWidth((char)rune) : 1000;

    private static PdfDictionary CreateFont(PdfIncrementalUpdate update, Dictionary<int, int> codes)
    {
        var ordered = codes.OrderBy(c => c.Value).ToArray();
        var last = ordered[^1].Value;
        var differences = new PdfArray();
        var widths = new PdfArray();
        var byCode = ordered.ToDictionary(c => c.Value, c => c.Key);
        var previous = -2;
        for (var code = 1; code <= last; code++)
        {
            if (byCode.TryGetValue(code, out var rune))
            {
                if (code != previous + 1)
                {
                    differences.Items.Add(new PdfNumber(code, true));
                }

                differences.Items.Add(new PdfName(rune <= char.MaxValue
                    ? string.Create(CultureInfo.InvariantCulture, $"uni{rune:X4}")
                    : string.Create(CultureInfo.InvariantCulture, $"u{rune:X}")));
                previous = code;
                widths.Items.Add(new PdfNumber(Math.Round(Width(rune)), true));
            }
            else
            {
                widths.Items.Add(new PdfNumber(0, true));
            }
        }

        return new PdfDictionary
        {
            ["Type"] = new PdfName("Font"),
            ["Subtype"] = new PdfName("Type1"),
            ["BaseFont"] = new PdfName("Helvetica"),
            ["FirstChar"] = new PdfNumber(1, true),
            ["LastChar"] = new PdfNumber(last, true),
            ["Widths"] = widths,
            ["Encoding"] = new PdfDictionary { ["Type"] = new PdfName("Encoding"), ["Differences"] = differences },
            ["ToUnicode"] = update.Add(FlateStream(new PdfDictionary(), ToUnicodeCMap(ordered))),
        };
    }

    /// <summary>Builds a ToUnicode CMap (one-byte codes, UTF-16BE destinations) for the code assignment.</summary>
    private static string ToUnicodeCMap(IReadOnlyList<KeyValuePair<int, int>> ordered)
    {
        var cmap = new StringBuilder(
            "/CIDInit /ProcSet findresource begin\n12 dict begin\nbegincmap\n/CIDSystemInfo << /Registry (Adobe) /Ordering (UCS) /Supplement 0 >> def\n" +
            "/CMapName /Adobe-Identity-UCS def\n/CMapType 2 def\n1 begincodespacerange\n<00> <FF>\nendcodespacerange\n");
        for (var start = 0; start < ordered.Count; start += 100)
        {
            var block = ordered.Skip(start).Take(100).ToArray();
            cmap.Append(CultureInfo.InvariantCulture, $"{block.Length} beginbfchar\n");
            foreach (var (rune, code) in block)
            {
                var utf16 = new Rune(rune).ToString();
                cmap.Append(CultureInfo.InvariantCulture, $"<{code:X2}> <");
                foreach (var unit in utf16)
                {
                    cmap.Append(((int)unit).ToString("X4", CultureInfo.InvariantCulture));
                }

                cmap.Append(">\n");
            }

            cmap.Append("endbfchar\n");
        }

        cmap.Append("endcmap\nCMapName currentdict /CMap defineresource pop\nend\nend\n");
        return cmap.ToString();
    }

    private static string UniqueName(PdfDictionary fonts, IEnumerable<string> taken)
    {
        var used = taken.ToHashSet(StringComparer.Ordinal);
        for (var n = 0; ; n++)
        {
            var name = string.Create(CultureInfo.InvariantCulture, $"{FontPrefix}{n}");
            if (!fonts.ContainsKey(name) && !used.Contains(name))
            {
                return name;
            }
        }
    }

    private static PdfDictionary Copy(PdfDictionary? source)
    {
        var copy = new PdfDictionary();
        if (source is not null)
        {
            foreach (var (key, value) in source.Entries)
            {
                copy[key] = value;
            }
        }

        return copy;
    }

    private static PdfStream FlateStream(PdfDictionary dictionary, string text)
    {
        using var output = new MemoryStream(text.Length / 2 + 64);
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(Encoding.ASCII.GetBytes(text));
        }

        dictionary["Filter"] = new PdfName("FlateDecode");
        return new PdfStream(dictionary, output.ToArray());
    }
}
