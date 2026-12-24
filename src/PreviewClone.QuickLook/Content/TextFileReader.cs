using System.Text;
using System.Text.Unicode;

namespace PreviewClone.QuickLook.Content;

/// <summary>The lines of a text file.</summary>
/// <param name="Lines">The lines, without their ends.</param>
/// <param name="Encoding">The name of the encoding.</param>
/// <param name="IsCut">Whether the file goes on, but is too long for a preview.</param>
public sealed record TextFile(IReadOnlyList<string> Lines, string Encoding, bool IsCut)
{
    // One endless line (minified files) would make every step of the display slow; it goes on in the next line.
    private const int LongestLine = 10_000;

    /// <summary>Divides very long lines, for the display. What reads the text needs the lines as they are.</summary>
    /// <returns>The text with short lines.</returns>
    public TextFile WithShortLines()
    {
        if (Lines.All(l => l.Length <= LongestLine))
        {
            return this;
        }

        var lines = new List<string>();
        foreach (var line in Lines)
        {
            var start = 0;
            while (line.Length - start > LongestLine)
            {
                var end = start + (char.IsHighSurrogate(line[start + LongestLine - 1]) ? LongestLine - 1 : LongestLine);
                lines.Add(line[start..end]);
                start = end;
            }

            lines.Add(start == 0 ? line : line[start..]);
        }

        return this with { Lines = lines };
    }
}

/// <summary>Reads text files in any usual encoding.</summary>
public static class TextFileReader
{
    /// <summary>How much of a file is read.</summary>
    public const int MaximumBytes = 32 * 1024 * 1024;

    static TextFileReader() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    /// <summary>Reads a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <param name="maximumBytes">How much to read.</param>
    /// <returns>The text, or <see langword="null"/> when the file is not text.</returns>
    public static async Task<TextFile?> ReadAsync(string path, CancellationToken ct, int maximumBytes = MaximumBytes)
    {
        ArgumentNullException.ThrowIfNull(path);
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = (int)Math.Min(maximumBytes, stream.Length);
        var data = new byte[length];
        var read = await stream.ReadAtLeastAsync(data, length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return await Task.Run(() => Decode(data.AsSpan(0, read), stream.Length > read, ct), ct).ConfigureAwait(false);
    }

    /// <summary>Turns bytes into lines.</summary>
    /// <param name="data">The bytes.</param>
    /// <param name="isCut">Whether more follow.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The text, or <see langword="null"/> when it is none.</returns>
    public static TextFile? Decode(ReadOnlySpan<byte> data, bool isCut = false, CancellationToken ct = default)
    {
        var (encoding, skip) = Detect(data, isCut);
        if (encoding is null)
        {
            return null;
        }

        var text = encoding.GetString(data[skip..]);
        var lines = new List<string>();
        var start = 0;
        while (start <= text.Length)
        {
            if ((lines.Count & 0xFFF) == 0)
            {
                ct.ThrowIfCancellationRequested();
            }

            var rest = text.AsSpan(start);
            var end = rest.IndexOfAny('\r', '\n');
            lines.Add((end < 0 ? rest : rest[..end]).ToString());
            if (end < 0)
            {
                break;
            }

            start += end + (rest[end] == '\r' && end + 1 < rest.Length && rest[end + 1] == '\n' ? 2 : 1);
        }

        if (lines.Count > 1 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1); // the end of the last line is no line of its own
        }

        return new TextFile(lines, encoding.WebName, isCut);
    }

    private static (Encoding? Encoding, int Skip) Detect(ReadOnlySpan<byte> data, bool isCut)
    {
        if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
        {
            return (Encoding.UTF8, 3);
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE, 0, 0]))
        {
            return (Encoding.UTF32, 4);
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
        {
            return (Encoding.Unicode, 2);
        }

        if (data.StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
        {
            return (Encoding.BigEndianUnicode, 2);
        }

        var sample = data[..Math.Min(data.Length, 64 * 1024)];
        if (sample.Contains((byte)0))
        {
            // Zeros are in no text, except in UTF-16 without a mark: there every second byte of Latin text is one.
            int even = 0, odd = 0;
            for (var i = 0; i < sample.Length; i++)
            {
                if (sample[i] == 0)
                {
                    _ = (i & 1) == 0 ? even++ : odd++;
                }
            }

            var pairs = Math.Max(1, sample.Length / 2);
            return odd > pairs * 0.6 && even < pairs * 0.05 ? (Encoding.Unicode, 0) : even > pairs * 0.6 && odd < pairs * 0.05 ? (Encoding.BigEndianUnicode, 0) : (null, 0);
        }

        var controls = 0;
        foreach (var b in sample)
        {
            if (b < 32 && b is not (9 or 10 or 12 or 13 or 27))
            {
                controls++;
            }
        }

        if (controls > sample.Length / 50)
        {
            return (null, 0);
        }

        // A character can be cut in two at the end of what was read: it is left out from its first byte on.
        var whole = data;
        for (var i = 1; isCut && i <= Math.Min(4, data.Length) && data[^i] >= 0x80; i++)
        {
            if (data[^i] >= 0xC0)
            {
                whole = data[..^i];
                break;
            }
        }

        return (Utf8.IsValid(whole) ? Encoding.UTF8 : Encoding.GetEncoding(0), 0);
    }
}
