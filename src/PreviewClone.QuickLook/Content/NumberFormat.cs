using System.Globalization;
using System.Text;

namespace PreviewClone.QuickLook.Content;

/// <summary>Shows numbers as a spreadsheet does, by its format codes such as <c>#,##0.00;[Red]-0</c> or <c>d mmm yyyy</c>.</summary>
public static class NumberFormat
{
    private static readonly Dictionary<int, string> s_builtIn = new()
    {
        [1] = "0", [2] = "0.00", [3] = "#,##0", [4] = "#,##0.00", [9] = "0%", [10] = "0.00%", [11] = "0.00E+00", [12] = "# ?/?", [13] = "# ??/??",
        [5] = "#,##0;-#,##0", [6] = "#,##0;[Red]-#,##0", [7] = "#,##0.00;-#,##0.00", [8] = "#,##0.00;[Red]-#,##0.00",
        [15] = "d-mmm-yy", [16] = "d-mmm", [17] = "mmm-yy", [18] = "h:mm AM/PM", [19] = "h:mm:ss AM/PM", [20] = "h:mm", [21] = "h:mm:ss",
        [37] = "#,##0 ;(#,##0)", [38] = "#,##0 ;[Red](#,##0)", [39] = "#,##0.00;(#,##0.00)", [40] = "#,##0.00;[Red](#,##0.00)",
        [41] = "#,##0;-#,##0;\"-\"", [42] = "#,##0;-#,##0;\"-\"", [43] = "#,##0.00;-#,##0.00;\"-\"", [44] = "#,##0.00;-#,##0.00;\"-\"",
        [45] = "mm:ss", [46] = "[h]:mm:ss", [47] = "mm:ss.0", [48] = "##0.0E+0", [49] = "@",
    };

    /// <summary>Returns the code of a format that files only name by number.</summary>
    /// <param name="id">The number.</param>
    /// <param name="culture">The country, for the short date.</param>
    /// <returns>The code; "General" for an unknown one.</returns>
    public static string GetBuiltIn(int id, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        return id switch
        {
            14 => ShortDate(culture),
            22 => ShortDate(culture) + " h:mm",

            // Dates and times of Chinese, Japanese and Korean files. The same number is a date in one country and a time in another;
            // a time without a date is less than one day.
            (>= 27 and <= 31) or 36 or (>= 50 and <= 54) or 57 or 58 => ShortDate(culture),
            32 => "h:mm",
            33 => "h:mm:ss",
            34 or 35 or 55 or 56 => "[<1]h:mm:ss;" + ShortDate(culture),
            _ => s_builtIn.GetValueOrDefault(id, "General"),
        };
    }

    /// <summary>Returns whether a code shows a date or a time.</summary>
    /// <param name="code">The code.</param>
    /// <returns><see langword="true"/> for a date.</returns>
    public static bool IsDate(string code)
    {
        ArgumentNullException.ThrowIfNull(code);
        return !code.Equals("General", StringComparison.OrdinalIgnoreCase) && Split(code) is [var first, ..] && Tokenize(first).Any(t => t.Kind == 'd');
    }

    /// <summary>Formats a number.</summary>
    /// <param name="value">The number.</param>
    /// <param name="code">The code.</param>
    /// <param name="culture">The country.</param>
    /// <param name="is1904">Whether dates count from 1904.</param>
    /// <param name="color">Receives the colour that the code asks for, as 0xRRGGBB, or <see langword="null"/>.</param>
    /// <returns>The text.</returns>
    public static string Format(double value, string code, CultureInfo culture, bool is1904, out int? color)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(culture);
        color = null;
        if (code.Length == 0 || code.Equals("General", StringComparison.OrdinalIgnoreCase) || code == "@")
        {
            return General(value, culture);
        }

        var sections = Split(code);
        var (section, isSigned) = Choose(sections, value);
        var tokens = Tokenize(section);
        color = tokens.FirstOrDefault(t => t.Kind == 'c').Text is { } name ? ColorOf(name) : null;
        if (tokens.Any(t => t.Kind == 'd'))
        {
            return FormatDate(value, tokens, culture, is1904) ?? new string('#', 8);
        }

