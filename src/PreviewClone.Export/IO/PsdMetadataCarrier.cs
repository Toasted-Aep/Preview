using System.Buffers.Binary;

namespace PreviewClone.Export.IO;

/// <summary>
/// Copies the descriptions of a Photoshop file (IPTC, copyright note and address, camera data, XMP) into one that was just written.
/// They are resources in the middle of the file, whose rest is moved up in place.
/// </summary>
/// <remarks>Guides, paths, slices and the thumbnail belong to the picture before the edit and stay behind.</remarks>
internal static class PsdMetadataCarrier
{
    private const int HeaderLength = 26;
    private const int MaxResources = 64 << 20;
    private const ushort ExifData = 1058;

    /// <summary>IPTC, copyright flag, web address, camera data (two parts) and XMP.</summary>
    private static readonly HashSet<ushort> Descriptions = [1028, 1034, 1035, ExifData, 1059, 1060];

    /// <summary>Copies the descriptions.</summary>
    /// <param name="source">The original file.</param>
    /// <param name="target">The new file, readable and writable.</param>
    public static void Carry(Stream source, Stream target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        if (ReadResources(source) is not var (_, old) || ReadResources(target) is not var (at, own) || SelectDescriptions(old) is not { Length: > 0 } carried)
        {
            return;
        }

        var ids = new HashSet<ushort>();
        foreach (var (id, _, _) in Enumerate(carried))
        {
            ids.Add(id);
        }

        using var merged = new MemoryStream();
        merged.Write(new byte[4]);
        foreach (var (id, start, end) in Enumerate(own))
        {
            if (!ids.Contains(id))
            {
                merged.Write(own.AsSpan(start, end - start));
            }
        }

        merged.Write(carried);
        var section = merged.ToArray();
        BinaryPrimitives.WriteUInt32BigEndian(section, (uint)section.Length - 4);
        Replace(target, at, 4 + own.Length, section);
    }

    /// <summary>Returns the resources of a block that describe the picture, ready to be written.</summary>
    /// <param name="block">The image resource block.</param>
    /// <returns>The resources, or an empty array.</returns>
    public static byte[] SelectDescriptions(ReadOnlySpan<byte> block)
    {
        using var selected = new MemoryStream();
        foreach (var (id, start, end) in Enumerate(block))
        {
            if (Descriptions.Contains(id))
            {
                var resource = block[start..end].ToArray();
                if (id == ExifData)
                {
                    var data = 6 + (((resource[6] + 2) / 2) * 2) + 4;
                    ImageMetadataCarrier.MakeUpToDate(resource.AsSpan(data));
                }

                selected.Write(resource);
            }
        }

        return selected.ToArray();
    }

    private static List<(ushort Id, int Start, int End)> Enumerate(ReadOnlySpan<byte> block)
    {
        var resources = new List<(ushort, int, int)>();
        for (var at = 0; at + 12 <= block.Length && block.Slice(at, 4).SequenceEqual("8BIM"u8);)
        {
            var length = at + 6 + (((block[at + 6] + 2) / 2) * 2); // the name, padded to an even number of bytes with its length
            if (length + 4 > block.Length)
            {
                break;
            }

            var end = length + 4L + BinaryPrimitives.ReadUInt32BigEndian(block[length..]);
            end += end % 2 == at % 2 ? 0 : 1;
            if (end > block.Length)
            {
                break;
            }

            resources.Add((BinaryPrimitives.ReadUInt16BigEndian(block[(at + 4)..]), at, (int)end));
            at = (int)end;
        }

        return resources;
    }

    /// <summary>Returns where the resource section starts (at its length) and its content, or <see langword="null"/>.</summary>
    private static (long At, byte[] Resources)? ReadResources(Stream file)
    {
        var header = new byte[HeaderLength + 4];
        file.Position = 0;
        if (file.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) < header.Length || !header.AsSpan().StartsWith("8BPS"u8))
        {
            return null;
        }

        var at = header.Length + (long)BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(HeaderLength));
        var length = new byte[4];
        if (at + 4 > file.Length)
        {
            return null;
        }

        file.Position = at;
        file.ReadExactly(length);
        var size = BinaryPrimitives.ReadUInt32BigEndian(length);
        if (size > MaxResources || at + 4 + size > file.Length)
        {
            return null;
        }

        var resources = new byte[size];
        file.ReadExactly(resources);
        return (at, resources);
    }

    /// <summary>Replaces a range of a file and moves what follows it.</summary>
    private static void Replace(Stream file, long at, long length, byte[] replacement)
    {
        const int BlockSize = 1 << 20;
        var shift = replacement.Length - length;
        var tail = at + length;
        var oldLength = file.Length;
        var buffer = new byte[BlockSize];
        if (shift > 0)
        {
            file.SetLength(oldLength + shift);
            for (var end = oldLength; end > tail;)
            {
                var count = (int)Math.Min(BlockSize, end - tail);
                end -= count;
                Move(end, count);
            }
        }
        else if (shift < 0)
        {
            for (var start = tail; start < oldLength;)
            {
                var count = (int)Math.Min(BlockSize, oldLength - start);
                Move(start, count);
                start += count;
            }

            file.SetLength(oldLength + shift);
        }

        file.Position = at;
        file.Write(replacement);

        void Move(long from, int count)
        {
            file.Position = from;
            file.ReadExactly(buffer.AsSpan(0, count));
            file.Position = from + shift;
            file.Write(buffer.AsSpan(0, count));
        }
    }
}
