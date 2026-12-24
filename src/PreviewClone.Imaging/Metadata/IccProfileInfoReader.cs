using System.Buffers.Binary;
using System.Text;
using PreviewClone.Core.Documents;

namespace PreviewClone.Imaging.Metadata;

/// <summary>
/// Builds a <see cref="ColorProfileInfo"/> from raw ICC bytes: the profile description (<c>desc</c> tag, v2
/// <c>textDescriptionType</c> or v4 <c>multiLocalizedUnicodeType</c>) and the colour space family derived from the
/// header's data colour space plus well-known description names.
/// </summary>
internal static class IccProfileInfoReader
{
    private const int HeaderSize = 128;

    /// <summary>Creates the profile info for embedded ICC bytes.</summary>
    /// <param name="icc">The ICC profile bytes.</param>
    /// <param name="fallbackName">The name to use when the profile has no readable description.</param>
    /// <returns>The profile info carrying a copy of the bytes.</returns>
    public static ColorProfileInfo Create(byte[] icc, string? fallbackName = null)
    {
        ArgumentNullException.ThrowIfNull(icc);
        var name = TryReadDescription(icc) ?? fallbackName ?? "Embedded ICC profile";
        return new ColorProfileInfo(name, Classify(icc, name), icc);
    }

    /// <summary>Classifies a profile by its data colour space signature and description.</summary>
    /// <param name="icc">The ICC bytes.</param>
    /// <param name="description">The profile description.</param>
    /// <returns>The colour space family.</returns>
    public static ColorSpaceKind Classify(ReadOnlySpan<byte> icc, string? description)
    {
        var space = icc.Length >= 20 ? Encoding.ASCII.GetString(icc.Slice(16, 4)) : string.Empty;
        switch (space)
        {
            case "GRAY":
                return ColorSpaceKind.Gray;
            case "CMYK":
                return ColorSpaceKind.Cmyk;
            case "RGB ":
                break;
            default:
                return ColorSpaceKind.Unknown;
        }

        var d = description ?? string.Empty;
        if (d.Contains("sRGB", StringComparison.OrdinalIgnoreCase) || d.Contains("61966", StringComparison.Ordinal))
        {
            return ColorSpaceKind.Srgb;
        }

        if (d.Contains("P3", StringComparison.OrdinalIgnoreCase))
        {
            return ColorSpaceKind.DisplayP3;
        }

        if (d.Contains("Adobe RGB", StringComparison.OrdinalIgnoreCase) || d.Contains("AdobeRGB", StringComparison.OrdinalIgnoreCase))
        {
            return ColorSpaceKind.AdobeRgb;
        }

        if (d.Contains("2020", StringComparison.Ordinal) || d.Contains("2100", StringComparison.Ordinal))
        {
            return ColorSpaceKind.Rec2020;
        }

        if (d.Contains("scRGB", StringComparison.OrdinalIgnoreCase) || d.Contains("linear", StringComparison.OrdinalIgnoreCase))
        {
            return ColorSpaceKind.LinearScRgb;
        }

        return ColorSpaceKind.Unknown;
    }

    /// <summary>Reads the <c>desc</c> tag, or <see langword="null"/> when absent or malformed.</summary>
    /// <param name="icc">The ICC bytes.</param>
    /// <returns>The description.</returns>
    public static string? TryReadDescription(ReadOnlySpan<byte> icc)
    {
        try
        {
            if (icc.Length < HeaderSize + 4 || !icc.Slice(36, 4).SequenceEqual("acsp"u8))
            {
                return null;
            }

            var tagCount = BinaryPrimitives.ReadUInt32BigEndian(icc[HeaderSize..]);
            for (var i = 0u; i < tagCount && HeaderSize + 4 + ((i + 1) * 12) <= icc.Length; i++)
            {
                var entry = icc.Slice((int)(HeaderSize + 4 + (i * 12)), 12);
                if (!entry[..4].SequenceEqual("desc"u8))
                {
                    continue;
                }

                var offset = BinaryPrimitives.ReadUInt32BigEndian(entry[4..]);
                var size = BinaryPrimitives.ReadUInt32BigEndian(entry[8..]);
                if (offset + size > icc.Length || size < 12)
                {
                    return null;
                }

                return Clean(ReadText(icc.Slice((int)offset, (int)size)));
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            // Malformed profile.
        }

        return null;
    }

    private static string? ReadText(ReadOnlySpan<byte> tag)
    {
        var type = tag[..4];
        if (type.SequenceEqual("desc"u8))
        {
            var count = (int)BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
            return count <= 0 || 12 + count > tag.Length ? null : Encoding.ASCII.GetString(tag.Slice(12, count));
        }

        if (type.SequenceEqual("mluc"u8))
        {
            var records = BinaryPrimitives.ReadUInt32BigEndian(tag[8..]);
            var recordSize = BinaryPrimitives.ReadUInt32BigEndian(tag[12..]);
            if (records == 0 || recordSize < 12)
            {
                return null;
            }

            // Prefer English; otherwise the first record.
            var chosen = 16;
            for (var r = 0; r < records && 16 + ((r + 1) * recordSize) <= tag.Length; r++)
            {
                if (tag.Slice(16 + (int)(r * recordSize), 2).SequenceEqual("en"u8))
                {
                    chosen = 16 + (int)(r * recordSize);
                    break;
                }
            }

            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(tag[(chosen + 4)..]);
            var offset = (int)BinaryPrimitives.ReadUInt32BigEndian(tag[(chosen + 8)..]);
            return offset + length > tag.Length ? null : Encoding.BigEndianUnicode.GetString(tag.Slice(offset, length));
        }

        if (type.SequenceEqual("text"u8))
        {
            return Encoding.ASCII.GetString(tag[8..]);
        }

        return null;
    }

    private static string? Clean(string? text)
    {
        if (text is null)
        {
            return null;
        }

        var trimmed = text.TrimEnd('\0').Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }
}