        if (tokens.Any(t => t.Kind == 'g'))
        {
            return string.Concat(tokens.Select(t => t.Kind switch { 'g' => General(isSigned ? value : Math.Abs(value), culture), 'l' => t.Text, _ => string.Empty }));
        }

        return FormatNumber(isSigned ? value : Math.Abs(value), tokens, culture);
    }

    /// <summary>Returns a number without a format in fewer and fewer digits, for a cell that is too narrow for all of them.</summary>
    /// <param name="value">The number.</param>
    /// <param name="culture">The country.</param>
    /// <returns>The texts, the longest first.</returns>
    public static IEnumerable<string> Shorten(double value, CultureInfo culture)
    {
        ArgumentNullException.ThrowIfNull(culture);
        var last = General(value, culture);
        if (Math.Abs(value) is >= 1e-4 and < 1e11)
        {
            for (var digits = 9; digits >= 0; digits--)
            {
                var text = Math.Round(value, digits, MidpointRounding.AwayFromZero).ToString("0.#########", culture);
                if (text != last)
                {
                    yield return last = text;
                }
            }
        }

        for (var digits = 4; digits >= 0; digits--)
        {
            yield return value.ToString("0." + new string('#', digits) + "E+00", culture);
        }
    }

    /// <summary>Formats a number without a code: at most eleven digits, as in a cell.</summary>
    private static string General(double value, CultureInfo culture)
    {
        var size = Math.Abs(value);
        return size >= 1e11 || (size < 1e-9 && size > 0) ? value.ToString("0.#####E+00", culture) : Math.Round(value, Math.Clamp(10 - (int)Math.Floor(Math.Log10(Math.Max(1, size))), 0, 15)).ToString("0.##########", culture);
    }

    private static string ShortDate(CultureInfo culture) => culture.DateTimeFormat.ShortDatePattern.Replace("'", "\"", StringComparison.Ordinal).ToLowerInvariant();

    private static List<string> Split(string code)
    {
        var sections = new List<string>();
        var start = 0;
        var inQuotes = false;
        for (var i = 0; i < code.Length; i++)
        {
            if (code[i] == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (code[i] == '\\' && !inQuotes)
            {
                i++;
            }
            else if (code[i] == ';' && !inQuotes)
            {
                sections.Add(code[start..i]);
                start = i + 1;
            }
        }

        sections.Add(code[start..]);
        return sections;
    }

    /// <summary>Returns the section for a number, and whether it shows the minus sign itself.</summary>
    private static (string Section, bool IsSigned) Choose(List<string> sections, double value)
    {
        var conditions = sections.Select(ReadCondition).ToArray();
        if (conditions.Any(c => c is not null))
        {
            for (var i = 0; i < sections.Count; i++)
            {
                if (conditions[i] is not { } condition || condition(value))
                {
                    return (sections[i], true);
                }
            }

            return (sections[^1], true);
        }

        return sections.Count switch
        {
            1 => (sections[0], true),
            2 => value < 0 ? (sections[1], false) : (sections[0], true),
            _ => value < 0 ? (sections[1], false) : value == 0 ? (sections[2], true) : (sections[0], true),
        };
    }

    private static Func<double, bool>? ReadCondition(string section)
    {
        for (var i = section.IndexOf('['); i >= 0; i = section.IndexOf('[', i + 1))
        {
            var end = section.IndexOf(']', i);
            if (end < 0)
            {
                return null;
            }

            var text = section[(i + 1)..end];
            var length = text.StartsWith(">=", StringComparison.Ordinal) || text.StartsWith("<=", StringComparison.Ordinal) || text.StartsWith("<>", StringComparison.Ordinal) ? 2 : text.Length > 0 && text[0] is '<' or '>' or '=' ? 1 : 0;
            if (length > 0 && double.TryParse(text[length..], NumberStyles.Float, CultureInfo.InvariantCulture, out var limit))
            {
                return text[..length] switch
                {
                    ">=" => v => v >= limit,
                    "<=" => v => v <= limit,
                    "<>" => v => v != limit,
                    ">" => v => v > limit,
                    "<" => v => v < limit,
                    _ => v => v == limit,
                };
            }
        }

        return null;
    }

    // Kinds: l literal, n digits and separators, % percent, e exponent, d date part, c colour, g General, / fraction bar, @ text.
    private static List<(char Kind, string Text)> Tokenize(string section)
    {
        var tokens = new List<(char, string)>();
        for (var i = 0; i < section.Length;)
        {
            var c = section[i];
            switch (c)
            {
                case '"':
                    var end = section.IndexOf('"', i + 1);
                    end = end < 0 ? section.Length : end;
                    tokens.Add(('l', section[(i + 1)..end]));
                    i = end + 1;
                    break;
                case '\\':
                    tokens.Add(('l', i + 1 < section.Length ? section[i + 1].ToString() : string.Empty));
                    i += 2;
                    break;
                case '_':
                    tokens.Add(('l', " ")); // as wide as the next character
                    i += 2;
                    break;
                case '*':
                    i += 2; // fills the cell with the next character
                    break;
                case '[':
                    end = section.IndexOf(']', i);
                    end = end < 0 ? section.Length : end;
                    var inside = section[(i + 1)..end];
                    if (inside.Length > 0 && inside.All(x => x is 'h' or 'H') || inside.Length > 0 && inside.All(x => x is 'm' or 'M') || inside.Length > 0 && inside.All(x => x is 's' or 'S'))
                    {
                        tokens.Add(('d', "[" + char.ToLowerInvariant(inside[0]) + inside.Length));
                    }
                    else if (inside.StartsWith('$'))
                    {
                        tokens.Add(('l', inside[1..].Split('-')[0])); // a currency, then its country
                    }
                    else if (ColorOf(inside) is not null)
                    {
                        tokens.Add(('c', inside));
                    }

                    i = end + 1;
                    break;
                case '0' or '#' or '?' or '.' or ',':
                    var start = i;
                    while (i < section.Length && section[i] is '0' or '#' or '?' or '.' or ',')
                    {
                        i++;
                    }

                    tokens.Add(('n', section[start..i]));
                    break;
                case '%':
                    tokens.Add(('%', "%"));
                    i++;
                    break;
                case '/' when tokens.Count > 0 && tokens[^1].Item1 == 'n':
                    tokens.Add(('/', "/"));
                    i++;
                    break;
                case 'E' or 'e' when i + 1 < section.Length && section[i + 1] is '+' or '-':
                    start = i + 2;
                    i = start;
                    while (i < section.Length && section[i] is '0' or '#')
                    {
                        i++;
                    }

                    tokens.Add(('e', section[start - 1] + section[start..i]));
                    break;
                case 'y' or 'Y' or 'm' or 'M' or 'd' or 'D' or 'h' or 'H' or 's' or 'S':
                    start = i;
                    while (i < section.Length && char.ToLowerInvariant(section[i]) == char.ToLowerInvariant(c))
                    {
                        i++;
                    }

                    tokens.Add(('d', new string(char.ToLowerInvariant(c), i - start)));
                    break;
                case 'A' or 'a' when section.AsSpan(i).StartsWith("AM/PM", StringComparison.OrdinalIgnoreCase) || section.AsSpan(i).StartsWith("A/P", StringComparison.OrdinalIgnoreCase):
                    var length = section.AsSpan(i).StartsWith("AM/PM", StringComparison.OrdinalIgnoreCase) ? 5 : 3;
                    tokens.Add(('d', "a" + length));
                    i += length;
                    break;
                case 'G' or 'g' when section.AsSpan(i).StartsWith("General", StringComparison.OrdinalIgnoreCase):
                    tokens.Add(('g', string.Empty));
                    i += 7;
                    break;
                case '@':
                    tokens.Add(('g', string.Empty));
                    i++;
                    break;
                default:
                    tokens.Add(('l', c.ToString()));
                    i++;
                    break;
            }
        }

        return tokens;
    }

    private static string FormatNumber(double value, List<(char Kind, string Text)> tokens, CultureInfo culture)
    {
        var percents = tokens.Count(t => t.Kind == '%');
        var digits = tokens.FindIndex(t => t.Kind == 'n');
        if (digits < 0)
        {
            return (value < 0 ? "-" : string.Empty) + string.Concat(tokens.Where(t => t.Kind is 'l' or '%').Select(t => t.Text));
        }

        var bar = tokens.FindIndex(t => t.Kind == '/');
        if (bar > 0)
        {
            return FormatFraction(value * Math.Pow(100, percents), tokens, bar, culture);
        }

        // All digits of the section belong to one number, also when there is text between them, as in 000-00-0000.
        var pattern = string.Concat(tokens.Where(t => t.Kind == 'n').Select(t => t.Text));
        var point = pattern.IndexOf('.');
        var whole = point < 0 ? pattern : pattern[..point];
        var fraction = point < 0 ? string.Empty : pattern[(point + 1)..].Replace(",", string.Empty, StringComparison.Ordinal).Replace(".", string.Empty, StringComparison.Ordinal);
        var scaled = whole.Length - whole.TrimEnd(',').Length;
        if (point >= 0)
        {
            scaled += pattern.Length - pattern.TrimEnd(',').Length;
        }

        var exact = Scale(value, percents, scaled);
        value *= Math.Pow(100, percents) / Math.Pow(1000, scaled);
        var hasGroups = whole.TrimEnd(',').Contains(',', StringComparison.Ordinal);
        whole = whole.Replace(",", string.Empty, StringComparison.Ordinal);
        var exponent = tokens.FirstOrDefault(t => t.Kind == 'e').Text;
        if (exponent is not null)
        {
            var format = $"{new string('0', Math.Max(1, whole.Length))}{(fraction.Length > 0 ? "." + fraction.Replace('?', '#') : string.Empty)}E{exponent[0]}{new string('0', Math.Max(1, exponent.Length - 1))}";
            return Around(value.ToString(format, culture));
        }

        var text = exact is { } size ? Math.Round(size, Math.Min(28, fraction.Length), MidpointRounding.AwayFromZero).ToString("F" + Math.Min(30, fraction.Length), CultureInfo.InvariantCulture)
            : Math.Round(Math.Abs(value), Math.Min(15, fraction.Length), MidpointRounding.AwayFromZero).ToString("F" + Math.Min(30, fraction.Length), CultureInfo.InvariantCulture);
        var parts = text.Split('.');
        var left = parts[0].TrimStart('0').PadLeft(whole.Count(c => c == '0'), '0');
        if (hasGroups)
        {
            var grouped = new StringBuilder(left);
            for (var i = left.Length - 3; i > 0; i -= 3)
            {
                grouped.Insert(i, culture.NumberFormat.NumberGroupSeparator);
            }

            left = grouped.ToString();
        }

        var right = parts.Length > 1 ? parts[1] : string.Empty;
        while (right.Length > 0 && right[^1] == '0' && fraction[right.Length - 1] is '#' or '?')
        {
            right = right[..^1];
        }

        var isNegative = value < 0 && text.AsSpan().IndexOfAnyInRange('1', '9') >= 0;
        var number = left + (point >= 0 ? culture.NumberFormat.NumberDecimalSeparator + right : string.Empty);
        if (tokens.Count(t => t.Kind == 'n') > 1 && point < 0)
        {
            return (isNegative ? "-" : string.Empty) + Distribute(number, tokens);
        }

        return (isNegative ? "-" : string.Empty) + Around(number);

        string Around(string inner)
        {
            var result = new StringBuilder();
            var isDone = false;
            foreach (var (kind, content) in tokens)
            {
                if (kind == 'n' && !isDone)
                {
                    result.Append(inner);
                    isDone = true;
                }
                else if (kind is 'l' or '%')
                {
                    result.Append(content);
                }
            }

            return result.ToString();
        }
    }

    /// <summary>
    /// Returns the size of a number as a decimal one. Spreadsheets round the fifteen digits that a number has for its reader: 28.5 % is
    /// kept as 0.285, whose binary form is a little less, and still becomes 29 %.
    /// </summary>
    private static decimal? Scale(double value, int percents, int thousands)
    {
        if (!(Math.Abs(value) < 1e15) || percents > 2 || thousands > 4)
        {
            return null;
        }

        var result = (decimal)Math.Abs(value);
        for (; percents > 0; percents--)
        {
            result *= 100;
        }

        for (; thousands > 0; thousands--)
        {
            result /= 1000;
        }

        return result;
    }

    private static string Distribute(string number, List<(char Kind, string Text)> tokens)
    {
        var result = new StringBuilder();
        var rest = number;
        for (var i = tokens.Count - 1; i >= 0; i--)
        {
            var (kind, text) = tokens[i];
            if (kind == 'n')
            {
                var isFirst = !tokens.Take(i).Any(t => t.Kind == 'n');
                var take = isFirst ? rest.Length : Math.Min(rest.Length, text.Length);
                result.Insert(0, rest[^take..]);
                rest = rest[..^take];
            }
            else if (kind is 'l' or '%')
            {
                result.Insert(0, text);
            }
        }

        return result.ToString();
    }

    private static string FormatFraction(double value, List<(char Kind, string Text)> tokens, int bar, CultureInfo culture)
    {
        var below = bar + 1 < tokens.Count && tokens[bar + 1].Kind == 'n' ? tokens[bar + 1].Text : "?";
        var largest = (int)Math.Pow(10, Math.Clamp(below.Length, 1, 4)) - 1;
        var size = Math.Abs(value);
        var hasWhole = tokens.Take(bar - 1).Any(t => t.Kind == 'n');
        var whole = hasWhole ? Math.Floor(size) : 0;
        var rest = size - whole;
        int above = 0, best = 1;
        var error = double.MaxValue;
        for (var d = 1; d <= largest; d++)
        {
            var n = (int)Math.Round(rest * d);
            var difference = Math.Abs(rest - ((double)n / d));
            if (difference < error - 1e-12)
            {
                (above, best, error) = (n, d, difference);
            }
        }

        if (hasWhole && above == best)
        {
            whole++;
            above = 0;
        }

        var text = above == 0 && hasWhole ? whole.ToString("0", culture) : (whole > 0 ? whole.ToString("0", culture) + " " : string.Empty) + above.ToString(culture) + "/" + best.ToString(culture);
        return (value < 0 ? "-" : string.Empty) + text;
    }

    private static string? FormatDate(double value, List<(char Kind, string Text)> tokens, CultureInfo culture, bool is1904)
    {
        const int EndOfTime = 2958466; // 1 January 10000
        if (value < 0 || value > EndOfTime)
        {
            return null;
        }

        // Files count from 1 January 1900 as day 1, and believe that 1900 had a 29 February.
        var days = is1904 ? value + 1462 : value < 60 ? value + 1 : value;
        var hasFraction = tokens.Any(t => t.Kind == 'n');
        var ticks = (long)Math.Round(days * 86_400_000, MidpointRounding.AwayFromZero) * TimeSpan.TicksPerMillisecond;
        ticks = hasFraction ? ticks : (long)Math.Round(ticks / (double)TimeSpan.TicksPerSecond) * TimeSpan.TicksPerSecond;
        if (ticks >= EndOfTime * TimeSpan.TicksPerDay)
        {
            return null; // midnight of the last day, rounded up
        }

        var date = new DateTime(1899, 12, 30).AddTicks(ticks);

        // Hours, minutes and seconds of a duration come from the same rounded time as the rest: a sum a little below 24 hours is 24:00:00.
        var seconds = (ticks / TimeSpan.TicksPerSecond) - ((is1904 ? 1462 : value < 60 ? 1 : 0) * 86_400L);
        var isTwelve = tokens.Any(t => t is { Kind: 'd', Text: ['a', ..] });
        var names = culture.DateTimeFormat;
        var result = new StringBuilder();
        for (var i = 0; i < tokens.Count; i++)
        {
            var (kind, text) = tokens[i];
            if (kind == 'l')
            {
                result.Append(text);
                continue;
            }

            if (kind == '/')
            {
                result.Append('/');
                continue;
            }

            if (kind == 'n')
            {
                // The part of a second after "ss.", or a lone point between numbers of a date.
                var places = text.Count(c => c == '0');
                result.Append(places == 0 ? text : names.TimeSeparator.Length > 0 ? culture.NumberFormat.NumberDecimalSeparator + date.Millisecond.ToString("000", CultureInfo.InvariantCulture)[..Math.Min(3, places)] : string.Empty);
                continue;
            }

            if (kind != 'd')
            {
                continue;
            }

            result.Append(text switch
            {
                ['[', 'h', ..] => (seconds / 3600).ToString(culture),
                ['[', 'm', ..] => (seconds / 60).ToString(culture),
                ['[', 's', ..] => seconds.ToString(culture),
                ['a', var length] => length == '5' ? date.Hour < 12 ? "AM" : "PM" : date.Hour < 12 ? "A" : "P",
                ['y', ..] => text.Length <= 2 ? (date.Year % 100).ToString("00", culture) : date.Year.ToString("0000", culture),
                "d" => date.Day.ToString(culture),
                "dd" => date.Day.ToString("00", culture),
                "ddd" => names.GetAbbreviatedDayName(date.DayOfWeek),
                ['d', ..] => names.GetDayName(date.DayOfWeek),
                "h" => Hour(date, isTwelve).ToString(culture),
                ['h', ..] => Hour(date, isTwelve).ToString("00", culture),
                "s" => date.Second.ToString(culture),
                ['s', ..] => date.Second.ToString("00", culture),
                ['m', ..] when text.Length <= 2 && IsMinute(tokens, i) => date.Minute.ToString(text.Length == 1 ? "0" : "00", culture),
                "m" => date.Month.ToString(culture),
                "mm" => date.Month.ToString("00", culture),
                "mmm" => names.GetAbbreviatedMonthName(date.Month),
                "mmmmm" => names.GetMonthName(date.Month)[..1],
                _ => names.GetMonthName(date.Month),
            });
        }

        return result.ToString();

        static int Hour(DateTime date, bool isTwelve) => isTwelve ? date.Hour % 12 == 0 ? 12 : date.Hour % 12 : date.Hour;

        // "m" means minutes after an hour and in front of seconds.
        static bool IsMinute(List<(char Kind, string Text)> tokens, int index)
        {
            for (var i = index - 1; i >= 0; i--)
            {
                if (tokens[i].Kind == 'd')
                {
                    if (tokens[i].Text[0] == 'h' || tokens[i].Text.StartsWith("[h", StringComparison.Ordinal))
                    {
                        return true;
                    }

                    break;
                }
            }

            for (var i = index + 1; i < tokens.Count; i++)
            {
                if (tokens[i].Kind == 'd')
                {
                    return tokens[i].Text[0] == 's';
                }
            }

            return false;
        }
    }

    private static int? ColorOf(string name) => name.ToUpperInvariant() switch
    {
        "RED" => 0xFF0000,
        "BLUE" => 0x0000FF,
        "GREEN" => 0x008000,
        "BLACK" => 0,
        "WHITE" => 0xFFFFFF,
        "YELLOW" => 0xC9A400,
        "MAGENTA" => 0xFF00FF,
        "CYAN" => 0x00B7C3,
        _ => null,
    };
}
