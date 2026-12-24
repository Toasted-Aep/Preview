using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Vision;

namespace PreviewClone.Core.Forms;

/// <summary>A profile key matched to a label.</summary>
/// <param name="Key">The <see cref="PersonalInfoKeys"/> key.</param>
/// <param name="Score">The score in [0, 1].</param>
public readonly record struct AutoFillMatch(string Key, double Score);

/// <summary>
/// Pure AutoFill matcher (M3-DESIGN §1/§6): maps a field label to a <see cref="PersonalInfoProfile"/> key with the
/// <see cref="AutoFillKeywords"/> table and formats the value (dates by culture or by a format hint in the label).
/// </summary>
/// <remarks>
/// <para>Scoring: the label is tokenized; each keyword phrase must appear as a contiguous token run, tokens compared with
/// <c>1</c> for equality, <c>0.85</c> for a Levenshtein distance of 1 (both ≥ 5 letters), <c>0.75</c> for distance 2 (both
/// ≥ 8 letters) and <c>0.8</c> when a single-token keyword of ≥ 6 letters is contained in a longer token (compounds such as
/// "Mobiltelefon"). Phrase score = mean token similarity × (0.6 + 0.4 × coverage), coverage = share of the label's
/// non-stop-word tokens inside the matched run (stop words include articles/conjunctions of the eight languages, field-name
/// prefixes such as "txt"/"fld" and date-format tokens such as "dd", "mm", "yyyy", "tt", "jj", "aaaa"). A key scores its best phrase; ties go to the earlier key in
/// <see cref="PersonalInfoKeys.All"/>. Custom profile entries match their label exactly (score 1).</para>
/// </remarks>
public static partial class AutoFillMatcher
{
    /// <summary>The default minimum score for "one click fills all confident matches".</summary>
    public const double DefaultThreshold = 0.7;

