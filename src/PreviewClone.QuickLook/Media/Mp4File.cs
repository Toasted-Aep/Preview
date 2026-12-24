using System.Buffers.Binary;
using System.Text;

namespace PreviewClone.QuickLook.Media;

/// <summary>Reads and changes the parts of MP4 and MOV files that Windows does not give access to: how the picture is turned, and the notes about the recording.</summary>
public static class Mp4File
{
    private const int LargestNotes = 64 * 1024 * 1024;

    /// <summary>Returns how a player turns the picture.</summary>
    /// <param name="path">The file.</param>
    /// <returns>
    /// Degrees to the right, or <see langword="null"/> when this is no MP4 file with video, or the picture is also mirrored or scaled:
    /// turning it would lose that.
    /// </returns>
    public static int? GetRotation(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return FindVideo(stream) is { } track ? track.Rotation : null;
    }

    /// <summary>Turns the picture without touching it: only the note for the player changes, a few bytes in the file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="degrees">The new value, a multiple of 90 degrees to the right.</param>
    /// <returns>Whether the file can be turned.</returns>
    public static bool SetRotation(string path, int degrees)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        if (FindVideo(stream) is not { Rotation: not null } track)
        {
            return false;
        }

        const int One = 0x10000;
        degrees = ((degrees % 360) + 360) % 360;
        var (w, h) = (track.Width, track.Height);
        int[] matrix = degrees switch
        {
            90 => [0, One, 0, -One, 0, 0, h, 0, 0x40000000],
            180 => [-One, 0, 0, 0, -One, 0, w, h, 0x40000000],
            270 => [0, -One, 0, One, 0, 0, 0, w, 0x40000000],
            _ => [One, 0, 0, 0, One, 0, 0, 0, 0x40000000],
        };
        var data = new byte[36];
        for (var i = 0; i < 9; i++)
        {
            BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(i * 4), matrix[i]);
        }

        stream.Position = track.MatrixOffset;
        stream.Write(data);
        stream.Flush(flushToDisk: true);
        return true;
    }

    /// <summary>
    /// Takes the notes over into a file that was made from another one: title, artist, cover, place, camera and the time of the
    /// recording. Windows leaves them out.
    /// </summary>
    /// <param name="source">The original.</param>
    /// <param name="target">The new file.</param>
    /// <returns>Whether it was possible.</returns>
    public static bool CopyNotes(string source, string target)
    {
        byte[] notes;
        byte[]? times;
        using (var from = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            if (Find(from, 0, from.Length, "moov") is not { } moov)
            {
                return false;
            }

            var boxes = Boxes(from, moov.Content, moov.End).Where(b => b.Type is "udta" or "meta").ToArray();
            if (boxes.Sum(b => b.End - b.Offset) > LargestNotes)
            {
                return false;
            }

            notes = [.. boxes.SelectMany(b => Bytes(from, b.Offset, (int)(b.End - b.Offset)))];
            times = Find(from, moov.Content, moov.End, "mvhd") is { } header ? ReadTimes(from, header) : null;
        }

        using var to = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        if (Find(to, 0, to.Length, "moov") is not { } own || own.End != to.Length || own.Content - own.Offset != 8 || own.End - own.Offset + notes.Length > int.MaxValue)
        {
            return false; // sound and pictures behind it would move
        }

        foreach (var box in Boxes(to, own.Content, own.End).Where(b => b.Type is "udta" or "meta").ToArray())
        {
            to.Position = box.Offset + 4;
            to.Write("free"u8);
        }

        if (times is not null && Find(to, own.Content, own.End, "mvhd") is { } ownHeader)
        {
            WriteTimes(to, ownHeader, times);
        }

        to.Position = to.Length;
        to.Write(notes);
        var size = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(size, (uint)(own.End - own.Offset + notes.Length));
        to.Position = own.Offset;
        to.Write(size);
        return true;
    }

    private static (long MatrixOffset, int Width, int Height, int? Rotation)? FindVideo(Stream stream)
    {
        if (Find(stream, 0, stream.Length, "moov") is not { } moov)
        {
            return null;
        }

        foreach (var track in Boxes(stream, moov.Content, moov.End).Where(b => b.Type == "trak"))
        {
            if (Find(stream, track.Content, track.End, "tkhd") is not { } header
                || Find(stream, track.Content, track.End, "mdia") is not { } media
                || Find(stream, media.Content, media.End, "hdlr") is not { } handler
                || Encoding.Latin1.GetString(Bytes(stream, handler.Content + 8, 4)) != "vide")
            {
                continue;
            }

            var matrix = header.Content + (Bytes(stream, header.Content, 1)[0] == 1 ? 52 : 40);
            var data = Bytes(stream, matrix, 44);
            const int One = 0x10000;
            int? rotation = (Number(data, 0), Number(data, 4), Number(data, 12), Number(data, 16)) switch
            {
                (One, 0, 0, One) => 0,
                (0, One, -One, 0) => 90,
                (-One, 0, 0, -One) => 180,
                (0, -One, One, 0) => 270,
                _ => null,
            };
            return (matrix, Number(data, 36), Number(data, 40), rotation);
        }

        return null;

        static int Number(byte[] data, int offset) => BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(offset));
    }

    /// <summary>The time of the recording and of the last change, always as two times 8 bytes.</summary>
    private static byte[] ReadTimes(Stream stream, Box header)
    {
        var isLong = Bytes(stream, header.Content, 1)[0] == 1;
        var data = Bytes(stream, header.Content + 4, isLong ? 16 : 8);
        return isLong ? data : [0, 0, 0, 0, .. data[..4], 0, 0, 0, 0, .. data[4..]];
    }

    private static void WriteTimes(Stream stream, Box header, byte[] times)
    {
        var isLong = Bytes(stream, header.Content, 1)[0] == 1;
        stream.Position = header.Content + 4;
        stream.Write(isLong ? times : [.. times[4..8], .. times[12..16]]);
    }

    private static Box? Find(Stream stream, long start, long end, string type)
    {
        foreach (var box in Boxes(stream, start, end))
        {
            if (box.Type == type)
            {
                return box;
            }
        }

        return null;
    }

    private static IEnumerable<Box> Boxes(Stream stream, long start, long end)
    {
        for (var count = 0; start + 8 <= end && count < 10_000; count++)
        {
            var header = Bytes(stream, start, 8);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var content = start + 8;
            if (size == 1)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(Bytes(stream, start + 8, 8));
                content += 8;
            }
            else if (size == 0)
            {
                size = end - start; // until the end
            }

            if (size < content - start || start + size > end)
            {
                yield break; // damaged, or no MP4 file at all
            }

            yield return new Box(Encoding.Latin1.GetString(header, 4, 4), start, content, start + size);
            start += size;
        }
    }

    private static byte[] Bytes(Stream stream, long offset, int count)
    {
        var data = new byte[count];
        stream.Position = offset;
        return stream.ReadAtLeast(data, count, throwOnEndOfStream: false) == count ? data : throw new InvalidDataException("The file is damaged.");
    }

    private readonly record struct Box(string Type, long Offset, long Content, long End);
}
