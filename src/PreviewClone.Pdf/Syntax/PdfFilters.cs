using System.IO.Compression;

namespace PreviewClone.Pdf.Syntax;

/// <summary>
/// Decodes the stream filters the sanitizer and the raw inspector need: FlateDecode (with PNG/TIFF predictors),
/// ASCIIHexDecode, ASCII85Decode and RunLengthDecode. Image codecs (DCT, JPX, JBIG2, CCITT) are not decoded.
/// </summary>
internal static class PdfFilters
{
    /// <summary>The largest decoded size accepted (guards against decompression bombs).</summary>
    public const int MaxDecodedBytes = 512 * 1024 * 1024;

    /// <summary>The most filters of one stream that are applied (sound files use one or two).</summary>
    private const int MaxFilters = 16;

    /// <summary>Decodes a stream's data through its filter chain.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="resolve">Resolves indirect references in the dictionary (may be null).</param>
    /// <param name="budget">The budget the decoded data is taken from; it also carries the token that stops decoding (may be null).</param>
    /// <param name="maxBytes">The most bytes any filter may return.</param>
    /// <returns>
    /// The decoded bytes, or <see langword="null"/> when a filter is unsupported, the data is corrupt, or it becomes larger
    /// than <paramref name="maxBytes"/>.
    /// </returns>
    /// <exception cref="NotSupportedException">The budget is used up.</exception>
    public static byte[]? Decode(PdfStream stream, Func<PdfObject?, PdfObject?>? resolve = null, PdfWorkBudget? budget = null, int maxBytes = MaxDecodedBytes)
        => Decode(stream, resolve, new Output(maxBytes, IsPrefix: false, budget));

    /// <summary>Decodes only the beginning of a stream, whatever size the rest has.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="resolve">Resolves indirect references in the dictionary (may be null).</param>
    /// <param name="count">The number of decoded bytes wanted.</param>
    /// <returns>At least <paramref name="count"/> bytes when the stream has them, or <see langword="null"/> as <see cref="Decode(PdfStream, Func{PdfObject?, PdfObject?}?, PdfWorkBudget?, int)"/>.</returns>
    public static byte[]? DecodeStart(PdfStream stream, Func<PdfObject?, PdfObject?>? resolve, int count)
        => Decode(stream, resolve, new Output(Math.Max(count, 1 << 16), IsPrefix: true, null));

    private static byte[]? Decode(PdfStream stream, Func<PdfObject?, PdfObject?>? resolve, Output output)
    {
        resolve ??= o => o;
        if (Normalize(resolve(stream.Dictionary["Filter"]), resolve) is not { } filters
            || Normalize(resolve(stream.Dictionary["DecodeParms"] ?? stream.Dictionary["DP"]), resolve) is not { } parms)
        {
            return null;
        }

        var data = stream.RawData;
        output.Budget?.SpendBytes(data.Length);
        for (var i = 0; i < filters.Count; i++)
        {
            if (filters[i] is not PdfName name)
            {
                return null;
            }

            var parameters = i < parms.Count ? resolve(parms[i]) as PdfDictionary : null;
            var decoded = DecodeOne(name.Value, data, parameters, resolve, output);
            if (decoded is null)
            {
                return null;
            }

            data = decoded;
        }

        return data;
    }

