using System.Buffers.Binary;
using System.Text;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>
/// Turns an MPEG-4 file written by Media Foundation into a QuickTime-branded movie (M4-DESIGN §9 MOV): the <c>ftyp</c> major
/// brand becomes <c>qt  </c> (minor version 0x00000200) and the first compatible brand becomes <c>qt  </c>; the box size is
/// unchanged, so every absolute chunk offset stays valid. The H.264 stream and the sample tables are untouched, and Media
/// Foundation's MPEG-4 source reads the result back (verified by the export tests).
/// </summary>
internal static class QuickTimeBranding
{
    /// <summary>The QuickTime brand.</summary>
    public const string Brand = "qt  ";

    /// <summary>Rebrands a file in place.</summary>
    /// <param name="path">The MPEG-4 file.</param>
    /// <exception cref="InvalidDataException">The file does not start with an <c>ftyp</c> box that has a compatible-brand slot.</exception>
    public static void Apply(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Span<byte> header = stackalloc byte[20];
        stream.ReadExactly(header);
        var size = BinaryPrimitives.ReadUInt32BigEndian(header);
        if (Encoding.ASCII.GetString(header.Slice(4, 4)) != "ftyp" || size < 20)
        {
            throw new InvalidDataException("The movie does not start with an 'ftyp' box with compatible brands.");
        }

        Encoding.ASCII.GetBytes(Brand, header.Slice(8, 4));
        BinaryPrimitives.WriteUInt32BigEndian(header.Slice(12, 4), 0x00000200);
        Encoding.ASCII.GetBytes(Brand, header.Slice(16, 4));
        stream.Position = 0;
        stream.Write(header);
    }

    /// <summary>Reads the major brand of an ISO BMFF file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The major brand, or <see langword="null"/> when the file does not start with <c>ftyp</c>.</returns>
    public static string? ReadMajorBrand(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[12];
        if (stream.ReadAtLeast(header, 12, throwOnEndOfStream: false) < 12 || Encoding.ASCII.GetString(header.Slice(4, 4)) != "ftyp")
        {
            return null;
        }

        return Encoding.ASCII.GetString(header.Slice(8, 4));
    }
}
