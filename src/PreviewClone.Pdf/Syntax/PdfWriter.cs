using System.Text;

namespace PreviewClone.Pdf.Syntax;

/// <summary>Serializes <see cref="PdfObject"/> values in PDF syntax (ISO 32000-1 §7.3).</summary>
internal static class PdfWriter
{
    /// <summary>Writes a direct object. References are mapped through <paramref name="mapReference"/>.</summary>
    /// <param name="output">The destination.</param>
    /// <param name="value">The object.</param>
    /// <param name="mapReference">Maps a reference to its output number and generation, or null when the target is gone.</param>
    public static void Write(Stream output, PdfObject value, Func<PdfReference, (int Number, int Generation)?> mapReference)
    {
        switch (value)
        {
            case PdfNull:
                WriteAscii(output, "null");
                break;
            case PdfBoolean b:
                WriteAscii(output, b.Value ? "true" : "false");
                break;
            case PdfNumber n:
                WriteAscii(output, PdfNumber.Format(n.Value));
                break;
            case PdfName name:
                WriteName(output, name.Value);
                break;
            case PdfString s:
                WriteString(output, s.Bytes);
                break;
            case PdfReference reference:
                if (mapReference(reference) is { } mapped)
                {
                    WriteAscii(output, $"{mapped.Number} {mapped.Generation} R");
                }
                else
                {
                    WriteAscii(output, "null");
                }

                break;
            case PdfArray array:
                output.WriteByte((byte)'[');
                for (var i = 0; i < array.Count; i++)
                {
                    if (i > 0)
                    {
                        output.WriteByte((byte)' ');
                    }

                    Write(output, array[i], mapReference);
                }

                output.WriteByte((byte)']');
                break;
            case PdfDictionary dictionary:
                WriteDictionary(output, dictionary, mapReference, null);
                break;
            case PdfStream stream:
                WriteDictionary(output, stream.Dictionary, mapReference, stream.RawData.Length);
                WriteAscii(output, "\nstream\n");
                output.Write(stream.RawData);
                WriteAscii(output, "\nendstream");
                break;
            case PdfKeyword keyword:
                WriteAscii(output, keyword.Text);
                break;
            default:
                WriteAscii(output, "null");
                break;
        }
    }

    /// <summary>Writes ASCII text.</summary>
    /// <param name="output">The destination.</param>
    /// <param name="text">The text.</param>
    public static void WriteAscii(Stream output, string text)
    {
        Span<byte> buffer = text.Length <= 256 ? stackalloc byte[text.Length] : new byte[text.Length];
        Encoding.Latin1.GetBytes(text, buffer);
        output.Write(buffer);
    }

    private static void WriteDictionary(Stream output, PdfDictionary dictionary, Func<PdfReference, (int Number, int Generation)?> mapReference, int? streamLength)
    {
        WriteAscii(output, "<<");
        foreach (var (key, value) in dictionary.Entries)
        {
            if (streamLength is not null && key == "Length")
            {
                continue;
            }

            WriteName(output, key);
            output.WriteByte((byte)' ');
            Write(output, value, mapReference);
        }

        if (streamLength is { } length)
        {
            WriteAscii(output, $"/Length {length}");
        }

        WriteAscii(output, ">>");
    }

    private static void WriteName(Stream output, string name)
    {
        output.WriteByte((byte)'/');
        foreach (var c in name)
        {
            var b = c <= 0xFF ? (byte)c : (byte)'?';
            if (b < 0x21 || b > 0x7E || b == '#' || PdfLexer.IsDelimiter(b))
            {
                WriteAscii(output, $"#{b:X2}");
            }
            else
            {
                output.WriteByte(b);
            }
        }
    }

    private static void WriteString(Stream output, byte[] bytes)
    {
        var printable = true;
        foreach (var b in bytes)
        {
            if (b < 0x20 || b > 0x7E)
            {
                printable = false;
                break;
            }
        }

        if (printable)
        {
            output.WriteByte((byte)'(');
            foreach (var b in bytes)
            {
                if (b is (byte)'(' or (byte)')' or (byte)'\\')
                {
                    output.WriteByte((byte)'\\');
                }

                output.WriteByte(b);
            }

            output.WriteByte((byte)')');
            return;
        }

        output.WriteByte((byte)'<');
        Span<byte> pair = stackalloc byte[2];
        foreach (var b in bytes)
        {
            pair[0] = Hex(b >> 4);
            pair[1] = Hex(b & 0xF);
            output.Write(pair);
        }

        output.WriteByte((byte)'>');

        static byte Hex(int v) => (byte)(v < 10 ? '0' + v : 'A' + v - 10);
    }
}
