using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace PreviewClone.Core.Vision;

/// <summary>
/// Pure, deterministic data detectors for Live Text (M3-DESIGN §1/§3): URLs, e-mail addresses, phone numbers, dates and
/// IBAN-like numbers, with character ranges into the source text. Overlaps are resolved by priority
/// (e-mail &gt; URL &gt; IBAN &gt; date &gt; phone), then by earliest start and longest match; results are sorted by start.
/// </summary>
public static partial class DataDetector
{
    /// <summary>
    /// The match timeout of every detector pattern, in milliseconds: a guard against pathological input only. It is wall-clock
    /// time (first-call JIT and thread pre-emption count), so it is generous enough that a busy machine never drops detections.
    /// </summary>
    private const int MatchTimeoutMs = 2000;

    private const char Mask = '\u0001';

    // Labels after which a number is an identifier rather than a phone number (en, de, fr, es, it, nl, pt, tr).
    private static readonly HashSet<string> NonPhoneLabels = new(StringComparer.Ordinal)
    {
        "isbn", "isbn-10", "isbn-13", "issn", "serial", "s/n", "sn", "version", "ver", "build", "invoice", "order", "ref", "reference",
        "sku", "item", "article", "part", "account", "acct", "iban", "vat", "ean", "upc", "rechnung", "rechnungsnummer", "bestellung",
        "bestellnummer", "kundennummer", "seriennummer", "artikel", "facture", "commande", "série", "factura", "pedido", "serie",
        "fattura", "ordine", "factuur", "bestelling", "fatura", "encomenda", "sipariş", "seri",
    };

    // "Serial no.", "Order number": the number word is skipped before the label is looked up.
    private static readonly HashSet<string> NumberWords = new(StringComparer.Ordinal) { "no", "nr", "nº", "n°", "number", "nummer", "num", "numéro", "número", "numero", "numara" };

    /// <summary>
    /// Month names (lower-case, diacritics kept and also stripped) for en, de, fr, es, it, nl, pt and tr, plus English
    /// three/four-letter abbreviations.
    /// </summary>
    private static readonly Dictionary<string, int> MonthNames = BuildMonthTable();

    /// <summary>Detects every data item in <paramref name="text"/>.</summary>
    /// <param name="text">The text (e.g. a Live Text line or a whole page).</param>
    /// <param name="culture">
    /// Resolves ambiguous numeric dates (e.g. 03/04/2025): day-first unless the culture's short date pattern puts the month
    /// first. <see langword="null"/> uses <see cref="CultureInfo.CurrentCulture"/>.
    /// </param>
    /// <returns>The non-overlapping detections, sorted by start.</returns>
    /// <remarks>
    /// Detectors run in priority order on a working copy in which already chosen ranges are masked, so a lower-priority
    /// detector never swallows a higher-priority item (e.g. a phone number next to a date).
    /// </remarks>
    public static IReadOnlyList<DataDetection> Detect(string text, CultureInfo? culture = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        var chosen = new List<DataDetection>();
        if (text.Length == 0)
        {
            return chosen;
        }

        var monthFirst = IsMonthFirst(culture ?? CultureInfo.CurrentCulture);
        var working = text.ToCharArray();
        Action<string, List<DataDetection>>[] detectors =
        [
            AddEmails,
            AddUrls,
            AddIbans,
            (s, o) => AddDates(s, monthFirst, o),
            AddPhones,
        ];
        foreach (var detector in detectors)
        {
            var found = new List<DataDetection>();
            try
            {
                detector(new string(working), found);
            }
            catch (RegexMatchTimeoutException)
            {
                // Pathological input for this detector: keep what it found before the timeout and run the others.
            }

            foreach (var d in found.OrderBy(d => d.Start).ThenByDescending(d => d.Length))
            {
                if (chosen.Any(c => d.Start < c.End && c.Start < d.End))
                {
                    continue;
                }

                chosen.Add(d with { Text = text.Substring(d.Start, d.Length) });
                Array.Fill(working, Mask, d.Start, d.Length);
            }
        }

        chosen.Sort((a, b) => a.Start.CompareTo(b.Start));
        return chosen;
    }

