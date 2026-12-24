using System.Buffers.Binary;

namespace PreviewClone.Imaging.Codecs.GainMaps;

/// <summary>One MP Entry of a CIPA DC-007 Multi-Picture Format index.</summary>
/// <param name="Attribute">The individual image attribute (type and flags).</param>
/// <param name="Size">The image size in bytes.</param>
/// <param name="Offset">The image offset relative to the MP endian field (0 for the first image).</param>
internal readonly record struct MpfEntry(uint Attribute, uint Size, uint Offset);

/// <summary>
/// Reads and writes the MP Index IFD of a CIPA DC-007 APP2 <c>MPF</c> segment, which Ultra HDR uses to locate the
/// gain-map JPEG after the primary image.
/// </summary>
internal static class MpfIndex
{
    /// <summary>The attribute of a baseline MP primary image (JPEG format).</summary>
    public const uint PrimaryImageAttribute = 0x030000;

    /// <summary>The offset of the MP endian field inside a segment built by <see cref="BuildSegment"/>.</summary>
    public const int EndianFieldOffsetInSegment = 8;

    /// <summary>The length of a segment built by <see cref="BuildSegment"/>.</summary>
    public const int SegmentLength = 90;

    private const ushort TagVersion = 0xB000;
    private const ushort TagNumberOfImages = 0xB001;
    private const ushort TagEntries = 0xB002;
    private const ushort TypeLong = 4;
    private const ushort TypeUndefined = 7;
    private const int MaxImages = 64;

    /// <summary>Parses the MP index from the bytes that follow the <c>MPF\0</c> identifier.</summary>
    /// <param name="body">The MPF body, starting at the MP endian field.</param>
    /// <param name="entries">The entries.</param>
    /// <returns>Whether a well-formed index with at least one entry was found.</returns>
    public static bool TryParse(ReadOnlySpan<byte> body, out MpfEntry[] entries)
    {
        entries = [];
        if (body.Length < 8)
        {
            return false;
        }

        bool bigEndian;
        if (body[0] == (byte)'M' && body[1] == (byte)'M' && body[2] == 0 && body[3] == 0x2A)
        {
            bigEndian = true;
        }
        else if (body[0] == (byte)'I' && body[1] == (byte)'I' && body[2] == 0x2A && body[3] == 0)
        {
            bigEndian = false;
        }
        else
        {
            return false;
        }

        var ifd = U32(body, 4, bigEndian);
        if (ifd < 8 || ifd > body.Length - 2)
        {
            return false;
        }

        int count = U16(body, (int)ifd, bigEndian);
        var entriesStart = (int)ifd + 2;
        if (count == 0 || entriesStart + (count * 12L) > body.Length)
        {
            return false;
        }

        uint images = 0;
        uint entryCount = 0;
        uint entryOffset = 0;
        for (var i = 0; i < count; i++)
        {
            var e = entriesStart + (i * 12);
            var tag = U16(body, e, bigEndian);
            var type = U16(body, e + 2, bigEndian);
            var n = U32(body, e + 4, bigEndian);
            if (tag == TagNumberOfImages && type == TypeLong && n == 1)
            {
                images = U32(body, e + 8, bigEndian);
            }
            else if (tag == TagEntries && type == TypeUndefined)
            {
                entryCount = n;
                entryOffset = U32(body, e + 8, bigEndian);
            }
        }

        if (images == 0 || images > MaxImages || entryCount != images * 16 || entryOffset > body.Length || entryOffset + entryCount > body.Length)
        {
            return false;
        }

        var result = new MpfEntry[images];
        for (var i = 0; i < images; i++)
        {
            var e = (int)entryOffset + (i * 16);
            result[i] = new MpfEntry(U32(body, e, bigEndian), U32(body, e + 4, bigEndian), U32(body, e + 8, bigEndian));
        }

        entries = result;
        return true;
    }

    /// <summary>Builds a big-endian APP2 MPF segment describing a primary image and one secondary image.</summary>
    /// <param name="primarySize">The primary image size in bytes (including this segment).</param>
    /// <param name="secondarySize">The secondary image size in bytes.</param>
    /// <param name="secondaryOffset">The secondary image offset relative to the MP endian field.</param>
    /// <returns>The complete segment (<see cref="SegmentLength"/> bytes).</returns>
    public static byte[] BuildSegment(uint primarySize, uint secondarySize, uint secondaryOffset)
    {
        const int entryCount = 3;
        const int ifdOffset = 8;
        const int entriesOffset = ifdOffset + 2 + (entryCount * 12) + 4;
        var body = new byte[entriesOffset + 32];
        var s = body.AsSpan();
        "MM\0*"u8.CopyTo(s);
        BinaryPrimitives.WriteUInt32BigEndian(s[4..], ifdOffset);
        BinaryPrimitives.WriteUInt16BigEndian(s[ifdOffset..], entryCount);
        var e = ifdOffset + 2;
        WriteEntry(s[e..], TagVersion, TypeUndefined, 4, 0);
        "0100"u8.CopyTo(s[(e + 8)..]);
        WriteEntry(s[(e + 12)..], TagNumberOfImages, TypeLong, 1, 2);
        WriteEntry(s[(e + 24)..], TagEntries, TypeUndefined, 32, entriesOffset);
        BinaryPrimitives.WriteUInt32BigEndian(s[(e + 36)..], 0);
        var m = entriesOffset;
        BinaryPrimitives.WriteUInt32BigEndian(s[m..], PrimaryImageAttribute);
        BinaryPrimitives.WriteUInt32BigEndian(s[(m + 4)..], primarySize);
        BinaryPrimitives.WriteUInt32BigEndian(s[(m + 8)..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(s[(m + 16)..], 0);
        BinaryPrimitives.WriteUInt32BigEndian(s[(m + 20)..], secondarySize);
        BinaryPrimitives.WriteUInt32BigEndian(s[(m + 24)..], secondaryOffset);
        return JpegSegments.Build(JpegSegments.App2, JpegSegments.MpfIdentifier, body);
    }

    private static void WriteEntry(Span<byte> s, ushort tag, ushort type, uint count, uint value)
    {
        BinaryPrimitives.WriteUInt16BigEndian(s, tag);
        BinaryPrimitives.WriteUInt16BigEndian(s[2..], type);
        BinaryPrimitives.WriteUInt32BigEndian(s[4..], count);
        BinaryPrimitives.WriteUInt32BigEndian(s[8..], value);
    }

    private static ushort U16(ReadOnlySpan<byte> s, int offset, bool bigEndian)
        => bigEndian ? BinaryPrimitives.ReadUInt16BigEndian(s[offset..]) : BinaryPrimitives.ReadUInt16LittleEndian(s[offset..]);

    private static uint U32(ReadOnlySpan<byte> s, int offset, bool bigEndian)
        => bigEndian ? BinaryPrimitives.ReadUInt32BigEndian(s[offset..]) : BinaryPrimitives.ReadUInt32LittleEndian(s[offset..]);
}
