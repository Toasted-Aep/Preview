using System.Buffers.Binary;
using PreviewClone.Core.Color;

namespace PreviewClone.Imaging.Codecs.GainMaps;

/// <summary>
/// Reads and writes the binary ISO 21496-1 gain-map metadata carried in an APP2 segment whose identifier is
/// <c>urn:iso:std:iso:ts:21496:-1</c>. All fields are big-endian rationals; headrooms and gain-map extremes are log2,
/// matching <see cref="GainMapMetadata"/>. The primary image of an Ultra HDR file carries a 4-byte version-only box.
/// </summary>
/// <remarks>
/// Layout: <c>u16 minimum_version (0)</c>, <c>u16 writer_version</c>, then (absent in a version-only box)
/// <c>u8 flags</c> (0x80 multi-channel, 0x40 use base colour space, 0x08 common denominator, 0x04 backward direction /
/// HDR base), the base and alternate HDR headrooms, and per channel GainMapMin, GainMapMax, Gamma, base offset and
/// alternate offset. With a common denominator only numerators follow one shared <c>u32</c> denominator.
/// </remarks>
internal static class IsoGainMapMetadata
{
    /// <summary>The payload of a version-only box (minimum and writer version 0).</summary>
    public static ReadOnlySpan<byte> VersionOnlyPayload => [0, 0, 0, 0];

    private const byte FlagMultiChannel = 0x80;
    private const byte FlagCommonDenominator = 0x08;
    private const byte FlagBackwardDirection = 0x04;

    /// <summary>Returns whether <paramref name="payload"/> is a version-only box.</summary>
    /// <param name="payload">The bytes after the identifier.</param>
    /// <returns>Whether the payload holds only the version fields.</returns>
    public static bool IsVersionOnly(ReadOnlySpan<byte> payload) => payload.Length == 4;

    /// <summary>Parses a full metadata payload.</summary>
    /// <param name="payload">The bytes after the identifier.</param>
    /// <param name="metadata">The metadata.</param>
    /// <returns>Whether the payload was complete and valid.</returns>
    public static bool TryParse(ReadOnlySpan<byte> payload, out GainMapMetadata? metadata)
    {
        metadata = null;
        try
        {
            var reader = new Reader(payload);
            if (reader.U16() != 0)
            {
                return false;
            }

            reader.U16();
            var flags = reader.U8();
            var channels = (flags & FlagMultiChannel) != 0 ? 3 : 1;
            var backward = (flags & FlagBackwardDirection) != 0;
            double baseHeadroom, alternateHeadroom;
            var values = new double[channels, 5];
            if ((flags & FlagCommonDenominator) != 0)
            {
                var d = reader.U32();
                baseHeadroom = Ratio(reader.U32(), d);
                alternateHeadroom = Ratio(reader.U32(), d);
                for (var c = 0; c < channels; c++)
                {
                    values[c, 0] = Ratio(reader.S32(), d);
                    values[c, 1] = Ratio(reader.S32(), d);
                    values[c, 2] = Ratio(reader.U32(), d);
                    values[c, 3] = Ratio(reader.S32(), d);
                    values[c, 4] = Ratio(reader.S32(), d);
                }
            }
            else
            {
                baseHeadroom = Ratio(reader.U32(), reader.U32());
                alternateHeadroom = Ratio(reader.U32(), reader.U32());
                for (var c = 0; c < channels; c++)
                {
                    values[c, 0] = Ratio(reader.S32(), reader.U32());
                    values[c, 1] = Ratio(reader.S32(), reader.U32());
                    values[c, 2] = Ratio(reader.U32(), reader.U32());
                    values[c, 3] = Ratio(reader.S32(), reader.U32());
                    values[c, 4] = Ratio(reader.S32(), reader.U32());
                }
            }

            var parsed = new GainMapChannel[3];
            for (var c = 0; c < 3; c++)
            {
                var s = Math.Min(c, channels - 1);
                var baseOffset = values[s, 3];
                var alternateOffset = values[s, 4];
                parsed[c] = new GainMapChannel(values[s, 0], values[s, 1], values[s, 2],
                    backward ? alternateOffset : baseOffset,
                    backward ? baseOffset : alternateOffset);
            }

            metadata = backward
                ? new GainMapMetadata(parsed[0], parsed[1], parsed[2], alternateHeadroom, baseHeadroom, baseRenditionIsHdr: true)
                : new GainMapMetadata(parsed[0], parsed[1], parsed[2], baseHeadroom, alternateHeadroom);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException)
        {
            metadata = null;
            return false;
        }
    }

