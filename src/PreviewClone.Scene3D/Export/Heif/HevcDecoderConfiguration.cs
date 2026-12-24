using System.Buffers.Binary;

namespace PreviewClone.Scene3D.Export.Heif;

/// <summary>
/// An HEVC decoder configuration record (<c>hvcC</c>, ISO/IEC 14496-15 §8.3.3): the 22-byte profile/level header plus the
/// parameter-set arrays. Used to move an encoded frame from the Media Foundation MP4 into a HEIF item and to feed decoders.
/// </summary>
internal sealed class HevcDecoderConfiguration
{
    /// <summary>NAL unit type of a video parameter set.</summary>
    public const int VpsType = 32;

    /// <summary>NAL unit type of a sequence parameter set.</summary>
    public const int SpsType = 33;

    /// <summary>NAL unit type of a picture parameter set.</summary>
    public const int PpsType = 34;

    /// <summary>NAL unit type of an access unit delimiter.</summary>
    public const int AudType = 35;

    private const int HeaderLength = 22;
    private static readonly byte[] s_startCode = [0, 0, 0, 1];

    private readonly byte[] _header;
    private readonly List<(int Type, bool Complete, List<byte[]> Units)> _arrays;

    private HevcDecoderConfiguration(byte[] header, List<(int Type, bool Complete, List<byte[]> Units)> arrays)
    {
        _header = header;
        _arrays = arrays;
    }

    /// <summary>Gets the size in bytes of the NAL unit length prefix in samples (1, 2 or 4).</summary>
    public int LengthSize => (_header[21] & 0x03) + 1;

    /// <summary>Gets the general profile indicator (1 = Main).</summary>
    public int ProfileIdc => _header[1] & 0x1F;

    /// <summary>Gets the chroma format (1 = 4:2:0).</summary>
    public int ChromaFormat => _header[16] & 0x03;

    /// <summary>Gets the luma bit depth.</summary>
    public int BitDepthLuma => (_header[17] & 0x07) + 8;

    /// <summary>Gets the NAL units of a type.</summary>
    /// <param name="type">The NAL unit type.</param>
    /// <returns>The units (empty when absent).</returns>
    public IReadOnlyList<byte[]> GetUnits(int type)
        => _arrays.FirstOrDefault(a => a.Type == type).Units ?? (IReadOnlyList<byte[]>)[];

    /// <summary>Parses an <c>hvcC</c> payload (the box content).</summary>
    /// <param name="payload">The payload.</param>
    /// <returns>The configuration.</returns>
    /// <exception cref="InvalidDataException">The record is truncated or malformed.</exception>
    public static HevcDecoderConfiguration Parse(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderLength + 1 || payload[0] != 1)
        {
            throw new InvalidDataException("The hvcC record is truncated or has an unknown version.");
        }

        var arrays = new List<(int, bool, List<byte[]>)>();
        var count = payload[HeaderLength];
        var offset = HeaderLength + 1;
        for (var i = 0; i < count; i++)
        {
            var kind = IsoBmff.Slice(payload, offset, 3);
            var units = new List<byte[]>();
            var n = BinaryPrimitives.ReadUInt16BigEndian(kind[1..]);
            offset += 3;
            for (var j = 0; j < n; j++)
            {
                var length = IsoBmff.U16(payload, offset);
                units.Add(IsoBmff.Slice(payload, offset + 2, length).ToArray());
                offset += 2 + length;
            }

            arrays.Add((kind[0] & 0x3F, (kind[0] & 0x80) != 0, units));
        }

