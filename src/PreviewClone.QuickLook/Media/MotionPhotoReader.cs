using System.Buffers.Binary;

namespace PreviewClone.QuickLook.Media;

/// <summary>The short video that belongs to a photo.</summary>
/// <param name="Path">The file with the video: the photo itself, or a file next to it.</param>
/// <param name="Offset">Where it begins.</param>
/// <param name="Length">How long it is in bytes.</param>
public sealed record MotionClip(string Path, long Offset, long Length)
{
    /// <summary>Reads the video.</summary>
    /// <param name="ct">Cancels it.</param>
    /// <returns>An MP4 or MOV file.</returns>
    public async Task<byte[]> ReadAsync(CancellationToken ct)
    {
        await using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 65536, useAsync: true);
        var data = new byte[Length];
        stream.Position = Offset;
        await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
        return data;
    }
}

/// <summary>
/// Finds the moving part of Live Photos and Motion Photos. Phones store it in three ways: as a video behind the picture in the same
/// file (Google, Samsung, Xiaomi), in a part of its own of a HEIC file, or as a MOV file with the same name (iPhone).
/// </summary>
public static class MotionPhotoReader
{
    private const long LargestClip = 100 * 1024 * 1024;

    /// <summary>Looks for the video of a photo.</summary>
    /// <param name="path">The photo.</param>
    /// <returns>The video, or <see langword="null"/>: most photos have none.</returns>
    public static MotionClip? Find(string path)
    {
        var extension = Path.GetExtension(path).ToUpperInvariant();
        if (extension is not (".JPG" or ".JPEG" or ".HEIC" or ".HEIF"))
        {
            return null;
        }

        try
        {
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if ((extension is ".JPG" or ".JPEG" ? FindBehindJpeg(stream) : FindInHeic(stream)) is { } inside)
                {
                    return new MotionClip(path, inside.Offset, inside.Length);
                }
            }

            foreach (var video in (string[])[".MOV", ".mov"])
            {
                var beside = new FileInfo(Path.ChangeExtension(path, video));

                // The clip of a Live Photo has 3 seconds. A long film that happens to have the same name is none.
                if (beside is { Exists: true, Length: > 0 and < 25 * 1024 * 1024 })
                {
                    return new MotionClip(beside.FullName, 0, beside.Length);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            // It stays a photo.
        }

        return null;
    }

    private static (long Offset, long Length)? FindBehindJpeg(FileStream stream)
    {
        // Only files that say so, or that go on behind the end of the picture, are searched.
        var head = new byte[(int)Math.Min(stream.Length, 256 * 1024)];
        stream.ReadExactly(head);
        if (head.Length < 4 || head[0] != 0xFF || head[1] != 0xD8)
        {
            return null;
        }

        var says = head.AsSpan().IndexOf("MotionPhoto"u8) >= 0 || head.AsSpan().IndexOf("MicroVideo"u8) >= 0;
        if (!says)
        {
            // Older Samsung phones write their notes only at the very end.
            var tail = new byte[(int)Math.Min(stream.Length, 4096)];
            stream.Position = stream.Length - tail.Length;
            stream.ReadExactly(tail);
            if (tail.AsSpan().IndexOf("MotionPhoto_Data"u8) < 0 && tail.AsSpan().IndexOf("SEFT"u8) < 0)
            {
                return null;
            }
        }

        return FindMp4(stream, 0);
    }

    private static (long Offset, long Length)? FindInHeic(FileStream stream)
    {
        // Behind the parts of the picture there is one with the video.
        long position = 0;
        var header = new byte[16];
        for (var count = 0; position + 8 <= stream.Length && count < 100; count++)
        {
            stream.Position = position;
            var read = stream.ReadAtLeast(header, 16, throwOnEndOfStream: false);
            if (read < 8)
            {
                break;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var start = 8;
            if (size == 1 && read == 16)
            {
                size = BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8));
                start = 16;
            }
            else if (size == 0)
            {
                size = stream.Length - position;
            }

            if (size < start || position + size > stream.Length)
            {
                break;
            }

            if (header.AsSpan(4, 4).SequenceEqual("mpvd"u8))
            {
                return FindMp4(stream, position + start) is { } clip && clip.Offset < position + size ? (clip.Offset, Math.Min(clip.Length, position + size - clip.Offset)) : null;
            }

            position += size;
        }

        return null;
    }

    /// <summary>Finds an MP4 file inside another file.</summary>
    private static (long Offset, long Length)? FindMp4(FileStream stream, long from)
    {
        var buffer = new byte[1024 * 1024];
        var kept = 0;
        for (var position = from; position < stream.Length;)
        {
            stream.Position = position + kept;
            var count = kept + stream.ReadAtLeast(buffer.AsSpan(kept), buffer.Length - kept, throwOnEndOfStream: false);
            for (var i = 0; i + 12 <= count;)
            {
                var found = buffer.AsSpan(i, count - i).IndexOf("ftyp"u8);
                if (found < 0)
                {
                    break;
                }

                i += found;
                if (i >= 4 && i + 8 <= count && BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(i - 4)) is >= 12 and <= 256 && IsVideoBrand(buffer.AsSpan(i + 4, 4)))
                {
                    var offset = position + i - 4;
                    var length = Measure(stream, offset);
                    return length is > 1000 and <= LargestClip ? (offset, length) : null;
                }

                i += 4;
            }

            if (count < buffer.Length)
            {
                break;
            }

            // A mark can lie across two blocks.
            position += count - 16;
            buffer.AsSpan(count - 16, 16).CopyTo(buffer);
            kept = 16;
        }

        return null;

        static bool IsVideoBrand(ReadOnlySpan<byte> brand) => brand.SequenceEqual("mp42"u8) || brand.SequenceEqual("mp41"u8) || brand.SequenceEqual("isom"u8) || brand.SequenceEqual("iso2"u8) || brand.SequenceEqual("iso4"u8) || brand.SequenceEqual("avc1"u8) || brand.SequenceEqual("qt  "u8) || brand.SequenceEqual("MSNV"u8);
    }

    /// <summary>Adds up the parts of an MP4 file; what follows them does not belong to it.</summary>
    private static long Measure(FileStream stream, long offset)
    {
        var position = offset;
        var header = new byte[16];
        while (position + 8 <= stream.Length)
        {
            stream.Position = position;
            var read = stream.ReadAtLeast(header, 16, throwOnEndOfStream: false);
            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            size = size == 1 && read == 16 ? BinaryPrimitives.ReadInt64BigEndian(header.AsSpan(8)) : size;
            if (read < 8 || size < 8 || position + size > stream.Length || !header.AsSpan(4, 4).ToArray().All(b => b is >= 0x20 and < 0x7F))
            {
                break;
            }

            position += size;
        }

        return position - offset;
    }
}
