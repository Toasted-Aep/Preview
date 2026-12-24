using System.Buffers;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// Finds text removed by redaction where it is repeated outside the page content (outline titles, document information,
/// structure alternate text, annotation contents, XMP). Each removed run of glyphs is matched as a whole; in addition, each
/// word of four or more characters that looks identifying - it contains a digit or <c>@</c>, or starts with a capital letter -
/// is matched on word boundaries. Short and lower-case common words alone never match, so redacting a paragraph does not
/// strip ordinary words from every title. Both sides are folded first (<see cref="FoldedText"/>), so case, accents,
/// ligatures, hyphenation and invisible characters make no difference, and in longer runs neither does white space.
/// </summary>
internal sealed partial class RedactedTextMatcher
{
    /// <summary>The most fragments matched (the longest win); a redaction of a whole book can yield very many words.</summary>
    public const int MaxFragments = 100_000;

    private const int MinRunLength = 3;
    private const int MinWordLength = 4;

    /// <summary>From this length (without white space) on, a run is compared without white space: fonts draw it as gaps.</summary>
    private const int MinCompactLength = 6;

    /// <summary>How many characters of a fragment the quick check in front of the search looks at.</summary>
    private const int PrefixLength = 3;

    /// <summary>The largest text that is folded in one piece.</summary>
    private const int MaxSearchedAtOnce = 1 << 20;

    private const int PieceOverlap = 1 << 14;

    private readonly IReadOnlyList<(string Text, bool IsWord)> _fragments;
    private readonly Set _compact;
    private readonly Set _spaced;
    private Set? _literal;
    private Set? _literalWords;

    private RedactedTextMatcher(IReadOnlyList<(string Text, bool IsWord)> fragments, bool wholeShortRuns)
    {
        _fragments = fragments;
        var compact = new List<Pattern>();
        var spaced = new List<Pattern>();
        for (var i = 0; i < fragments.Count; i++)
        {
            var (text, isWord) = fragments[i];
            var folded = FoldedText.Fold(text).Text.Trim();
            var withoutSpaces = FoldedText.Fold(text, keepSpaces: false).Text;
            if (!isWord && withoutSpaces.Length >= MinCompactLength)
            {
                compact.Add(new Pattern(withoutSpaces, i, IsWord: false));
            }
            else if (folded.Length > 0)
            {
                spaced.Add(new Pattern(folded, i, isWord || wholeShortRuns));
            }
        }

        _compact = new Set(compact);
        _spaced = new Set(spaced);
        Count = compact.Count + spaced.Count;
    }

    /// <summary>Gets the number of fragments that are looked for.</summary>
    public int Count { get; }

    /// <summary>Creates a matcher for the removed runs, or returns <see langword="null"/> when nothing is worth matching.</summary>
    /// <param name="runs">The removed glyph runs (and removed field values).</param>
    /// <returns>The matcher, or <see langword="null"/>.</returns>
    public static RedactedTextMatcher? Create(IEnumerable<string> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var matcher = new RedactedTextMatcher(Fragments(runs), wholeShortRuns: false);
        return matcher.Count == 0 ? null : matcher;
    }

    /// <summary>
    /// Creates a matcher that tells whether whole runs still occur somewhere (<see cref="Find"/>). Single words of a run are
    /// left out, and short runs only count as whole words: the rest of the document may well use them.
    /// </summary>
    /// <param name="runs">The removed glyph runs (and removed field values).</param>
    /// <param name="minLength">The shortest run that counts (letters and signs; an ideograph counts twice).</param>
    /// <returns>The matcher, or <see langword="null"/> when no run is long enough.</returns>
    public static RedactedTextMatcher? CreateForRuns(IEnumerable<string> runs, int minLength)
    {
        ArgumentNullException.ThrowIfNull(runs);
        var fragments = Fragments(runs).Where(f => !f.IsWord && Weight(f.Text) >= minLength).ToList();
        var matcher = new RedactedTextMatcher(fragments, wholeShortRuns: true);
        return matcher.Count == 0 ? null : matcher;
    }