    /// <summary>Encodes <paramref name="metadata"/> as a full payload (common-denominator form).</summary>
    /// <param name="metadata">The metadata.</param>
    /// <returns>The payload (without the identifier).</returns>
    public static byte[] Encode(GainMapMetadata metadata)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        var channels = metadata.IsSingleChannel ? 1 : 3;
        var backward = metadata.BaseRenditionIsHdr;
        var baseHeadroom = backward ? metadata.HdrCapacityMax : metadata.HdrCapacityMin;
        var alternateHeadroom = backward ? metadata.HdrCapacityMin : metadata.HdrCapacityMax;
        var all = new List<double> { baseHeadroom, alternateHeadroom };
        for (var c = 0; c < channels; c++)
        {
            var ch = metadata.GetChannel(c);
            all.AddRange([ch.GainMapMin, ch.GainMapMax, ch.Gamma, ch.OffsetSdr, ch.OffsetHdr]);
        }

        // The largest power-of-ten denominator that keeps every numerator in the signed 32-bit range.
        var largest = all.Max(Math.Abs);
        uint denominator = 1_000_000;
        while (denominator > 1 && largest * denominator >= int.MaxValue)
        {
            denominator /= 10;
        }

        var flags = (byte)((channels == 3 ? FlagMultiChannel : 0) | FlagCommonDenominator | (backward ? FlagBackwardDirection : 0));
        var buffer = new byte[4 + 1 + 12 + (channels * 20)];
        var s = buffer.AsSpan();
        s[4] = flags;
        BinaryPrimitives.WriteUInt32BigEndian(s[5..], denominator);
        BinaryPrimitives.WriteUInt32BigEndian(s[9..], (uint)Numerator(baseHeadroom, denominator));
        BinaryPrimitives.WriteUInt32BigEndian(s[13..], (uint)Numerator(alternateHeadroom, denominator));
        var p = 17;
        for (var c = 0; c < channels; c++)
        {
            var ch = metadata.GetChannel(c);
            var baseOffset = backward ? ch.OffsetHdr : ch.OffsetSdr;
            var alternateOffset = backward ? ch.OffsetSdr : ch.OffsetHdr;
            BinaryPrimitives.WriteInt32BigEndian(s[p..], Numerator(ch.GainMapMin, denominator));
            BinaryPrimitives.WriteInt32BigEndian(s[(p + 4)..], Numerator(ch.GainMapMax, denominator));
            BinaryPrimitives.WriteUInt32BigEndian(s[(p + 8)..], (uint)Numerator(ch.Gamma, denominator));
            BinaryPrimitives.WriteInt32BigEndian(s[(p + 12)..], Numerator(baseOffset, denominator));
            BinaryPrimitives.WriteInt32BigEndian(s[(p + 16)..], Numerator(alternateOffset, denominator));
            p += 20;
        }

        return buffer;
    }

    private static int Numerator(double value, uint denominator)
        => (int)Math.Clamp(Math.Round(value * denominator), int.MinValue, int.MaxValue);

    private static double Ratio(double numerator, uint denominator)
        => denominator == 0 ? throw new InvalidDataException("A gain-map rational has a zero denominator.") : numerator / denominator;

    private ref struct Reader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public byte U8() => Take(1)[0];

        public ushort U16() => BinaryPrimitives.ReadUInt16BigEndian(Take(2));

        public uint U32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));

        public int S32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));

        private ReadOnlySpan<byte> Take(int count)
        {
            if (_pos + count > _data.Length)
            {
                throw new InvalidDataException("The ISO 21496-1 metadata is truncated.");
            }

            var slice = _data.Slice(_pos, count);
            _pos += count;
            return slice;
        }
    }
}