        return new HevcDecoderConfiguration(payload[..HeaderLength].ToArray(), arrays);
    }

    /// <summary>Returns the NAL unit type of a unit.</summary>
    /// <param name="unit">The NAL unit (header first).</param>
    /// <returns>The type.</returns>
    public static int NalType(ReadOnlySpan<byte> unit) => unit.IsEmpty ? -1 : (unit[0] >> 1) & 0x3F;

    /// <summary>Splits a length-prefixed sample into NAL units.</summary>
    /// <param name="sample">The sample.</param>
    /// <param name="lengthSize">The prefix size (1, 2 or 4).</param>
    /// <returns>The units.</returns>
    public static List<byte[]> SplitUnits(ReadOnlySpan<byte> sample, int lengthSize)
    {
        var units = new List<byte[]>();
        var offset = 0;
        while (offset < sample.Length)
        {
            var length = lengthSize switch
            {
                1 => IsoBmff.Slice(sample, offset, 1)[0],
                2 => IsoBmff.U16(sample, offset),
                4 => (int)IsoBmff.U32(sample, offset),
                _ => throw new InvalidDataException($"Unsupported NAL length size {lengthSize}."),
            };
            units.Add(IsoBmff.Slice(sample, offset + lengthSize, length).ToArray());
            offset += lengthSize + length;
        }

        return units;
    }

    /// <summary>
    /// Prepares an encoded frame for a HEIF item: parameter sets found in-band are moved into the configuration (added when
    /// missing), access unit delimiters are dropped, and the remaining units are re-prefixed with 4-byte lengths.
    /// </summary>
    /// <param name="sample">The sample as written by the encoder.</param>
    /// <returns>The configuration and the item data.</returns>
    public (HevcDecoderConfiguration Configuration, byte[] ItemData) PrepareImageItem(ReadOnlySpan<byte> sample)
    {
        var arrays = _arrays.Select(a => (a.Type, a.Complete, new List<byte[]>(a.Units))).ToList();
        using var data = new MemoryStream();
        Span<byte> prefix = stackalloc byte[4];
        foreach (var unit in SplitUnits(sample, LengthSize))
        {
            var type = NalType(unit);
            if (type is VpsType or SpsType or PpsType)
            {
                var index = arrays.FindIndex(a => a.Type == type);
                if (index < 0)
                {
                    arrays.Add((type, true, [unit]));
                }
                else if (!arrays[index].Item3.Any(u => u.AsSpan().SequenceEqual(unit)))
                {
                    arrays[index].Item3.Add(unit);
                }

                continue;
            }

            if (type == AudType)
            {
                continue;
            }

            BinaryPrimitives.WriteUInt32BigEndian(prefix, (uint)unit.Length);
            data.Write(prefix);
            data.Write(unit);
        }

        arrays.Sort(static (a, b) => a.Type.CompareTo(b.Type));
        var header = (byte[])_header.Clone();
        header[21] = (byte)((header[21] & 0xFC) | 0x03);
        return (new HevcDecoderConfiguration(header, arrays.Select(a => (a.Type, true, a.Item3)).ToList()), data.ToArray());
    }

    /// <summary>Serializes the record (the <c>hvcC</c> box content).</summary>
    /// <returns>The payload.</returns>
    public byte[] ToBytes()
    {
        using var stream = new MemoryStream();
        stream.Write(_header);
        stream.WriteByte((byte)_arrays.Count);
        Span<byte> u16 = stackalloc byte[2];
        foreach (var (type, complete, units) in _arrays)
        {
            stream.WriteByte((byte)((complete ? 0x80 : 0) | (type & 0x3F)));
            BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)units.Count);
            stream.Write(u16);
            foreach (var unit in units)
            {
                BinaryPrimitives.WriteUInt16BigEndian(u16, (ushort)unit.Length);
                stream.Write(u16);
                stream.Write(unit);
            }
        }

        return stream.ToArray();
    }

    /// <summary>Converts the parameter sets plus a length-prefixed sample into an Annex B byte stream.</summary>
    /// <param name="sample">The sample.</param>
    /// <returns>The Annex B bytes.</returns>
    public byte[] ToAnnexB(ReadOnlySpan<byte> sample)
    {
        using var stream = new MemoryStream();
        foreach (var type in new[] { VpsType, SpsType, PpsType })
        {
            foreach (var unit in GetUnits(type))
            {
                stream.Write(s_startCode);
                stream.Write(unit);
            }
        }

        foreach (var unit in SplitUnits(sample, LengthSize))
        {
            stream.Write(s_startCode);
            stream.Write(unit);
        }

        return stream.ToArray();
    }
}