    /// <summary>Returns whether every filter of a stream can be decoded here.</summary>
    /// <param name="stream">The stream.</param>
    /// <param name="resolve">Resolves indirect references.</param>
    /// <returns>Whether the stream is decodable.</returns>
    public static bool CanDecode(PdfStream stream, Func<PdfObject?, PdfObject?>? resolve = null)
    {
        resolve ??= o => o;
        if (Normalize(resolve(stream.Dictionary["Filter"]), resolve) is not { } filters)
        {
            return false;
        }

        foreach (var filter in filters)
        {
            if (filter is not PdfName { Value: "FlateDecode" or "Fl" or "ASCIIHexDecode" or "AHx" or "ASCII85Decode" or "A85" or "RunLengthDecode" or "RL" or "Crypt" })
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Inflates zlib (or raw deflate) data.</summary>
    /// <param name="data">The compressed data.</param>
    /// <returns>The inflated bytes, or <see langword="null"/> when the data is not deflate data.</returns>
    public static byte[]? Inflate(byte[] data) => Inflate(data, new Output(MaxDecodedBytes, IsPrefix: false, null));

    private static byte[]? Inflate(byte[] data, Output limit)
    {
        if (data.Length == 0)
        {
            return [];
        }

        var hasZlibHeader = data.Length >= 2 && (data[0] & 0x0F) == 8 && ((data[0] << 8) | data[1]) % 31 == 0;
        var result = TryInflate(data, hasZlibHeader ? 2 : 0, limit);
        if (result is null && hasZlibHeader)
        {
            result = TryInflate(data, 0, limit);
        }

        return result;
    }

    private static byte[]? TryInflate(byte[] data, int offset, Output limit)
    {
        try
        {
            using var input = new MemoryStream(data, offset, data.Length - offset, writable: false);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            using var output = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            var total = 0L;
            try
            {
                while ((read = deflate.Read(buffer, 0, buffer.Length)) > 0)
                {
                    total += read;
                    limit.Budget?.SpendBytes(read);
                    if (total > limit.MaxBytes && !limit.IsPrefix)
                    {
                        return null;
                    }

                    output.Write(buffer, 0, read);
                    if (total > limit.MaxBytes)
                    {
                        break; // Enough of the beginning.
                    }
                }
            }
            catch (InvalidDataException) when (output.Length > 0)
            {
                // Truncated or trailing garbage after a valid prefix (common in real files): keep what was inflated.
            }

            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static List<PdfObject>? Normalize(PdfObject? value, Func<PdfObject?, PdfObject?> resolve) => value switch
    {
        null or PdfNull => [],
        PdfArray { Count: > MaxFilters } => null,
        PdfArray array => array.Items.Select(item => resolve(item) ?? PdfNull.Instance).ToList(),
        _ => [value],
    };

    private static byte[]? DecodeOne(string name, byte[] data, PdfDictionary? parameters, Func<PdfObject?, PdfObject?> resolve, Output limit)
    {
        switch (name)
        {
            case "FlateDecode" or "Fl":
                var inflated = Inflate(data, limit);
                return inflated is null ? null : ApplyPredictor(inflated, parameters, resolve);
            case "ASCIIHexDecode" or "AHx":
                return DecodeAsciiHex(data);
            case "ASCII85Decode" or "A85":
                return DecodeAscii85(data, limit);
            case "RunLengthDecode" or "RL":
                return DecodeRunLength(data, limit);
            case "Crypt":
                // Decryption happens when the file is read (PdfStandardSecurity); the filter itself changes nothing.
                return data;
            default:
                return null;
        }
    }

    private static int GetInt(PdfDictionary? parameters, string key, int fallback, Func<PdfObject?, PdfObject?> resolve)
        => parameters is not null && resolve(parameters[key]) is PdfNumber n ? (int)n.AsLong : fallback;

    private static byte[]? ApplyPredictor(byte[] data, PdfDictionary? parameters, Func<PdfObject?, PdfObject?> resolve)
    {
        var predictor = GetInt(parameters, "Predictor", 1, resolve);
        if (predictor <= 1)
        {
            return data;
        }

        var colors = Math.Max(1, GetInt(parameters, "Colors", 1, resolve));
        var bits = Math.Max(1, GetInt(parameters, "BitsPerComponent", 8, resolve));
        var columns = Math.Max(1, GetInt(parameters, "Columns", 1, resolve));

        // A row that is longer than the data is one incomplete row, however long it claims to be.
        var bytesPerPixel = Limit((decimal)colors * bits);
        var rowBytes = Limit((decimal)colors * bits * columns);
        if (predictor == 2)
        {
            // TIFF predictor 2 (8-bit components only).
            if (bits != 8)
            {
                return null;
            }

            var output = (byte[])data.Clone();
            for (var row = 0; row + rowBytes <= output.Length; row += rowBytes)
            {
                for (var i = bytesPerPixel; i < rowBytes; i++)
                {
                    output[row + i] = (byte)(output[row + i] + output[row + i - bytesPerPixel]);
                }
            }

            return output;
        }

        // PNG predictors (10-15): every row starts with its own filter-type byte.
        var result = new MemoryStream(data.Length);
        var previous = new byte[rowBytes];
        var current = new byte[rowBytes];
        for (var offset = 0; offset < data.Length; offset += rowBytes + 1)
        {
            var type = data[offset];
            var count = Math.Min(rowBytes, data.Length - offset - 1);
            if (count <= 0)
            {
                break;
            }

            Array.Clear(current);
            Array.Copy(data, offset + 1, current, 0, count);
            for (var i = 0; i < rowBytes; i++)
            {
                var left = i >= bytesPerPixel ? current[i - bytesPerPixel] : 0;
                var up = previous[i];
                var upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
                current[i] = type switch
                {
                    0 => current[i],
                    1 => (byte)(current[i] + left),
                    2 => (byte)(current[i] + up),
                    3 => (byte)(current[i] + ((left + up) >> 1)),
                    4 => (byte)(current[i] + Paeth(left, up, upLeft)),
                    _ => current[i],
                };
            }

            result.Write(current, 0, count);
            (previous, current) = (current, previous);
        }

        return result.ToArray();

        int Limit(decimal bitCount) => (int)Math.Clamp((bitCount + 7) / 8, 1, Math.Max(1, data.Length));
    }

    private static int Paeth(int a, int b, int c)
    {
        var p = a + b - c;
        var pa = Math.Abs(p - a);
        var pb = Math.Abs(p - b);
        var pc = Math.Abs(p - c);
        return pa <= pb && pa <= pc ? a : pb <= pc ? b : c;
    }

    private static byte[] DecodeAsciiHex(byte[] data)
    {
        var output = new List<byte>(data.Length / 2);
        var high = -1;
        foreach (var c in data)
        {
            if (c == '>')
            {
                break;
            }

            if (!PdfLexer.IsHex(c))
            {
                continue;
            }

            if (high < 0)
            {
                high = PdfLexer.HexValue(c);
            }
            else
            {
                output.Add((byte)((high << 4) | PdfLexer.HexValue(c)));
                high = -1;
            }
        }

        if (high >= 0)
        {
            output.Add((byte)(high << 4));
        }

        return output.ToArray();
    }

    private static byte[]? DecodeAscii85(byte[] data, Output limit)
    {
        var output = new List<byte>(data.Length);
        Span<int> group = stackalloc int[5];
        var count = 0;
        for (var i = 0; i < data.Length; i++)
        {
            var c = data[i];
            if (c == '~')
            {
                break;
            }

            if (PdfLexer.IsWhite(c))
            {
                continue;
            }

            if (c == 'z' && count == 0)
            {
                if (output.Count > limit.MaxBytes)
                {
                    return limit.IsPrefix ? output.ToArray() : null;
                }

                output.AddRange([0, 0, 0, 0]);
                continue;
            }

            if (c < '!' || c > 'u')
            {
                continue;
            }

            group[count++] = c - '!';
            if (count == 5)
            {
                Flush(output, group, 5);
                count = 0;
            }
        }

        if (count > 1)
        {
            for (var i = count; i < 5; i++)
            {
                group[i] = 84;
            }

            Flush(output, group, count);
        }

        return output.ToArray();

        static void Flush(List<byte> output, Span<int> group, int count)
        {
            long value = 0;
            for (var i = 0; i < 5; i++)
            {
                value = (value * 85) + group[i];
            }

            for (var i = 0; i < count - 1; i++)
            {
                output.Add((byte)(value >> (24 - (8 * i))));
            }
        }
    }

    private static byte[]? DecodeRunLength(byte[] data, Output limit)
    {
        var output = new List<byte>(data.Length);
        var i = 0;
        while (i < data.Length)
        {
            var length = data[i++];
            if (length == 128)
            {
                break;
            }

            if (output.Count > limit.MaxBytes)
            {
                return limit.IsPrefix ? output.ToArray() : null;
            }

            if (length < 128)
            {
                var n = Math.Min(length + 1, data.Length - i);
                for (var k = 0; k < n; k++)
                {
                    output.Add(data[i + k]);
                }

                i += n;
            }
            else if (i < data.Length)
            {
                var b = data[i++];
                for (var k = 0; k < 257 - length; k++)
                {
                    output.Add(b);
                }
            }
        }

        return output.ToArray();
    }

    /// <summary>What a filter may return.</summary>
    /// <param name="MaxBytes">The most bytes.</param>
    /// <param name="IsPrefix">Whether more data is cut off (only the beginning is wanted) instead of being an error.</param>
    /// <param name="Budget">The budget of the operation, or <see langword="null"/>.</param>
    private readonly record struct Output(int MaxBytes, bool IsPrefix, PdfWorkBudget? Budget);
}
