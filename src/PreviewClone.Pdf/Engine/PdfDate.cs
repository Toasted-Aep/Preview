using System.Globalization;
using System.Text.RegularExpressions;

namespace PreviewClone.Pdf.Engine;

/// <summary>PDF date strings (ISO 32000-1 §7.9.4): <c>D:YYYYMMDDHHmmSSOHH'mm'</c>.</summary>
internal static partial class PdfDate
{
    /// <summary>Formats a time as a PDF date string.</summary>
    /// <param name="value">The time.</param>
    /// <returns>The PDF date string, e.g. <c>D:20261130143000+01'00'</c>.</returns>
    public static string Format(DateTimeOffset value)
    {
        var offset = value.Offset;
        var core = value.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        if (offset == TimeSpan.Zero)
        {
            return "D:" + core + "Z";
        }

        var sign = offset < TimeSpan.Zero ? '-' : '+';
        var abs = offset.Duration();
        return string.Create(CultureInfo.InvariantCulture, $"D:{core}{sign}{abs.Hours:00}'{abs.Minutes:00}'");
    }

    /// <summary>Parses a PDF date string; lenient about missing trailing fields and the optional <c>D:</c> prefix.</summary>
    /// <param name="text">The text.</param>
    /// <param name="value">The parsed time.</param>
    /// <returns>Whether parsing succeeded.</returns>
    public static bool TryParse(string? text, out DateTimeOffset value)
    {
        value = default;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var match = DatePattern().Match(text.Trim());
        if (!match.Success)
        {
            return false;
        }

        static int Field(Group g, int fallback) => g.Success ? int.Parse(g.Value, CultureInfo.InvariantCulture) : fallback;

        try
        {
            var year = Field(match.Groups["y"], 1);
            var month = Math.Clamp(Field(match.Groups["mo"], 1), 1, 12);
            var day = Math.Clamp(Field(match.Groups["d"], 1), 1, DateTime.DaysInMonth(year, month));
            var hour = Math.Clamp(Field(match.Groups["h"], 0), 0, 23);
            var minute = Math.Clamp(Field(match.Groups["mi"], 0), 0, 59);
            var second = Math.Clamp(Field(match.Groups["s"], 0), 0, 59);
            var offset = TimeSpan.Zero;
            if (match.Groups["sign"].Success && match.Groups["sign"].Value is "+" or "-")
            {
                offset = new TimeSpan(Field(match.Groups["oh"], 0), Field(match.Groups["om"], 0), 0);
                if (match.Groups["sign"].Value == "-")
                {
                    offset = -offset;
                }

                if (offset.Duration() > TimeSpan.FromHours(14))
                {
                    offset = TimeSpan.Zero;
                }
            }

            value = new DateTimeOffset(year, month, day, hour, minute, second, offset);
            return true;
        }
        catch (ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    [GeneratedRegex(@"^(?:D:)?(?<y>\d{4})(?<mo>\d{2})?(?<d>\d{2})?(?<h>\d{2})?(?<mi>\d{2})?(?<s>\d{2})?(?:(?<sign>[Zz+\-])(?:(?<oh>\d{2})'?(?<om>\d{2})?'?)?)?", RegexOptions.CultureInvariant)]
    private static partial Regex DatePattern();
}
