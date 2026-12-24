using System.Globalization;
using System.Text;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// Brings text to one spelling before it is compared, because a PDF file writes the same word in many ways: the page may show
/// a ligature, an accent drawn as a glyph of its own or a hyphen at the end of a line, while a bookmark or the metadata has
/// plain letters. Folded text is lower case and has no accents, ligatures, invisible characters or language marks; hyphens
/// and quotation marks have one form each, and white space is a single space.
/// </summary>
/// <param name="Text">The folded text.</param>
/// <param name="Starts">For every character of <paramref name="Text"/>, where the original character it comes from starts.</param>
/// <param name="Ends">For every character of <paramref name="Text"/>, where the original character it comes from ends.</param>
/// <param name="Borders">The places in <paramref name="Text"/> where a word may begin or end between two letters.</param>
internal sealed record FoldedText(string Text, IReadOnlyList<int> Starts, IReadOnlyList<int> Ends, IReadOnlySet<int> Borders)
{
    private static readonly HashSet<int> s_none = [];

    /// <summary>Starts and ends the code of a language inside a text string (ISO 32000-1, 7.9.2.2).</summary>
    private const char LanguageEscape = '\u001B';

    /// <summary>What PDFium reports for the hyphen of a word that goes on in the next line.</summary>
    private const char LineBreakHyphen = '\u0002';

    private const int MaxLanguageLength = 8;

    /// <summary>Wraps a text that is compared as it is.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text; every character stands for itself.</returns>
    public static FoldedText AsIs(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        return new FoldedText(text, new Positions(text.Length, 0), new Positions(text.Length, 1), s_none);
    }

    /// <summary>Folds a text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="keepSpaces">Whether white space is kept as one space, or left out.</param>
    /// <returns>The folded text.</returns>
    public static FoldedText Fold(string text, bool keepSpaces = true)
    {
        ArgumentNullException.ThrowIfNull(text);
        var output = new StringBuilder(text.Length);
        var starts = new List<int>(text.Length);
        var ends = new List<int>(text.Length);
        HashSet<int>? borders = null;
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (c == LanguageEscape && LanguageEscapeLength(text, i) is > 0 and var length)
            {
                i += length;
                continue;
            }

            if (c < 0x80)
            {
                if (char.IsWhiteSpace(c))
                {
                    AddSpace(i, i + 1);
                }
                else if (c == XmlText.NodeBorder)
                {
                    (borders ??= []).Add(output.Length);
                }
                else if (c >= ' ' && c != 0x7F)
                {
                    Add(c == '`' ? '\'' : char.ToLowerInvariant(c), i, i + 1);
                }

                i++;
                continue;
            }

            if (!Rune.TryGetRuneAt(text, i, out var rune))
            {
                Add(c, i, i + 1); // Half a surrogate pair.
                i++;
                continue;
            }

            var end = i + rune.Utf16SequenceLength;
            foreach (var part in Decompose(rune))
            {
                if (Rune.IsWhiteSpace(part))
                {
                    AddSpace(i, end);
                }
                else if (!IsIgnored(part))
                {
                    foreach (var letter in Replace(Rune.ToLowerInvariant(part)))
                    {
                        Add(letter, i, end);
                    }
                }
            }

            i = end;
        }

        return new FoldedText(output.ToString(), starts, ends, borders ?? s_none);

        void Add(char value, int start, int end)
        {
            output.Append(value);
            starts.Add(start);
            ends.Add(end);
        }

