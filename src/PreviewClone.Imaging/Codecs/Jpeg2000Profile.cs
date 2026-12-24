using System.Buffers.Binary;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// Puts an ICC profile into a JPEG 2000 file: the encoder describes the colours of every picture as sRGB. The profile replaces that
/// description in the header (ISO/IEC 15444-1, I.5.3.3, method 2); the picture itself is copied as it is.
/// </summary>
internal static class Jpeg2000Profile
{
    private const int BoxHeader = 8;

    /// <summary>Writes a file with the profile.</summary>
    /// <param name="file">The JP2 file.</param>
    /// <param name="icc">The profile.</param>
    /// <param name="output">Receives the file; unchanged when it has no header to put the profile into.</param>
    public static void Write(ReadOnlySpan<byte> file, ReadOnlySpan<byte> icc, Stream output)
    {
        ArgumentNullException.ThrowIfNull(output);
        var header = Find(file, "jp2h"u8);
        var color = header is var (at, end) ? Find(file[..end], "colr"u8, at + BoxHeader) : null;
        if (color is not var (from, to))
        {
            output.Write(file);
            return;
        }

        Span<byte> number = stackalloc byte[4];
        var box = BoxHeader + 3 + icc.Length;
        output.Write(file[..header!.Value.Start]);
        BinaryPrimitives.WriteInt32BigEndian(number, header.Value.End - header.Value.Start - (to - from) + box);
        output.Write(number);
        output.Write(file[(header.Value.Start + 4)..from]);
        BinaryPrimitives.WriteInt32BigEndian(number, box);
        output.Write(number);
        output.Write("colr\x02\0\0"u8);
        output.Write(icc);
        output.Write(file[to..]);
    }

    /// <summary>Returns where the first box of a type starts and ends, or <see langword="null"/>. Boxes with 64-bit lengths only follow the header.</summary>
    private static (int Start, int End)? Find(ReadOnlySpan<byte> file, ReadOnlySpan<byte> type, int start = 0)
    {
        for (var at = start; at + BoxHeader <= file.Length;)
        {
            var size = BinaryPrimitives.ReadUInt32BigEndian(file[at..]);
            if (size < BoxHeader || size > file.Length - at)
            {
                return null;
            }

            if (file.Slice(at + 4, 4).SequenceEqual(type))
            {
                return (at, at + (int)size);
            }

            at += (int)size;
        }

        return null;
    }
}