    /// <summary>Returns the fragments a set of runs yields (normalized, longest first, at most <see cref="MaxFragments"/>).</summary>
    /// <param name="runs">The runs.</param>
    /// <returns>The fragments.</returns>
    internal static IReadOnlyList<(string Text, bool IsWord)> Fragments(IEnumerable<string> runs)
    {
        var result = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in runs.Where(r => !string.IsNullOrWhiteSpace(r)).SelectMany(FoldedText.Spellings))
        {
            var run = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            if (Weight(run) >= MinRunLength && run.Any(c => char.IsLetterOrDigit(c) || char.IsSurrogate(c)))
            {
                result[run] = false;
            }

            foreach (var word in run.Split(' '))
            {
                var trimmed = word.Trim('.', ',', ';', ':', '!', '?', '(', ')', '[', ']', '"', '\'', '\u201C', '\u201D', '\u201E', '\u2018', '\u2019', '\u201A', '\u00AB', '\u00BB');
                if (trimmed.Length >= MinWordLength && trimmed != run && LooksIdentifying(trimmed))
                {
                    result.TryAdd(trimmed, true);
                }
            }
        }

        return result.OrderByDescending(p => p.Key.Length).ThenBy(p => p.Key, StringComparer.Ordinal).Take(MaxFragments).Select(p => (p.Key, p.Value)).ToList();
    }

    /// <summary>Removes every redacted fragment from a text.</summary>
    /// <param name="text">The text.</param>
    /// <param name="scrubbed">The text without the fragments; empty when they could not be told apart from the rest.</param>
    /// <returns>Whether anything was removed.</returns>
    public bool TryScrub(string text, out string scrubbed)
    {
        scrubbed = text;
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        // Removing one fragment can bring the halves of another one together.
        var found = false;
        for (var pass = 0; pass < 8; pass++)
        {
            var spans = Search(scrubbed, null);
            if (spans is { Count: 0 })
            {
                // An address or a script may write the text with the escapes of its own language: such a text goes as a whole.
                if (Unescape(scrubbed) is { } decoded && Matches(decoded))
                {
                    break;
                }

                scrubbed = found ? FoldedText.WithoutLanguages(scrubbed).Trim() : text;
                return found;
            }

            found = true;
            if (spans is null)
            {
                break; // A text made to exhaust the search is removed rather than kept unverified.
            }

            var kept = new StringBuilder(scrubbed.Length);
            var position = 0;
            foreach (var (start, end) in spans.Order())
            {
                if (start > position)
                {
                    kept.Append(scrubbed, position, start - position);
                }

                position = Math.Max(position, end);
            }

            scrubbed = kept.Append(scrubbed, position, scrubbed.Length - position).ToString();
        }

        scrubbed = string.Empty;
        return true;
    }

    /// <summary>
    /// Returns whether an XML document (an XMP packet) repeats redacted text: in a text node, an attribute, a comment or a
    /// name that its author chose, or spread over several text nodes.
    /// </summary>
    /// <param name="packet">The bytes, in any encoding that XML allows.</param>
    /// <returns>Whether it matches. Data that is not well-formed is searched as plain text.</returns>
    public bool MatchesXml(byte[] packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        return XmlText.TryRead(packet) is { } xml
            ? Matches(xml)
            : Matches(XmlText.DecodeText(packet) ?? Encoding.Latin1.GetString(packet));
    }

    /// <summary>Returns whether an XML document repeats redacted text (see <see cref="MatchesXml"/>).</summary>
    /// <param name="xml">The document.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(XmlText xml)
    {
        ArgumentNullException.ThrowIfNull(xml);
        return Matches(xml.Joined) || Matches(xml.Separated) || xml.Nodes.Any(Matches) || xml.Names.Any(Matches);
    }

    /// <summary>Returns whether a text contains any redacted fragment, also with the escapes of HTML, an address or a script.</summary>
    /// <param name="text">The text.</param>
    /// <returns>Whether it matches.</returns>
    public bool Matches(string text)
        => !string.IsNullOrEmpty(text)
            && (Search(text, null) is null or { Count: > 0 } || (Unescape(text) is { } decoded && Search(decoded, null) is null or { Count: > 0 }));

    /// <summary>Collects which fragments a text contains.</summary>
    /// <param name="text">The text.</param>
    /// <param name="found">Receives the numbers of the fragments.</param>
    /// <param name="minInformation">
    /// How much a fragment has to say to count, in bits (<see cref="GetChanceLimit"/>), where it could occur by chance or the
    /// borders of words are not known: then only longer runs count. 0 looks for all fragments.
    /// </param>
    /// <returns>Whether any was found.</returns>
    public bool Find(string text, ISet<int> found, double minInformation = 0)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(found);
        if (text.Length > MaxSearchedAtOnce)
        {
            // The pieces overlap, so a fragment at a border is found in one of them.
            var any = false;
            for (var start = 0; start < text.Length; start += MaxSearchedAtOnce - PieceOverlap)
            {
                any |= Find(text.Substring(start, Math.Min(MaxSearchedAtOnce, text.Length - start)), found, minInformation);
            }

            return any;
        }

        var hit = Search(text, found, minInformation) is null or { Count: > 0 };
        return (Unescape(text) is { } decoded && Search(decoded, found, minInformation) is null or { Count: > 0 }) || hit;
    }

    /// <summary>
    /// Collects which longer runs occur in data that is not text, byte for byte, in the encodings that programs use inside such
    /// data (Latin-1, UTF-8 and UTF-16).
    /// </summary>
    /// <param name="data">The data.</param>
    /// <param name="found">Receives the numbers of the fragments.</param>
    /// <param name="isSyntax">
    /// Whether the data is written in the language of PDF or fonts, where numbers are coordinates and codes: "100.000 700" says
    /// nothing there.
    /// </param>
    /// <returns>Whether any was found.</returns>
    public bool FindLiteral(byte[] data, ISet<int> found, bool isSyntax = false)
    {
        ArgumentNullException.ThrowIfNull(data);
        ArgumentNullException.ThrowIfNull(found);
        var literal = isSyntax ? _literalWords ??= CreateLiteral(hasNumbers: false) : _literal ??= CreateLiteral(hasNumbers: true);
        if (literal.IsEmpty)
        {
            return false;
        }

        var before = found.Count;
        var spans = new List<(int, int)>();
        for (var start = 0; start < data.Length; start += MaxSearchedAtOnce - PieceOverlap)
        {
            var piece = Encoding.Latin1.GetString(data, start, Math.Min(MaxSearchedAtOnce, data.Length - start));
            literal.Search(FoldedText.AsIs(piece), spans, found, 0);
        }

        return spans.Count > 0 || found.Count > before;
    }

    private Set CreateLiteral(bool hasNumbers) => new(_fragments
        .Select((f, i) => (f.Text, f.IsWord, Number: i))
        .Where(f => !f.IsWord && f.Text.Length >= MinCompactLength && (hasNumbers || f.Text.AsSpan().IndexOfAnyExcept(s_operandCharacters) >= 0))
        .SelectMany(f => s_literalEncodings.Select(e => new Pattern(Encoding.Latin1.GetString(e.GetBytes(f.Text)), f.Number, IsWord: false)))
        .Distinct());

    /// <summary>
    /// Returns how much a fragment has to say so that it does not occur by chance in an amount of text whose characters may
    /// stand for others: the codes of a font are often letters, but not the ones it shows.
    /// </summary>
    /// <param name="length">The length of the text.</param>
    /// <returns>The information in bits.</returns>
    public double GetChanceLimit(long length) => Math.Max(MinCompactLength * LetterInformation, Math.Log2(100.0 * Math.Max(1, length) * Math.Max(1, Count)));

    private const double LetterInformation = 4.3;
    private const double DigitInformation = 3.3;

    private static readonly SearchValues<char> s_operandCharacters = SearchValues.Create("0123456789 .+-");
    private static readonly Encoding[] s_literalEncodings = [Encoding.Latin1, new UTF8Encoding(false), Encoding.BigEndianUnicode, Encoding.Unicode];

    /// <summary>Estimates how much a text says: one of 20 letters or 10 digits at each place, next to nothing when a character repeats.</summary>
    private static double GetInformation(string text)
    {
        var bits = 0.0;
        for (var i = 0; i < text.Length; i++)
        {
            bits += i > 0 && text[i] == text[i - 1] ? 1 : char.IsDigit(text[i]) ? DigitInformation : text[i] > 0xFF ? 2 * LetterInformation : LetterInformation;
        }

        return bits;
    }

    /// <summary>Decodes character references, percent codes and script escapes, or returns <see langword="null"/> when there are none.</summary>
    private static string? Unescape(string text)
    {
        var decoded = text;
        if (decoded.Contains('&', StringComparison.Ordinal))
        {
            decoded = WebUtility.HtmlDecode(decoded);
        }

        if (decoded.Contains('%', StringComparison.Ordinal))
        {
            decoded = PercentCodes().Replace(decoded, m =>
            {
                var bytes = Convert.FromHexString(m.Value.Replace("%", string.Empty, StringComparison.Ordinal));
                try
                {
                    return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes);
                }
                catch (DecoderFallbackException)
                {
                    return Encoding.Latin1.GetString(bytes);
                }
            });
        }

        if (decoded.Contains('\\', StringComparison.Ordinal))
        {
            decoded = ScriptEscapes().Replace(decoded, m => m.Groups["s"].Success
                ? m.Groups["s"].Value
                : Rune.TryCreate(Convert.ToInt32(m.Groups["c"].Value, 16), out var rune) ? rune.ToString() : m.Value);
        }

        return decoded.Length == text.Length ? null : decoded;
    }

    [GeneratedRegex("(?:%[0-9A-Fa-f]{2})+")]
    private static partial Regex PercentCodes();

    /// <summary><c>\u00FC</c>, <c>\u{FC}</c>, <c>\xFC</c>, and a sign behind a backslash.</summary>
    [GeneratedRegex(@"\\(?:u(?<c>[0-9A-Fa-f]{4})|u\{(?<c>[0-9A-Fa-f]{1,6})\}|x(?<c>[0-9A-Fa-f]{2})|(?<s>[^\w\s]))")]
    private static partial Regex ScriptEscapes();

    /// <summary>Returns how much a text says: its characters without white space, where an ideograph counts twice.</summary>
    private static int Weight(string text) => text.Sum(c => char.IsWhiteSpace(c) ? 0 : IsIdeographic(c) ? 2 : 1);

    /// <summary>Returns whether a character belongs to a script that has no spaces between words.</summary>
    private static bool IsIdeographic(char c) => c is >= '\u2E80' and <= '\u9FFF' or >= '\uAC00' and <= '\uD7AF' or >= '\uF900' and <= '\uFAFF' or >= '\u0E00' and <= '\u0EFF' or >= '\u1100' and <= '\u11FF';

    private static bool LooksIdentifying(string word)
        => word.Any(char.IsDigit) || word.Contains('@', StringComparison.Ordinal) || char.IsUpper(word[0]);

    /// <summary>Returns the places of all fragments in the original text, or <see langword="null"/> when the search was given up.</summary>
    private List<(int Start, int End)>? Search(string text, ISet<int>? found, double minInformation = 0)
    {
        var spans = new List<(int, int)>();
        var complete = _compact.IsEmpty || _compact.Search(FoldedText.Fold(text, keepSpaces: false), spans, found, minInformation);
        complete &= minInformation > 0 || _spaced.IsEmpty || _spaced.Search(FoldedText.Fold(text), spans, found, 0);
        return complete ? spans : null;
    }

    private readonly record struct Pattern(string Text, int Number, bool IsWord)
    {
        /// <summary>Gets how much the pattern says, in bits.</summary>
        public double Information { get; } = GetInformation(Text);
    }

    /// <summary>Patterns in ordinal order, which works like a trie: patterns with a common start stand next to each other.</summary>
    private sealed class Set
    {
        private readonly Pattern[] _patterns;
        private readonly HashSet<ulong> _prefixes = [];
        private readonly int _shortest;

        public Set(IEnumerable<Pattern> patterns)
        {
            _patterns = [.. patterns.OrderBy(p => p.Text, StringComparer.Ordinal)];
            foreach (var pattern in _patterns)
            {
                _prefixes.Add(Prefix(pattern.Text, 0, pattern.Text.Length));
            }

            _shortest = _patterns.Length == 0 ? 0 : _patterns.Min(p => p.Text.Length);
        }

        public bool IsEmpty => _patterns.Length == 0;

        /// <summary>Adds the places of all patterns; returns <see langword="false"/> when that takes far more work than the text allows.</summary>
        public bool Search(FoldedText folded, List<(int Start, int End)> spans, ISet<int>? found, double minInformation)
        {
            var text = folded.Text;
            var work = 1_000_000L + (256L * text.Length);
            for (var start = 0; start < text.Length; start++)
            {
                if (!MayStart(text, start))
                {
                    continue;
                }

                var (low, high) = (0, _patterns.Length);
                var end = -1;
                for (var length = 0; low < high; length++)
                {
                    // The shortest of the patterns that begin with the text read so far come first.
                    while (low < high && _patterns[low].Text.Length == length)
                    {
                        if (_patterns[low].Information >= minInformation && (!_patterns[low].IsWord || IsWholeWord(folded, start, length)))
                        {
                            end = start + length;
                            found?.Add(_patterns[low].Number);
                        }

                        low++;
                    }

                    if (start + length >= text.Length || low >= high)
                    {
                        break;
                    }

                    var next = text[start + length];
                    low = FirstNotBelow(low, high, length, next);
                    high = FirstNotBelow(low, high, length, (char)Math.Min(next + 1, char.MaxValue));
                    if ((work -= 32) < 0)
                    {
                        return false;
                    }
                }

                if (end > start)
                {
                    spans.Add((folded.Starts[start], folded.Ends[end - 1]));
                }
            }

            return true;
        }

        private static ulong Prefix(string text, int start, int available)
        {
            var key = 0UL;
            for (var i = 0; i < PrefixLength; i++)
            {
                key = (key << 16) | (i < available ? text[start + i] : 0UL);
            }

            return key;
        }

        private bool MayStart(string text, int start)
        {
            // Patterns shorter than the prefix are stored with zeros in the place of the missing characters.
            for (var available = Math.Min(PrefixLength, text.Length - start); available > 0 && available >= Math.Min(_shortest, PrefixLength); available--)
            {
                if (_prefixes.Contains(Prefix(text, start, available)))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsWholeWord(FoldedText folded, int start, int length) => IsBorder(folded, start) && IsBorder(folded, start + length);

        /// <summary>Returns whether a word may begin or end in front of a character.</summary>
        private static bool IsBorder(FoldedText folded, int index)
            => index == 0 || index >= folded.Text.Length || !IsWordCharacter(folded.Text[index - 1]) || !IsWordCharacter(folded.Text[index]) || folded.Borders.Contains(index);

        private static bool IsWordCharacter(char c) => char.IsLetterOrDigit(c) && !IsIdeographic(c);

        /// <summary>Finds the first pattern of a range (with a common start) whose character at an index is not below another.</summary>
        private int FirstNotBelow(int low, int high, int index, char value)
        {
            while (low < high)
            {
                var middle = (low + high) >>> 1;
                if (_patterns[middle].Text[index] < value)
                {
                    low = middle + 1;
                }
                else
                {
                    high = middle;
                }
            }

            return low;
        }
    }
}
