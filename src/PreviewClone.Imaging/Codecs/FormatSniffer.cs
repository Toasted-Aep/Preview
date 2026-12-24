using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Imaging;

namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// Identifies image formats from their leading bytes (magic numbers). Every format has a signature except TGA, which is
/// recognised by a strict header plausibility check, and the TIFF-based camera RAW variants (DNG, NEF, ARW, …), which
/// are indistinguishable from TIFF without the extension; <see cref="ImageCodecRegistry"/> lets a RAW extension win
/// over a TIFF signature for that reason.
/// </summary>
internal static class FormatSniffer
{
    /// <summary>The number of leading bytes the sniffer may inspect.</summary>
    public const int HeaderLength = 64;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly byte[] Jp2Signature = [0x00, 0x00, 0x00, 0x0C, 0x6A, 0x50, 0x20, 0x20, 0x0D, 0x0A, 0x87, 0x0A];

    private static readonly string[] HeifBrands = ["heic", "heix", "hevc", "hevx", "heim", "heis", "hevm", "hevs", "mif1", "msf1", "avif", "avis"];

    /// <summary>Returns the <see cref="WellKnownFormatIds"/> value matching <paramref name="header"/>, or <see langword="null"/>.</summary>
    /// <param name="header">The first bytes of the file (at least 16 are needed for most formats).</param>
    /// <returns>The format identifier, or <see langword="null"/> when nothing matches.</returns>
    public static string? Sniff(ReadOnlySpan<byte> header)
    {
        if (header.Length < 4)
        {
            return null;
        }

        if (header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
        {
            return WellKnownFormatIds.Jpeg;
        }

        if (header.Length >= 8 && header[..8].SequenceEqual(PngSignature))
        {
            return WellKnownFormatIds.Png;
        }

        if (header.Length >= 6 && (header[..6].SequenceEqual("GIF87a"u8) || header[..6].SequenceEqual("GIF89a"u8)))
        {
            return WellKnownFormatIds.Gif;
        }

        if (header[..4].SequenceEqual("8BPS"u8))
        {
            return WellKnownFormatIds.Psd;
        }

        if (header[..4].SequenceEqual("DDS "u8))
        {
            return WellKnownFormatIds.Dds;
        }

        if (header[0] == 0x76 && header[1] == 0x2F && header[2] == 0x31 && header[3] == 0x01)
        {
            return WellKnownFormatIds.OpenExr;
        }

        if (header.StartsWith("#?RADIANCE"u8) || header.StartsWith("#?RGBE"u8))
        {
            return WellKnownFormatIds.RadianceHdr;
        }

        if (header[0] == 0x49 && header[1] == 0x49 && header[2] == 0xBC && header[3] <= 0x01)
        {
            return WellKnownFormatIds.JpegXr;
        }

        if (IsRawSignature(header))
        {
            return WellKnownFormatIds.Raw;
        }

        if (header[..4].SequenceEqual("II*\0"u8) || header[..4].SequenceEqual("MM\0*"u8)
            || header[..4].SequenceEqual("II+\0"u8) || header[..4].SequenceEqual("MM\0+"u8))
        {
            return WellKnownFormatIds.Tiff;
        }

        if (header.Length >= 12 && header[..4].SequenceEqual("RIFF"u8) && header.Slice(8, 4).SequenceEqual("WEBP"u8))
        {
            return WellKnownFormatIds.WebP;
        }

        if (header.Length >= 12 && header.Slice(4, 4).SequenceEqual("ftyp"u8))
        {
            var brand = System.Text.Encoding.ASCII.GetString(header.Slice(8, 4));
            if (Array.IndexOf(HeifBrands, brand) >= 0)
            {
                return WellKnownFormatIds.Heic;
            }

            if (brand == "crx ")
            {
                return WellKnownFormatIds.Raw;
            }

            if (brand is "jp2 " or "jpx " or "jpm ")
            {
                return WellKnownFormatIds.Jpeg2000;
            }
        }

        if (header.Length >= 12 && header[..12].SequenceEqual(Jp2Signature))
        {
            return WellKnownFormatIds.Jpeg2000;
        }

        if (header[0] == 0xFF && header[1] == 0x4F && header[2] == 0xFF && header[3] == 0x51)
        {
            return WellKnownFormatIds.Jpeg2000;
        }

        if (IsBmp(header))
        {
            return WellKnownFormatIds.Bmp;
        }

        if (IsIco(header))
        {
            return WellKnownFormatIds.Ico;
        }

        return IsPlausibleTga(header) ? WellKnownFormatIds.Tga : null;
    }

    private static bool IsRawSignature(ReadOnlySpan<byte> h)
    {
        // Canon CR2: TIFF header followed by "CR" 0x02 at offset 8.
        if (h.Length >= 11 && h[..4].SequenceEqual("II*\0"u8) && h[8] == (byte)'C' && h[9] == (byte)'R' && h[10] == 2)
        {
            return true;
        }

        return h[..4].SequenceEqual("IIRO"u8) || h[..4].SequenceEqual("IIRS"u8) || h[..4].SequenceEqual("MMOR"u8)
            || h[..4].SequenceEqual("IIU\0"u8) || h[..4].SequenceEqual("\0MRM"u8) || h[..4].SequenceEqual("FOVb"u8)
            || h.StartsWith("FUJIFILMCCD-RAW"u8);
    }

    private static bool IsBmp(ReadOnlySpan<byte> h)
    {
        if (h.Length < 18 || h[0] != (byte)'B' || h[1] != (byte)'M')
        {
            return false;
        }

        var dibHeaderSize = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(14, 4));
        return dibHeaderSize is 12 or 16 or 40 or 52 or 56 or 64 or 108 or 124;
    }

    private static bool IsIco(ReadOnlySpan<byte> h)
    {
        if (h.Length < 22 || h[0] != 0 || h[1] != 0 || (h[2] != 1 && h[2] != 2) || h[3] != 0)
        {
            return false;
        }

        var count = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(4, 2));
        if (count == 0)
        {
            return false;
        }

        // First directory entry: reserved byte must be 0 and the data offset must point past the directory.
        var reserved = h[9];
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(h.Slice(18, 4));
        return reserved == 0 && offset >= 6 + (16u * count);
    }

    private static bool IsPlausibleTga(ReadOnlySpan<byte> h)
    {
        if (h.Length < 18)
        {
            return false;
        }

        var colorMapType = h[1];
        var imageType = h[2];
        if (colorMapType > 1 || imageType is not (1 or 2 or 3 or 9 or 10 or 11))
        {
            return false;
        }

        var colorMapped = imageType is 1 or 9;
        if (colorMapped != (colorMapType == 1))
        {
            return false;
        }

        if (colorMapType == 0 && (h[3] | h[4] | h[5] | h[6] | h[7]) != 0)
        {
            return false;
        }

        var width = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(12, 2));
        var height = BinaryPrimitives.ReadUInt16LittleEndian(h.Slice(14, 2));
        var depth = h[16];
        var descriptor = h[17];
        return width > 0 && height > 0 && depth is 8 or 15 or 16 or 24 or 32 && (descriptor & 0xC0) == 0;
    }
}
