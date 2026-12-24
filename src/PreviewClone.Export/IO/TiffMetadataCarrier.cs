using System.Buffers.Binary;

namespace PreviewClone.Export.IO;

/// <summary>
/// Copies what describes a picture (title, author, copyright, camera data, place, XMP, IPTC) from one TIFF file into another that
/// was just written, page by page. The new file is only appended to: the values and a new directory go to its end, and the link
/// to the directory is changed last, so files of any size need no memory of their own.
/// </summary>
/// <remarks>
/// Tags that describe the arrangement of the old file (compression, layers, the position on a map, private tags with offsets into
/// it) stay behind; so does the size in the camera data, which the edit may have changed.
/// </remarks>
internal static class TiffMetadataCarrier
{
    private const int EntrySize = 12;
    private const int MaxPages = 4096;
    private const long MaxCarriedBytes = 64L << 20;
    private const ushort SubfileType = 254;
    private const ushort ImageDescription = 270;
    private const ushort PhotoshopResources = 34377;
    private const ushort ExifDirectory = 34665;
    private const ushort GpsDirectory = 34853;

    /// <summary>
    /// Document name, description, make, model, page name, software, date, artist, computer, rating, XMP, copyright, IPTC,
    /// Photoshop's descriptions, camera data, place, and the title, comment, author, keywords and subject of Windows.
    /// </summary>
    private static readonly HashSet<ushort> CarriedTags =
        [269, ImageDescription, 271, 272, 285, 305, 306, 315, 316, 700, 18246, 18249, 33432, 33723, PhotoshopResources, ExifDirectory, GpsDirectory, 40091, 40092, 40093, 40094, 40095];

    /// <summary>The size of the picture (it may have changed) and a link to a further directory.</summary>
    private static readonly HashSet<ushort> DroppedExifTags = [40962, 40963, 40965];

    /// <summary>Copies the descriptions.</summary>
    /// <param name="source">The original file.</param>
    /// <param name="target">The new file, readable and writable.</param>
    public static void Carry(Stream source, Stream target)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(target);
        var from = new TiffReader(source);
        var to = new TiffReader(target);
        if (!from.IsTiff || !to.IsTiff || to.IsBig)
        {
            return;
        }

        var sourcePages = from.ReadPages();
        var targetPages = to.ReadPages();
        if (sourcePages.Count == 0 || targetPages.Count == 0)
        {
            return;
        }