    /// <summary>Returns whether <paramref name="iban"/> (spaces allowed) has the IBAN structure and a valid mod-97 checksum.</summary>
    /// <param name="iban">The candidate.</param>
    /// <returns><see langword="true"/> when valid.</returns>
    public static bool IsValidIban(string iban)
    {
        ArgumentNullException.ThrowIfNull(iban);
        var compact = iban.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (compact.Length is < 15 or > 34 || !char.IsAsciiLetterUpper(compact[0]) || !char.IsAsciiLetterUpper(compact[1])
            || !char.IsAsciiDigit(compact[2]) || !char.IsAsciiDigit(compact[3]) || !compact.All(char.IsAsciiLetterOrDigit))
        {
            return false;
        }

        var remainder = 0;
        foreach (var c in compact[4..] + compact[..4])
        {
            var value = char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            remainder = value >= 10 ? ((remainder * 100) + value) % 97 : ((remainder * 10) + value) % 97;
        }

        return remainder == 1;
    }

    private static void AddEmails(string text, List<DataDetection> output)
    {
        foreach (Match m in EmailRegex().Matches(text))
        {
            output.Add(new DataDetection(DataDetectionKind.Email, m.Index, m.Length, m.Value, m.Value));
        }
    }

    private static void AddUrls(string text, List<DataDetection> output)
    {
        foreach (Match m in UrlRegex().Matches(text))
        {
            var value = TrimUrl(m.Value);
            if (value.Length < 4 || !value.Contains('.', StringComparison.Ordinal))
            {
                continue;
            }

            var normalized = value.Contains("://", StringComparison.Ordinal) ? value : "https://" + value;
            output.Add(new DataDetection(DataDetectionKind.Url, m.Index, value.Length, value, normalized));
        }
    }

    private static void AddIbans(string text, List<DataDetection> output)
    {
        foreach (Match m in IbanRegex().Matches(text))
        {
            var value = m.Value.TrimEnd();
            if (IsValidIban(value))
            {
                output.Add(new DataDetection(DataDetectionKind.Iban, m.Index, value.Length, value, value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant()));
            }
        }
    }

    private static void AddDates(string text, bool monthFirst, List<DataDetection> output)
    {
        foreach (Match m in IsoDateRegex().Matches(text))
        {
            TryAddDate(output, m, Int(m.Groups["y"]), Int(m.Groups["m"]), Int(m.Groups["d"]));
        }

        foreach (Match m in NumericDateRegex().Matches(text))
        {
            var a = Int(m.Groups["a"]);
            var b = Int(m.Groups["b"]);
            var year = Int(m.Groups["y"]);
            if (m.Groups["y"].Length == 2)
            {
                year += year < 70 ? 2000 : 1900;
            }

            // Unambiguous when one part exceeds 12; otherwise follow the culture.
            var (month, day) = a > 12 ? (b, a) : b > 12 ? (a, b) : monthFirst ? (a, b) : (b, a);
            TryAddDate(output, m, year, month, day);
        }

        foreach (Match m in DayMonthNameRegex().Matches(text))
        {
            if (TryGetMonth(m.Groups["mon"].Value, out var month))
            {
                TryAddDate(output, m, Int(m.Groups["y"]), month, Int(m.Groups["d"]));
            }
        }

        foreach (Match m in MonthNameDayRegex().Matches(text))
        {
            if (TryGetMonth(m.Groups["mon"].Value, out var month))
            {
                TryAddDate(output, m, Int(m.Groups["y"]), month, Int(m.Groups["d"]));
            }
        }
    }

    private static void TryAddDate(List<DataDetection> output, Match m, int year, int month, int day)
    {
        if (year is < 1 or > 9999 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month))
        {
            return;
        }