        void AddSpace(int start, int end)
        {
            if (!keepSpaces)
            {
                return;
            }

            if (output.Length > 0 && output[^1] == ' ')
            {
                ends[^1] = end;
            }
            else
            {
                Add(' ', start, end);
            }
        }
    }

    /// <summary>
    /// Returns the ways a removed piece of text can be written elsewhere: when a line ended inside a word, the word also occurs
    /// in one piece, with or without its hyphen.
    /// </summary>
    /// <param name="run">The text as it was removed from the page.</param>
    /// <returns>The spellings.</returns>
    public static IReadOnlyList<string> Spellings(string run)
    {
        ArgumentNullException.ThrowIfNull(run);
        var asWritten = new StringBuilder(run.Length);
        var hyphenated = new StringBuilder(run.Length);
        var joined = new StringBuilder(run.Length);
        for (var i = 0; i < run.Length; i++)
        {
            var c = run[i];
            var isMarked = c is LineBreakHyphen or '\uFFFE' or '\u00AD';
            var next = i + 1;
            while (next < run.Length && char.IsWhiteSpace(run[next]))
            {
                next++;
            }

            if (isMarked && next == run.Length)
            {
                continue; // The rest of the word was not removed.
            }

            if ((isMarked || (c is '-' or '\u2010' && next > i + 1)) && next < run.Length && char.IsLetter(run[next]) && i > 0 && char.IsLetter(run[i - 1]))
            {
                // "Wolken-" and "bruch" in the next line: "Wolken-bruch" or "Wolkenbruch", but also "Nord- und Ostsee".
                asWritten.Append('-').Append(isMarked ? string.Empty : " ");
                hyphenated.Append('-');
                i = next - 1;
                continue;
            }

            c = isMarked ? '-' : c;
            asWritten.Append(c);
            hyphenated.Append(c);
            joined.Append(c);
        }

        return new[] { asWritten.ToString(), hyphenated.ToString(), joined.ToString() }.Distinct(StringComparer.Ordinal).ToList();
    }

    /// <summary>Removes the marks that say in which language a text string goes on.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The text without them.</returns>
    public static string WithoutLanguages(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        for (var i = text.IndexOf(LanguageEscape, StringComparison.Ordinal); i >= 0; i = text.IndexOf(LanguageEscape, i))
        {
            text = text.Remove(i, Math.Max(1, LanguageEscapeLength(text, i)));
        }

        return text;
    }

    private static int LanguageEscapeLength(string text, int start)
    {
        // The code of a language and perhaps of a country between two escape characters; the two letters of a code share one
        // UTF-16 unit, but there are writers that spell them out.
        var end = start + 1;
        while (end < text.Length && end - start <= MaxLanguageLength && IsLanguageUnit(text[end]))
        {
            end++;
        }

        return end > start + 1 && end < text.Length && text[end] == LanguageEscape ? end - start + 1 : 0;

        static bool IsLanguageUnit(char c) => IsLanguageLetter(c & 0xFF) && (c < 0x100 || IsLanguageLetter(c >> 8));

        static bool IsLanguageLetter(int c) => c is '-' || char.IsAsciiLetter((char)c);
    }

    private static IEnumerable<Rune> Decompose(Rune rune)
    {
        if (IsSpacingAccent(rune.Value))
        {
            return []; // Its decomposition is a space with an accent on it.
        }

        var text = rune.ToString();
        return text.IsNormalized(NormalizationForm.FormKD) ? [rune] : text.Normalize(NormalizationForm.FormKD).EnumerateRunes();
    }

    /// <summary>Accents that a font draws as a glyph of their own, next to the letter they belong to.</summary>
    private static bool IsSpacingAccent(int value) => value is 0xA8 or 0xAF or 0xB4 or 0xB8 or (>= 0x2C6 and <= 0x2DD);

    private static bool IsIgnored(Rune rune) => rune.Value switch
    {
        // Accents, and the vowel marks of Hebrew and Arabic.
        >= 0x300 and <= 0x36F or >= 0x1AB0 and <= 0x1AFF or >= 0x1DC0 and <= 0x1DFF or >= 0x20D0 and <= 0x20FF or >= 0xFE20 and <= 0xFE2F => true,
        >= 0x591 and <= 0x5C7 or >= 0x64B and <= 0x65F or 0x640 or 0x670 => true,

        // Variation selectors and everything that has no width: soft hyphens, joiners, directions, tags, byte order marks.
        >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF or 0xFFFE or 0xFFFF => true,
        _ => Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control,
    };

    private static string Replace(Rune rune) => rune.Value switch
    {
        0xDF or 0x1E9E => "ss",
        0xE6 => "ae",
        0x153 => "oe",
        0xF8 => "o",
        0x131 or 0x237 => rune.Value == 0x131 ? "i" : "j",
        0x142 => "l",
        0x111 or 0xF0 => "d",
        0x127 => "h",
        0x3C2 => "\u03C3",
        >= 0x2010 and <= 0x2015 or 0x2212 or 0x2043 => "-",
        >= 0x2018 and <= 0x201B or 0x2032 or 0x2035 or 0x2039 or 0x203A => "'",
        >= 0x201C and <= 0x201F or 0x2033 or 0x2036 or 0xAB or 0xBB => "\"",
        0x2044 or 0x2215 => "/",
        _ => rune.ToString(),
    };

    /// <summary>The numbers from 0 (or 1) on.</summary>
    private sealed class Positions(int count, int first) : IReadOnlyList<int>
    {
        public int Count => count;

        public int this[int index] => index + first;

        public IEnumerator<int> GetEnumerator() => Enumerable.Range(first, count).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
