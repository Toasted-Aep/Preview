using System.Globalization;
using System.Text;

namespace PreviewClone.Core.Vision;

/// <summary>Culture-independent text folding shared by the data detectors and the AutoFill matcher.</summary>
public static class TextNormalization
{
    /// <summary>
    /// Lower-cases (invariant) and removes diacritics (NFD, non-spacing marks dropped), mapping letters that do not
    /// decompose: <c>ß→ss</c>, <c>ı→i</c>, <c>ø→o</c>, <c>æ→ae</c>, <c>œ→oe</c>, <c>đ→d</c>, <c>ł→l</c>.
    /// </summary>
    /// <param name="text">The text.</param>
    /// <returns>The folded text.</returns>
    public static string StripDiacritics(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var decomposed = text.ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            switch (c)
            {
                case 'ß': sb.Append("ss"); break;
                case 'ı': sb.Append('i'); break;
                case 'ø': sb.Append('o'); break;
                case 'æ': sb.Append("ae"); break;
                case 'œ': sb.Append("oe"); break;
                case 'đ': sb.Append('d'); break;
                case 'ł': sb.Append('l'); break;
                default:
                    if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
                    {
                        sb.Append(c);
                    }

                    break;
            }
        }

        return sb.ToString().Normalize(NormalizationForm.FormC);
    }
}
