using System.Text;

namespace PreviewClone.Pdf.Interop;

/// <summary>String helpers for PDFium's NUL-terminated UTF-8 / UTF-16LE conventions.</summary>
internal static unsafe class NativeText
{
    /// <summary>A two-call PDFium getter: returns the required size (bytes) and fills the buffer when it is large enough.</summary>
    /// <param name="buffer">The output buffer, or null to query the size.</param>
    /// <param name="length">The buffer length in bytes.</param>
    /// <returns>The required length in bytes.</returns>
    public delegate uint BufferGetter(void* buffer, uint length);

    /// <summary>Encodes a string as NUL-terminated UTF-8.</summary>
    /// <param name="value">The string.</param>
    /// <returns>The bytes, including the terminator.</returns>
    public static byte[] Utf8Z(string value)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }

    /// <summary>Reads a UTF-16LE string through a two-call getter, dropping the terminator.</summary>
    /// <param name="getter">The getter.</param>
    /// <returns>The string (empty when absent).</returns>
    public static string ReadUtf16(BufferGetter getter)
    {
        var required = getter(null, 0);
        if (required <= 2 || required > int.MaxValue)
        {
            return string.Empty;
        }

        var bytes = new byte[required];
        fixed (byte* p = bytes)
        {
            var written = getter(p, required);
            if (written == 0 || written > required)
            {
                return string.Empty;
            }

            return DecodeUtf16Z(bytes.AsSpan(0, (int)written));
        }
    }

    /// <summary>Reads a NUL-terminated 7-bit/UTF-8 byte string through a two-call getter.</summary>
    /// <param name="getter">The getter.</param>
    /// <returns>The string (empty when absent).</returns>
    public static string ReadUtf8(BufferGetter getter)
    {
        var required = getter(null, 0);
        if (required <= 1 || required > int.MaxValue)
        {
            return string.Empty;
        }

        var bytes = new byte[required];
        fixed (byte* p = bytes)
        {
            var written = getter(p, required);
            if (written == 0 || written > required)
            {
                return string.Empty;
            }

            var span = bytes.AsSpan(0, (int)written);
            var nul = span.IndexOf((byte)0);
            return Encoding.UTF8.GetString(nul >= 0 ? span[..nul] : span);
        }
    }

    /// <summary>Decodes UTF-16LE bytes up to the first NUL character.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The string.</returns>
    public static string DecodeUtf16Z(ReadOnlySpan<byte> bytes)
    {
        var text = Encoding.Unicode.GetString(bytes[..(bytes.Length & ~1)]);
        var nul = text.IndexOf('\0', StringComparison.Ordinal);
        return nul >= 0 ? text[..nul] : text;
    }
}
