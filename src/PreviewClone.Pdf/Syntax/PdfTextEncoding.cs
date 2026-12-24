using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>Decodes and encodes the text strings of a PDF file (ISO 32000-2, 7.9.2.2).</summary>
internal static class PdfTextEncoding
{
    /// <summary>What <c>PDFDocEncoding</c> has at 0x18 to 0x1F, where Latin-1 has control characters.</summary>
    private const string PdfAccents = "\u02D8\u02C7\u02C6\u02D9\u02DD\u02DB\u02DA\u02DC";

    /// <summary>What <c>PDFDocEncoding</c> has at 0x80 to 0xA0.</summary>
    private const string PdfSigns = "\u2022\u2020\u2021\u2026\u2014\u2013\u0192\u2044\u2039\u203A\u2212\u2030\u201E\u201C\u201D\u2018\u2019\u201A\u2122\uFB01\uFB02\u0141\u0152\u0160\u0178\u017D\u0131\u0142\u0153\u0161\u017E\u009F\u20AC";

    /// <summary>What Windows-1252 has at 0x80 to 0x9F.</summary>
    private const string WindowsSigns = "\u20AC\u0081\u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152\u008D\u017D\u008F\u0090\u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153\u009D\u017E\u0178";

    /// <summary>Decodes a text string: UTF-16 or UTF-8 with a byte order mark, otherwise <c>PDFDocEncoding</c>.</summary>
    /// <param name="bytes">The bytes of the string.</param>
    /// <returns>The text.</returns>
    public static string Decode(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xFE, 0xFF, ..] => Encoding.BigEndianUnicode.GetString(bytes[2..]),
        [0xFF, 0xFE, ..] => Encoding.Unicode.GetString(bytes[2..]),
        [0xEF, 0xBB, 0xBF, ..] => Encoding.UTF8.GetString(bytes[3..]),
        _ => DecodeSingleBytes(bytes, windows: false),
    };

    /// <summary>
    /// Returns everything a string may mean: writers that do not follow the standard store UTF-8 or UTF-16 without a byte order
    /// mark, or the code page of Windows, and other programs guess what was meant.
    /// </summary>
    /// <param name="bytes">The bytes of the string.</param>
    /// <returns>The readings; the one of the standard comes first.</returns>
    public static IReadOnlyList<string> Readings(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var text = Decode(bytes);
        if (bytes is [0xFE, 0xFF, ..] or [0xFF, 0xFE, ..] or [0xEF, 0xBB, 0xBF, ..])
        {
            return [text];
        }

        var span = bytes.AsSpan();
        if (span.IndexOfAnyInRange((byte)0x80, (byte)0xFF) < 0 && !span.Contains((byte)0))
        {
            return [text];
        }

        var readings = new List<string> { text };
        if (span.Contains((byte)0) && bytes.Length % 2 == 0)
        {
            readings.Add(Encoding.BigEndianUnicode.GetString(bytes));
            readings.Add(Encoding.Unicode.GetString(bytes));
        }

        if (span.IndexOfAnyInRange((byte)0x80, (byte)0x9F) >= 0)
        {
            readings.Add(DecodeSingleBytes(bytes, windows: true));
        }

        try
        {
            readings.Add(s_strictUtf8.GetString(bytes));
        }
        catch (DecoderFallbackException)
        {
            // Not UTF-8.
        }

        return readings;
    }

    /// <summary>Encodes a text string: one byte for each character when that has the same meaning everywhere, otherwise UTF-16BE.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The bytes.</returns>
    public static byte[] Encode(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.All(c => c is (>= ' ' and < '\u007F') or '\t' or '\r' or '\n' or (> '\u00A0' and <= '\u00FF' and not '\u00AD')) && !text.StartsWith("\u00FE\u00FF", StringComparison.Ordinal)
            && !text.StartsWith("\u00FF\u00FE", StringComparison.Ordinal) && !text.StartsWith("\u00EF\u00BB\u00BF", StringComparison.Ordinal))
        {
            return Encoding.Latin1.GetBytes(text);
        }

        var bytes = new byte[2 + Encoding.BigEndianUnicode.GetByteCount(text)];
        bytes[0] = 0xFE;
        bytes[1] = 0xFF;
        Encoding.BigEndianUnicode.GetBytes(text, 0, text.Length, bytes, 2);
        return bytes;
    }

    private static readonly UTF8Encoding s_strictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    private static string DecodeSingleBytes(ReadOnlySpan<byte> bytes, bool windows)
    {
        var chars = new char[bytes.Length];
        for (var i = 0; i < bytes.Length; i++)
        {
            var b = bytes[i];
            chars[i] = b switch
            {
                >= 0x18 and <= 0x1F when !windows => PdfAccents[b - 0x18],
                >= 0x80 and <= 0xA0 when !windows => PdfSigns[b - 0x80],
                >= 0x80 and <= 0x9F => WindowsSigns[b - 0x80],
                _ => (char)b,
            };
        }

        return new string(chars);
    }
}
