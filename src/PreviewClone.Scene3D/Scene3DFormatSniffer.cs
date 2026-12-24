using System.Buffers.Binary;
using System.Text;
using PreviewClone.Core.Documents;

namespace PreviewClone.Scene3D;

/// <summary>
/// Recognises 3D files by their leading bytes (M4-DESIGN §4): <c>PXR-USDC</c>, <c>#usda</c>, a zip whose first member is a
/// USD layer (USDZ), <c>ply</c>, the <c>glTF</c> GLB magic, a JSON object (glTF), the OpenVDB magic, and STL (ascii
/// <c>solid</c> … <c>facet</c>, or binary by extension).
/// </summary>
public static class Scene3DFormatSniffer
{
    /// <summary>How many leading bytes the sniffer looks at.</summary>
    public const int HeaderBytes = 512;

    /// <summary>
    /// Sniffs a header, also recognising binary STL (which has no signature) when the whole file length is known: an
    /// 80-byte header and a triangle count whose 50-byte records fill the file exactly.
    /// </summary>
    /// <param name="header">The first bytes of the file (at least 84 for binary STL).</param>
    /// <param name="fileLength">The length of the whole file.</param>
    /// <returns>The format, or <see langword="null"/>.</returns>
    public static Format3D? Sniff(ReadOnlySpan<byte> header, long fileLength)
    {
        if (Sniff(header) is { } format)
        {
            return format;
        }

        if (header.Length >= 84)
        {
            var count = BinaryPrimitives.ReadUInt32LittleEndian(header[80..]);
            if (count > 0 && 84 + (50L * count) == fileLength)
            {
                return Format3D.Stl;
            }
        }

        return null;
    }

    /// <summary>Returns the format the leading bytes identify, or <see langword="null"/>.</summary>
    /// <param name="header">The leading bytes.</param>
    /// <returns>The format.</returns>
    public static Format3D? Sniff(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith("PXR-USDC"u8))
        {
            return Format3D.Usdc;
        }

        if (header.StartsWith("#usda"u8))
        {
            return Format3D.Usda;
        }

        if (IsUsdz(header))
        {
            return Format3D.Usdz;
        }

        if (header.StartsWith("ply\n"u8) || header.StartsWith("ply\r\n"u8))
        {
            return Format3D.Ply;
        }

        if (header.StartsWith("glTF"u8))
        {
            return Format3D.Gltf;
        }

        if (IsVdb(header))
        {
            return Format3D.Vdb;
        }

        var text = header.TrimStart((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]).TrimStart(" \t\r\n"u8);
        if (text.StartsWith("{"u8) && text.IndexOf("\"asset\""u8) >= 0)
        {
            return Format3D.Gltf;
        }

        if (text.StartsWith("solid"u8) && text.IndexOf("facet"u8) >= 0)
        {
            return Format3D.Stl;
        }

        return null;
    }

    /// <summary>Returns whether the leading bytes are consistent with a format chosen by extension.</summary>
    /// <param name="format">The format.</param>
    /// <param name="extension">The extension (lower case, with dot).</param>
    /// <param name="header">The leading bytes (may be empty).</param>
    /// <returns>Whether they match.</returns>
    public static bool Matches(Format3D format, string extension, ReadOnlySpan<byte> header)
    {
        if (header.IsEmpty)
        {
            return true;
        }

        var sniffed = Sniff(header);
        return format switch
        {
            Format3D.Usd => sniffed is Format3D.Usda or Format3D.Usdc,
            Format3D.Usda => sniffed == Format3D.Usda,
            Format3D.Usdc => sniffed == Format3D.Usdc,
            Format3D.Usdz => sniffed == Format3D.Usdz,
            Format3D.Ply => sniffed == Format3D.Ply,
            Format3D.Vdb => sniffed == Format3D.Vdb,
            Format3D.Gltf => extension == ".glb" ? header.StartsWith("glTF"u8) : sniffed == Format3D.Gltf,

            // Binary STL has no signature: any content is accepted for the .stl extension (the importer validates it).
            Format3D.Stl => true,
            _ => false,
        };
    }

    private static bool IsUsdz(ReadOnlySpan<byte> header)
    {
        if (header.Length < 30 || !header.StartsWith("PK\x03\x04"u8))
        {
            return false;
        }

        var nameLength = BinaryPrimitives.ReadUInt16LittleEndian(header[26..]);
        if (nameLength == 0 || 30 + nameLength > header.Length)
        {
            return false;
        }

        var name = Encoding.UTF8.GetString(header.Slice(30, nameLength));
        return name.EndsWith(".usd", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".usda", StringComparison.OrdinalIgnoreCase)
               || name.EndsWith(".usdc", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsVdb(ReadOnlySpan<byte> header)
        => header.Length >= 8 && BinaryPrimitives.ReadInt64LittleEndian(header) == 0x56444220;
}