        var date = new DateOnly(year, month, day);
        output.Add(new DataDetection(DataDetectionKind.Date, m.Index, m.Length, m.Value, date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)) { Date = date });
    }

    private static void AddPhones(string text, List<DataDetection> output)
    {
        foreach (Match m in PhoneRegex().Matches(text))
        {
            var value = m.Value;
            var digits = new StringBuilder(value.Length);
            foreach (var c in value)
            {
                if (char.IsAsciiDigit(c))
                {
                    digits.Append(c);
                }
            }

            var international = value.StartsWith('+') || value.StartsWith("00", StringComparison.Ordinal);
            var core = value.StartsWith("00", StringComparison.Ordinal) ? digits.ToString(2, digits.Length - 2) : digits.ToString();
            if (core.Length is < 7 or > 15)
            {
                continue;
            }

            var hasSeparator = value.AsSpan(international ? 1 : 0).IndexOfAny(" ().-/") >= 0;
            if (!international && !hasSeparator && !(core.Length >= 10 && core[0] == '0'))
            {
                continue; // a bare run of digits is more likely an invoice or reference number
            }

            if (value.Count(c => c == '(') != value.Count(c => c == ')') || DateShapedRegex().IsMatch(value))
            {
                continue; // unbalanced, or an (invalid) date such as 31/02/2025
            }

            if (IsUnlikelyPhone(text, m.Index, value))
            {
                continue; // an amount, a version, an ISBN or a labelled serial/reference number
            }

            output.Add(new DataDetection(DataDetectionKind.PhoneNumber, m.Index, m.Length, value, international ? "+" + core : core));
        }
    }

    private static bool IsUnlikelyPhone(string text, int index, string value)
    {
        // "1.234.567" (as in "1.234.567,89 EUR") is a European amount, not a number to call.
        if (ThousandsRegex().IsMatch(value))
        {
            return true;
        }

        // Versions and ISBNs have a one-digit group after the first ("10.0.26100.1", "978-3-16-148410-0"); a trunk prefix in
        // parentheses ("+44 (0)20 …") and a leading country or long-distance code ("1-800-…") do not count.
        var groups = ParenthesisedRegex().Replace(value, " ").Split([' ', '.', '-', '/', '+'], StringSplitOptions.RemoveEmptyEntries);
        for (var i = 1; i < groups.Length; i++)
        {
            if (groups[i].Length == 1)
            {
                return true;
            }
        }

        // A label right before the number on the same line ("ISBN", "Serial no.", "Version", "Invoice").
        var start = Math.Max(0, index - 32);
        var before = text[start..index];
        var newline = before.LastIndexOfAny(['\n', '\r']);
        var tokens = LabelTokenRegex().Matches(newline >= 0 ? before[(newline + 1)..] : before).Select(t => t.Value.ToLowerInvariant()).ToList();
        if (tokens.Count > 1 && NumberWords.Contains(tokens[^1]))
        {
            tokens.RemoveAt(tokens.Count - 1);
        }

        return tokens.Count > 0 && NonPhoneLabels.Contains(tokens[^1]);
    }

    private static string TrimUrl(string url)
    {
        var end = url.Length;
        while (end > 0)
        {
            var c = url[end - 1];
            if (c is '.' or ',' or ';' or ':' or '!' or '?' or '\'' or '"')
            {
                end--;
            }
            else if (c is ')' or ']' or '}')
            {
                var open = c == ')' ? '(' : c == ']' ? '[' : '{';
                var span = url.AsSpan(0, end);
                if (span.Count(open) < span.Count(c))
                {
                    end--;
                }
                else
                {
                    break;
                }
            }
            else
            {
                break;
            }
        }

        return url[..end];
    }

    private static bool IsMonthFirst(CultureInfo culture)
    {
        var pattern = culture.DateTimeFormat.ShortDatePattern;
        var m = pattern.IndexOf('M', StringComparison.Ordinal);
        var d = pattern.IndexOf('d', StringComparison.Ordinal);
        return m >= 0 && d >= 0 && m < d;
    }

    private static bool TryGetMonth(string name, out int month)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        return MonthNames.TryGetValue(key, out month) || MonthNames.TryGetValue(TextNormalization.StripDiacritics(key), out month);
    }

    private static int Int(Group g) => int.Parse(g.ValueSpan, NumberStyles.None, CultureInfo.InvariantCulture);

    private static Dictionary<string, int> BuildMonthTable()
    {
        string[][] languages =
        [
            ["january", "february", "march", "april", "may", "june", "july", "august", "september", "october", "november", "december"],
            ["januar", "februar", "märz", "april", "mai", "juni", "juli", "august", "september", "oktober", "november", "dezember"],
            ["janvier", "février", "mars", "avril", "mai", "juin", "juillet", "août", "septembre", "octobre", "novembre", "décembre"],
            ["enero", "febrero", "marzo", "abril", "mayo", "junio", "julio", "agosto", "septiembre", "octubre", "noviembre", "diciembre"],
            ["gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre"],
            ["januari", "februari", "maart", "april", "mei", "juni", "juli", "augustus", "september", "oktober", "november", "december"],
            ["janeiro", "fevereiro", "março", "abril", "maio", "junho", "julho", "agosto", "setembro", "outubro", "novembro", "dezembro"],
            ["ocak", "şubat", "mart", "nisan", "mayıs", "haziran", "temmuz", "ağustos", "eylül", "ekim", "kasım", "aralık"],
            ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"],
        ];
        var table = new Dictionary<string, int>(StringComparer.Ordinal) { ["sept"] = 9, ["setiembre"] = 9, ["maerz"] = 3 };
        foreach (var names in languages)
        {
            for (var i = 0; i < 12; i++)
            {
                table.TryAdd(names[i], i + 1);
                table.TryAdd(TextNormalization.StripDiacritics(names[i]), i + 1);
            }
        }

        return table;
    }

    [GeneratedRegex(@"(?<![\w.%+-])[A-Za-z0-9._%+-]+@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:\.[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)*\.[A-Za-z]{2,24}(?![\w-])", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(?<![\w@/.-])(?:(?:https?|ftp)://[^\s<>""'`\u0001]+|www\.[^\s<>""'`\u0001]+|(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:com|org|net|edu|gov|int|info|biz|io|app|dev|eu|uk|de|fr|es|it|nl|pt|tr|ch|at|be|ca|us|au)(?![\w-])(?:/[^\s<>""'`\u0001]*)?)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?(?![A-Za-z0-9])", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex IbanRegex();

    [GeneratedRegex(@"(?<![\d.\-/])(?<y>\d{4})-(?<m>\d{1,2})-(?<d>\d{1,2})(?![\d\-/])", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"(?<![\d.\-/])(?<a>\d{1,2})(?<sep>[./-])(?<b>\d{1,2})\k<sep>(?<y>\d{4}|\d{2})(?![\d\-/]|\.\d)", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex NumericDateRegex();

    [GeneratedRegex(@"(?<!\d)(?<d>\d{1,2})(?:st|nd|rd|th|\.|º|°)?\s+(?:de\s+|di\s+)?(?<mon>\p{L}{3,10}\.?),?\s+(?:de\s+)?(?<y>\d{4})(?!\d)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex DayMonthNameRegex();

    [GeneratedRegex(@"(?<!\p{L})(?<mon>\p{L}{3,10}\.?)\s+(?<d>\d{1,2})(?:st|nd|rd|th)?,?\s+(?<y>\d{4})(?!\d)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, MatchTimeoutMs)]
    private static partial Regex MonthNameDayRegex();

    [GeneratedRegex(@"^\d{1,4}[./-]\d{1,2}[./-]\d{1,4}$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex DateShapedRegex();

    [GeneratedRegex(@"^\d{1,3}(?:\.\d{3})+$", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ThousandsRegex();

    [GeneratedRegex(@"\(\d{1,5}\)", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex ParenthesisedRegex();

    [GeneratedRegex(@"[\p{L}\d/º°-]+", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex LabelTokenRegex();

    [GeneratedRegex(@"(?<![\w+])(?:\+|00)?(?:\(\d{1,5}\)[ .\-]?)?\d(?:[ .\-/]?(?:\(\d{1,5}\)|\d)){5,18}(?![\w])", RegexOptions.CultureInvariant, MatchTimeoutMs)]
    private static partial Regex PhoneRegex();
}