    /// <summary>The highest score of a match whose label carries an <see cref="AutoFillKeywords.Qualifiers"/> word outside the phrase.</summary>
    public const double QualifiedCap = 0.45;

    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "of", "the", "a", "an", "and", "or", "your", "please", "enter",
        "de", "di", "du", "des", "la", "le", "les", "el", "los", "las", "il", "lo", "gli", "et", "ou", "y", "e", "o",
        "van", "der", "die", "das", "dem", "den", "und", "oder", "het", "een", "en", "da", "do", "dos", "das", "ihr", "ihre",
        "votre", "su", "tu", "seu", "sua", "uw", "ve", "veya",
        "txt", "fld", "field", "text", "tb", "tf", "input", "frm", "form",
        "dd", "mm", "yy", "yyyy", "tt", "jj", "jjjj", "aa", "aaaa", "gg",
    };

    private static readonly List<(string Key, string[] Tokens)> Phrases = BuildPhrases();

    /// <summary>
    /// Splits a label into folded tokens: camelCase and letter/digit boundaries split, diacritics folded
    /// (<see cref="TextNormalization.StripDiacritics"/>), any non-alphanumeric character separates.
    /// </summary>
    /// <param name="label">The label.</param>
    /// <returns>The tokens.</returns>
    public static IReadOnlyList<string> Tokenize(string? label)
    {
        if (string.IsNullOrWhiteSpace(label))
        {
            return [];
        }

        var spaced = new StringBuilder(label.Length + 8);
        for (var i = 0; i < label.Length; i++)
        {
            var c = label[i];
            if (i > 0)
            {
                var p = label[i - 1];
                if ((char.IsLower(p) && char.IsUpper(c)) || (char.IsLetter(p) && char.IsDigit(c)) || (char.IsDigit(p) && char.IsLetter(c)))
                {
                    spaced.Append(' ');
                }
            }

            spaced.Append(c);
        }

        var folded = TextNormalization.StripDiacritics(spaced.ToString());
        return TokenSplitter().Split(folded).Where(t => t.Length > 0).ToArray();
    }

    /// <summary>Returns every key whose score is positive, best first.</summary>
    /// <param name="label">The label.</param>
    /// <returns>The ranked matches.</returns>
    public static IReadOnlyList<AutoFillMatch> Rank(string? label)
    {
        var tokens = Tokenize(label);
        if (tokens.Count == 0)
        {
            return [];
        }

        var significant = tokens.Count(t => !StopWords.Contains(t));
        var best = new Dictionary<string, double>(StringComparer.Ordinal);
        foreach (var (key, phrase) in Phrases)
        {
            var score = ScorePhrase(tokens, phrase, significant);
            if (score > 0 && (!best.TryGetValue(key, out var current) || score > current))
            {
                best[key] = score;
            }
        }

        var order = PersonalInfoKeys.All;
        return best
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => IndexOf(order, kv.Key))
            .Select(kv => new AutoFillMatch(kv.Key, Math.Round(kv.Value, 6)))
            .ToArray();
    }

    /// <summary>Returns the best key for a label, or <see langword="null"/> when nothing matches.</summary>
    /// <param name="label">The label.</param>
    /// <returns>The match.</returns>
    public static AutoFillMatch? Match(string? label)
    {
        var ranked = Rank(label);
        return ranked.Count > 0 ? ranked[0] : null;
    }

    /// <summary>
    /// Returns the value of <paramref name="key"/> in <paramref name="profile"/> formatted for filling: the date of birth by
    /// the label's format hint (e.g. "TT.MM.JJJJ", "jj/mm/aaaa", "MM/DD/YYYY") or else the culture's short date pattern.
    /// </summary>
    /// <param name="profile">The profile.</param>
    /// <param name="key">The key.</param>
    /// <param name="culture">The culture for dates.</param>
    /// <param name="labelHint">The label, scanned for a date format hint.</param>
    /// <returns>The value, or <see langword="null"/> when blank.</returns>
    public static string? GetValue(PersonalInfoProfile profile, string key, CultureInfo culture, string? labelHint = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(culture);
        return key == PersonalInfoKeys.DateOfBirth
            ? profile.DateOfBirth is { } dob ? FormatDate(dob, culture, labelHint) : null
            : profile.GetRawValue(key);
    }

    /// <summary>Formats a date by a format hint found in <paramref name="labelHint"/>, else by the culture's short date pattern.</summary>
    /// <param name="date">The date.</param>
    /// <param name="culture">The culture.</param>
    /// <param name="labelHint">Text that may contain a hint such as "DD/MM/YYYY", "TT.MM.JJJJ", "gg-mm-aaaa", "AAAA-MM-JJ".</param>
    /// <returns>The formatted date.</returns>
    public static string FormatDate(DateOnly date, CultureInfo culture, string? labelHint = null)
    {
        ArgumentNullException.ThrowIfNull(culture);
        if (!string.IsNullOrEmpty(labelHint))
        {
            foreach (Match m in DateHint().Matches(labelHint))
            {
                if (TryBuildFormat(m, out var format))
                {
                    return date.ToString(format, CultureInfo.InvariantCulture);
                }
            }
        }

        return date.ToString(culture.DateTimeFormat.ShortDatePattern, culture);
    }

    /// <summary>
    /// Suggests a value for one field: custom profile entries whose label equals the field label first; otherwise the best key
    /// of the first label (primary, then alternate) whose score reaches <paramref name="threshold"/>, when the profile has a
    /// value for that key.
    /// </summary>
    /// <param name="field">The field.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="culture">The culture for dates.</param>
    /// <param name="threshold">The minimum score.</param>
    /// <returns>The suggestion, or <see langword="null"/>.</returns>
    public static FormFieldSuggestion? Suggest(AutoFillField field, PersonalInfoProfile profile, CultureInfo culture, double threshold = DefaultThreshold)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(culture);
        foreach (var label in new[] { field.Label, field.AlternateLabel })
        {
            var custom = MatchCustom(profile, label);
            if (custom is not null)
            {
                return new FormFieldSuggestion(field.FieldId, PersonalInfoKeys.CustomPrefix + custom.Value.Key, custom.Value.Value, 1);
            }
        }

        // The first label with a confident match decides the key; a key without a profile value yields no suggestion (never a
        // weaker key: "Middle name" must not receive the full name).
        foreach (var label in new[] { field.Label, field.AlternateLabel })
        {
            if (Match(label) is not { } match || match.Score < threshold)
            {
                continue;
            }

            var value = GetValue(profile, match.Key, culture, label);
            return value is null ? null : new FormFieldSuggestion(field.FieldId, match.Key, value, match.Score);
        }

        return null;
    }

    /// <summary>Suggests values for many fields (AutoFill button); fields without a confident match are omitted.</summary>
    /// <param name="fields">The fields.</param>
    /// <param name="profile">The profile.</param>
    /// <param name="culture">The culture for dates.</param>
    /// <param name="threshold">The minimum score.</param>
    /// <returns>The suggestions in field order.</returns>
    public static IReadOnlyList<FormFieldSuggestion> SuggestAll(IEnumerable<AutoFillField> fields, PersonalInfoProfile profile, CultureInfo culture, double threshold = DefaultThreshold)
    {
        ArgumentNullException.ThrowIfNull(fields);
        return fields.Select(f => Suggest(f, profile, culture, threshold)).OfType<FormFieldSuggestion>().ToArray();
    }

    /// <summary>Returns the Levenshtein edit distance (insert, delete, substitute; each cost 1).</summary>
    /// <param name="a">The first string.</param>
    /// <param name="b">The second string.</param>
    /// <returns>The distance.</returns>
    public static int Levenshtein(string a, string b)
    {
        ArgumentNullException.ThrowIfNull(a);
        ArgumentNullException.ThrowIfNull(b);
        if (a.Length == 0)
        {
            return b.Length;
        }

        var previous = new int[b.Length + 1];
        var current = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= a.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var cost = a[i - 1] == b[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[b.Length];
    }

    private static double ScorePhrase(IReadOnlyList<string> tokens, string[] phrase, int significant)
    {
        var best = 0.0;
        for (var start = 0; start + phrase.Length <= tokens.Count; start++)
        {
            var sum = 0.0;
            var ok = true;
            for (var k = 0; k < phrase.Length; k++)
            {
                var s = TokenSimilarity(tokens[start + k], phrase[k], phrase.Length == 1);
                if (s <= 0)
                {
                    ok = false;
                    break;
                }

                sum += s;
            }

            if (!ok)
            {
                continue;
            }

            var covered = 0;
            for (var k = 0; k < phrase.Length; k++)
            {
                if (!StopWords.Contains(tokens[start + k]))
                {
                    covered++;
                }
            }

            var coverage = significant == 0 ? 1 : Math.Min(1.0, (double)covered / significant);
            var score = sum / phrase.Length * (0.6 + (0.4 * coverage));
            if (HasQualifierOutside(tokens, start, phrase.Length))
            {
                // "Emergency contact name", "Spouse's date of birth": about someone else, never a confident match.
                score = Math.Min(score, QualifiedCap);
            }

            best = Math.Max(best, score);
        }

        return best;
    }

    private static bool HasQualifierOutside(IReadOnlyList<string> tokens, int start, int length)
    {
        for (var i = 0; i < tokens.Count; i++)
        {
            if ((i < start || i >= start + length) && AutoFillKeywords.Qualifiers.Contains(tokens[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static double TokenSimilarity(string token, string keyword, bool singleTokenKeyword)
    {
        if (token == keyword)
        {
            return 1;
        }

        if (token.Length >= 5 && keyword.Length >= 5)
        {
            var distance = Levenshtein(token, keyword);
            if (distance == 1)
            {
                return 0.85;
            }

            if (distance == 2 && token.Length >= 8 && keyword.Length >= 8)
            {
                return 0.75;
            }
        }

        return singleTokenKeyword && keyword.Length >= 6 && token.Length > keyword.Length && token.Contains(keyword, StringComparison.Ordinal) ? 0.8 : 0;
    }

    private static (string Key, string Value)? MatchCustom(PersonalInfoProfile profile, string? label)
    {
        if (string.IsNullOrWhiteSpace(label) || profile.Custom.Count == 0)
        {
            return null;
        }

        var wanted = string.Join(' ', Tokenize(label));
        foreach (var (key, value) in profile.Custom.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (!string.IsNullOrWhiteSpace(value) && string.Join(' ', Tokenize(key)) == wanted)
            {
                return (key, value.Trim());
            }
        }

        return null;
    }

    private static bool TryBuildFormat(Match m, out string format)
    {
        format = string.Empty;
        string[] groups = [m.Groups["g1"].Value.ToLowerInvariant(), m.Groups["g2"].Value.ToLowerInvariant(), m.Groups["g3"].Value.ToLowerInvariant()];
        var sep = m.Groups["sep"].Value;
        var parts = new string[3];
        bool day = false, month = false, year = false;
        for (var i = 0; i < 3; i++)
        {
            var g = groups[i];
            var c = g[0];
            if (g.Any(x => x != c))
            {
                return false;
            }

            if (c == 'm' && !month)
            {
                parts[i] = g.Length == 1 ? "M" : "MM";
                month = true;
            }
            else if ((c is 'y' or 'a' || (c == 'j' && g.Length >= 3) || (c == 'j' && day)) && !year)
            {
                parts[i] = g.Length >= 3 ? "yyyy" : "yy";
                year = true;
            }
            else if (c is 'd' or 't' or 'g' or 'j' && !day && g.Length <= 2)
            {
                parts[i] = g.Length == 1 ? "d" : "dd";
                day = true;
            }
            else
            {
                return false;
            }
        }

        if (!(day && month && year))
        {
            return false;
        }

        var escaped = sep == "." ? "'.'" : sep == "/" ? "'/'" : sep;
        format = string.Join(escaped, parts);
        return true;
    }

    private static int IndexOf(IReadOnlyList<string> list, string key)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i] == key)
            {
                return i;
            }
        }

        return int.MaxValue;
    }

    private static List<(string Key, string[] Tokens)> BuildPhrases()
    {
        var list = new List<(string, string[])>();
        foreach (var key in PersonalInfoKeys.All)
        {
            if (!AutoFillKeywords.Table.TryGetValue(key, out var languages))
            {
                continue;
            }

            foreach (var phrase in languages.Values.SelectMany(p => p).Distinct(StringComparer.Ordinal))
            {
                var tokens = Tokenize(phrase).ToArray();
                if (tokens.Length > 0)
                {
                    list.Add((key, tokens));
                }
            }
        }

        return list;
    }

    [GeneratedRegex(@"[^\p{L}\p{N}]+", RegexOptions.CultureInvariant)]
    private static partial Regex TokenSplitter();

    [GeneratedRegex(@"(?<![\p{L}])(?<g1>[dDtTjJgGmMyYaA]{1,4})(?<sep>[./\- ])(?<g2>[dDtTjJgGmMyYaA]{1,4})\k<sep>(?<g3>[dDtTjJgGmMyYaA]{1,4})(?![\p{L}])", RegexOptions.CultureInvariant)]
    private static partial Regex DateHint();
}