        // With pages added or removed only the first one is sure to be the same.
        var pages = sourcePages.Count == targetPages.Count ? sourcePages.Count : 1;
        var link = 4L;
        var budget = MaxCarriedBytes;
        for (var page = 0; page < pages; page++)
        {
            var directory = targetPages[page];
            var carried = from.ReadTags(sourcePages[page], to.IsBigEndian, CarriedTags.Contains, ref budget);
            var count = to.U16(directory);
            if (carried.Count == 0)
            {
                link = directory + 2 + (count * EntrySize);
                continue;
            }

            if (target.Length + (2 * MaxCarriedBytes) > uint.MaxValue)
            {
                return; // Offsets have 32 bits.
            }

            var entries = new List<byte[]>();
            for (var i = 0; i < count; i++)
            {
                var entry = to.Bytes(directory + 2 + (i * EntrySize), EntrySize);
                if (carried.All(t => t.Id != to.U16(entry)))
                {
                    entries.Add(entry);
                }
            }

            var next = to.U32(directory + 2 + (count * EntrySize));
            entries.AddRange(carried.Select(t => WriteValue(target, to, t)));
            var written = WriteDirectory(target, to, entries, next);
            target.Position = link;
            target.Write(to.Pack32(written));
            link = written + 2 + (entries.Count * EntrySize);
        }
    }

    private static byte[] WriteValue(Stream target, TiffReader to, TiffValue value)
    {
        var data = value.Data;
        if (value.Entries is { } entries)
        {
            data = to.Pack32(WriteDirectory(target, to, entries.Select(e => WriteValue(target, to, e)).ToList(), next: 0));
        }
        else if (data.Length > 4)
        {
            var at = MoveToEnd(target);
            target.Write(data);
            data = to.Pack32(at);
        }

        var entry = new byte[EntrySize];
        to.Pack16(value.Id).CopyTo(entry, 0);
        to.Pack16(value.Type).CopyTo(entry, 2);
        to.Pack32(value.Count).CopyTo(entry, 4);
        data.CopyTo(entry, 8);
        return entry;
    }

    private static uint WriteDirectory(Stream target, TiffReader to, List<byte[]> entries, uint next)
    {
        var at = MoveToEnd(target);
        target.Write(to.Pack16((ushort)entries.Count));
        foreach (var entry in entries.OrderBy(e => to.U16(e)))
        {
            target.Write(entry);
        }

        target.Write(to.Pack32(next));
        return at;
    }

    private static uint MoveToEnd(Stream target)
    {
        target.Position = target.Length;
        if (target.Length % 2 != 0)
        {
            target.WriteByte(0);
        }

        return (uint)target.Position;
    }

    /// <summary>One tag in the byte order of the target, or a directory of its own.</summary>
    private sealed record TiffValue(ushort Id, ushort Type, uint Count, byte[] Data, List<TiffValue>? Entries = null);

    /// <summary>Reads numbers and directories; everything outside the file reads as 0.</summary>
    private sealed class TiffReader
    {
        private readonly Stream _stream;

        public TiffReader(Stream stream)
        {
            _stream = stream;
            var header = Bytes(0, 4);
            IsBigEndian = header[0] == 'M';
            var version = U16(header.AsSpan(2));
            IsBig = version == 43;
            IsTiff = header[0] == header[1] && header[0] is (byte)'I' or (byte)'M' && version is 42 or 43;
        }

        public bool IsBigEndian { get; }

        public bool IsBig { get; }

        public bool IsTiff { get; }

        public byte[] Bytes(long at, int count)
        {
            var bytes = new byte[count];
            if (at >= 0 && at < _stream.Length)
            {
                _stream.Position = at;
                _stream.ReadAtLeast(bytes, count, throwOnEndOfStream: false);
            }

            return bytes;
        }

        public ushort U16(ReadOnlySpan<byte> data) => IsBigEndian ? BinaryPrimitives.ReadUInt16BigEndian(data) : BinaryPrimitives.ReadUInt16LittleEndian(data);

        public ushort U16(long at) => U16(Bytes(at, 2));

        public uint U32(long at) => IsBigEndian ? BinaryPrimitives.ReadUInt32BigEndian(Bytes(at, 4)) : BinaryPrimitives.ReadUInt32LittleEndian(Bytes(at, 4));

        public byte[] Pack16(ushort value) => IsBigEndian ? [(byte)(value >> 8), (byte)value] : [(byte)value, (byte)(value >> 8)];

        public byte[] Pack32(uint value)
        {
            var bytes = BitConverter.GetBytes(value);
            if (IsBigEndian == BitConverter.IsLittleEndian)
            {
                Array.Reverse(bytes);
            }

            return bytes;
        }

        /// <summary>Returns the directories of the pages, without smaller versions and masks, which are not shown as pages.</summary>
        public List<long> ReadPages()
        {
            const uint SmallerVersionOrMask = 1 | 4;
            var pages = new List<long>();
            var seen = new HashSet<long>();
            for (var at = Offset(IsBig ? 8 : 4); at > 0 && at < _stream.Length && seen.Count < MaxPages && seen.Add(at);)
            {
                var count = EntryCount(at);
                var isPage = true;
                for (var i = 0L; i < count; i++)
                {
                    var entry = EntryAt(at, i);
                    if (U16(entry) == SubfileType)
                    {
                        isPage = (U32(entry + (IsBig ? 12 : 8)) & SmallerVersionOrMask) == 0;
                        break;
                    }
                }

                if (isPage)
                {
                    pages.Add(at);
                }

                at = Offset(EntryAt(at, count));
            }

            return pages;
        }

        /// <summary>Reads the wanted tags of a directory with their values in the byte order <paramref name="toBigEndian"/>.</summary>
        public List<TiffValue> ReadTags(long directory, bool toBigEndian, Func<ushort, bool> isWanted, ref long budget, bool isNested = false)
        {
            var tags = new List<TiffValue>();
            var count = EntryCount(directory);
            for (var i = 0L; i < count; i++)
            {
                var entry = EntryAt(directory, i);
                var id = U16(entry);
                if (!isWanted(id) || tags.Any(t => t.Id == id))
                {
                    continue;
                }

                var type = U16(entry + 2);
                var values = IsBig ? Offset(entry + 4) : U32(entry + 4);
                var (size, part) = SizeOf(type);
                var at = entry + (IsBig ? 12 : 8);
                if (size == 0 || values <= 0 || values > budget / size)
                {
                    continue;
                }

                if (!isNested && id is ExifDirectory or GpsDirectory)
                {
                    var nested = type is 4 or 13 or 18 or 16 ? Offset(at) : 0;
                    if (nested > 0 && nested < _stream.Length
                        && ReadTags(nested, toBigEndian, t => !DroppedExifTags.Contains(t), ref budget, isNested: true) is { Count: > 0 } entries)
                    {
                        tags.Add(new TiffValue(id, 4, 1, [], entries));
                    }

                    continue;
                }

                var length = (int)(values * size);
                if (length > (IsBig ? 8 : 4))
                {
                    at = Offset(at);
                }

                if (at <= 0 || at + length > _stream.Length)
                {
                    continue;
                }

                var data = Bytes(at, length);
                if (id == PhotoshopResources)
                {
                    data = PsdMetadataCarrier.SelectDescriptions(data);
                    values = data.Length;
                }

                if (data.Length == 0 || (id == ImageDescription && data.AsSpan().StartsWith("ImageJ="u8) && data.AsSpan().IndexOf("\nimages="u8) >= 0))
                {
                    continue; // The description of a stack of pictures of which this file has one.
                }

                if (IsBigEndian != toBigEndian && part > 1)
                {
                    for (var p = 0; p + part <= data.Length; p += part)
                    {
                        Array.Reverse(data, p, part);
                    }
                }

                budget -= data.Length;
                tags.Add(new TiffValue(id, type, (uint)values, data));
            }

            return tags;
        }

        /// <summary>Returns the bytes of a value and those of the numbers in it, which change with the byte order; 0 for unknown types.</summary>
        private static (int Size, int Part) SizeOf(ushort type) => type switch
        {
            1 or 2 or 6 or 7 => (1, 1),
            3 or 8 => (2, 2),
            4 or 9 or 11 => (4, 4),
            13 => (4, 4),
            5 or 10 => (8, 4),
            12 => (8, 8),
            _ => (0, 0),
        };

        /// <summary>Reads an offset: 8 bytes in a BigTIFF file, otherwise 4.</summary>
        private long Offset(long at)
        {
            if (!IsBig)
            {
                return U32(at);
            }

            var bytes = Bytes(at, 8);
            return (long)Math.Min(IsBigEndian ? BinaryPrimitives.ReadUInt64BigEndian(bytes) : BinaryPrimitives.ReadUInt64LittleEndian(bytes), long.MaxValue / 2);
        }

        private long EntryCount(long directory)
        {
            var count = IsBig ? Offset(directory) : U16(directory);
            return Math.Clamp(count, 0, Math.Min(ushort.MaxValue, Math.Max(0, (_stream.Length - directory) / (IsBig ? 20 : EntrySize))));
        }

        private long EntryAt(long directory, long index) => directory + (IsBig ? 8 : 2) + (index * (IsBig ? 20 : EntrySize));
    }
}
