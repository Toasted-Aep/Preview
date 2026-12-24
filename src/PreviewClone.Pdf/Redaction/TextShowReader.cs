using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>One text-showing operation that PDFium turns into a text object, with its character codes.</summary>
/// <param name="FontResource">The font resource name in effect.</param>
/// <param name="FontSubtype">The font's <c>/Subtype</c> (Type1, TrueType, Type0, Type3, ...), or null when unresolved.</param>
/// <param name="Codes">The character codes, or <see langword="null"/> when the font's code lengths are unknown.</param>
internal sealed record TextShowRecord(string FontResource, string? FontSubtype, uint[]? Codes);

/// <summary>
/// Recovers the exact character codes of a page's text objects (PDFium exposes no getter for them) by reading the page's
/// content stream with the managed parser. Operations are counted with PDFium's own rules
/// (<c>CPDF_StreamContentParser::AddTextObject</c>): <c>Tj</c>, <c>'</c> and <c>"</c> with a non-empty string and
/// <c>TJ</c> with at least one non-empty string create one text object each, once a font has been selected.
/// </summary>
internal static class TextShowReader
{
    /// <summary>Reads the text-showing operations of the first page of a (single-page) PDF.</summary>
    /// <param name="pdf">The PDF bytes.</param>
    /// <returns>The operations in content order, or <see langword="null"/> when the content cannot be decoded.</returns>
    /// <exception cref="NotSupportedException">The content takes far more work than its size allows (<see cref="PdfWorkBudget"/>).</exception>
    public static IReadOnlyList<TextShowRecord>? Read(byte[] pdf)
    {
        var reader = PdfFileReader.Open(pdf);
        var budget = PdfWorkBudget.ForContent(pdf.Length);
        var pages = reader.GetPages();
        if (pages.Count == 0 || reader.GetPageContent(pages[0], budget) is not { } content)
        {
            return null;
        }

        var resources = reader.ResolveDictionary(reader.GetInherited(pages[0], "Resources"));
        var fonts = reader.ResolveDictionary(resources?["Font"]);
        var records = new List<TextShowRecord>();
        var fontStack = new Stack<string?>();
        string? font = null;
        var fontCache = new Dictionary<string, (string? Subtype, CodeSplitter? Splitter)>();
        foreach (var operation in PdfContentParser.Parse(content, budget))
        {
            switch (operation.Operator)
            {
                case "q":
                    fontStack.Push(font);
                    break;
                case "Q":
                    if (fontStack.Count > 0)
                    {
                        font = fontStack.Pop();
                    }

                    break;
                case "Tf" when operation.Operands.Count >= 1 && operation.Operands[0] is PdfName name:
                    font = name.Value;
                    break;
                case "Tj" or "'" or "\"":
                    if (operation.Operands.Count > 0 && operation.Operands[^1] is PdfString { Bytes.Length: > 0 } text && font is not null)
                    {
                        records.Add(Create(font, text.Bytes));
                    }

                    break;
                case "TJ":
                    if (operation.Operands.Count > 0 && operation.Operands[^1] is PdfArray array && font is not null)
                    {
                        var strings = array.Items.OfType<PdfString>().Where(s => s.Bytes.Length > 0).ToList();
                        if (strings.Count > 0)
                        {
                            records.Add(Create(font, strings.SelectMany(s => s.Bytes).ToArray()));
                        }
                    }

                    break;
            }
        }

        return records;

        TextShowRecord Create(string fontName, byte[] bytes)
        {
            if (!fontCache.TryGetValue(fontName, out var info))
            {
                var dictionary = reader.ResolveDictionary(fonts?[fontName]);
                info = (dictionary?.GetName("Subtype"), CodeSplitter.For(dictionary, reader, budget));
                fontCache[fontName] = info;
            }

            return new TextShowRecord(fontName, info.Subtype, info.Splitter?.Split(bytes));
        }
    }

    /// <summary>Splits a shown string into character codes according to a font's encoding.</summary>
    internal sealed class CodeSplitter
    {
        /// <summary>The most code ranges that are compared with every code (sound CMaps have a handful).</summary>
        private const int MaxRanges = 256;

        private readonly int _fixedLength;
        private readonly List<(byte[] Low, byte[] High)> _ranges;

        private CodeSplitter(int fixedLength, List<(byte[] Low, byte[] High)> ranges)
        {
            _fixedLength = fixedLength;
            _ranges = ranges;
        }

        /// <summary>Creates the splitter for a font dictionary.</summary>
        /// <param name="font">The font (null: PDFium falls back to standard Helvetica, one byte per code).</param>
        /// <param name="reader">The file reader (resolves the encoding CMap).</param>
        /// <param name="budget">The budget of the operation.</param>
        /// <returns>The splitter, or <see langword="null"/> when the code lengths are unknown.</returns>
        public static CodeSplitter? For(PdfDictionary? font, PdfFileReader reader, PdfWorkBudget budget)
        {
            if (font is null || font.GetName("Subtype") != "Type0")
            {
                return new CodeSplitter(1, []);
            }

            switch (reader.Resolve(font["Encoding"]))
            {
                case PdfName { Value: var name }:
                    return name.StartsWith("Identity-", StringComparison.Ordinal) || name.Contains("UCS2", StringComparison.Ordinal) || name.Contains("UTF16", StringComparison.Ordinal)
                        ? new CodeSplitter(2, [])
                        : null;
                case PdfStream cmap when PdfFilters.Decode(cmap, reader.Resolve, budget) is { } data:
                    var ranges = ParseCodespaceRanges(data, budget);
                    return ranges.Count is > 0 and <= MaxRanges ? new CodeSplitter(0, ranges) : null;
                default:
                    return null;
            }
        }

        /// <summary>Splits bytes into codes.</summary>
        /// <param name="bytes">The string bytes.</param>
        /// <returns>The codes, or <see langword="null"/> when the bytes do not match the code space.</returns>
        public uint[]? Split(byte[] bytes)
        {
            if (_fixedLength > 0)
            {
                if (bytes.Length % _fixedLength != 0)
                {
                    return null;
                }

                var codes = new uint[bytes.Length / _fixedLength];
                for (var i = 0; i < codes.Length; i++)
                {
                    uint code = 0;
                    for (var k = 0; k < _fixedLength; k++)
                    {
                        code = (code << 8) | bytes[(i * _fixedLength) + k];
                    }

                    codes[i] = code;
                }

                return codes;
            }

            var result = new List<uint>();
            var p = 0;
            while (p < bytes.Length)
            {
                var length = 0;
                for (var n = 1; n <= 4 && length == 0 && p + n <= bytes.Length; n++)
                {
                    foreach (var (low, high) in _ranges)
                    {
                        if (low.Length == n && InRange(bytes.AsSpan(p, n), low, high))
                        {
                            length = n;
                            break;
                        }
                    }
                }

                if (length == 0)
                {
                    return null;
                }

                uint code = 0;
                for (var k = 0; k < length; k++)
                {
                    code = (code << 8) | bytes[p + k];
                }

                result.Add(code);
                p += length;
            }

            return [.. result];
        }

        private static bool InRange(ReadOnlySpan<byte> value, byte[] low, byte[] high)
        {
            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] < low[i] || value[i] > high[i])
                {
                    return false;
                }
            }

            return true;
        }

        private static List<(byte[] Low, byte[] High)> ParseCodespaceRanges(byte[] cmap, PdfWorkBudget budget)
        {
            var ranges = new List<(byte[], byte[])>();
            var lexer = new PdfLexer(cmap, budget: budget);
            var inside = false;
            byte[]? low = null;
            while (lexer.Next() != PdfTokenKind.End)
            {
                if (lexer.Kind == PdfTokenKind.Keyword)
                {
                    inside = lexer.Text switch
                    {
                        "begincodespacerange" => true,
                        "endcodespacerange" => false,
                        _ => inside,
                    };
                    low = null;
                }
                else if (inside && lexer.Kind == PdfTokenKind.String)
                {
                    if (low is null)
                    {
                        low = lexer.StringBytes;
                    }
                    else
                    {
                        if (low.Length == lexer.StringBytes.Length && low.Length is >= 1 and <= 4)
                        {
                            ranges.Add((low, lexer.StringBytes));
                        }

                        low = null;
                    }
                }
            }

            return ranges;
        }
    }
}
