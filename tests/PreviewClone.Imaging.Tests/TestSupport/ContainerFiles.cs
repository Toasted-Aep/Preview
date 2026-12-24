using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace PreviewClone.Imaging.Tests.TestSupport;

/// <summary>
/// Writes picture files byte by byte that hold more than one plain picture: layers, extra channels, further pictures, a video.
/// The encoders of the App cannot write those, and a file made by them would only test them against themselves.
/// </summary>
internal static class ContainerFiles
{
    public const int Width = 16;
    public const int Height = 12;

    private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>One layer of a PSD file.</summary>
    /// <param name="Name">The name.</param>
    /// <param name="Mask">Whether it has a layer mask.</param>
    /// <param name="Opacity">The opacity.</param>
    /// <param name="Blend">The four letters of the blend mode.</param>
    /// <param name="ExtraKey">The key of an additional information block (such as TySh for a text), or <see langword="null"/>.</param>
    /// <param name="Overhang">How many pixels the layer reaches over the canvas on the right.</param>
    /// <param name="Hidden">Whether the layer is hidden.</param>
    public sealed record PsdLayer(string Name, bool Mask = false, byte Opacity = 255, string Blend = "norm", string? ExtraKey = null, int Overhang = 0, bool Hidden = false);

    /// <summary>One tag of a TIFF file; <paramref name="Data"/> is in the byte order of the file.</summary>
    public sealed record TiffTag(ushort Id, ushort Type, uint Count, byte[] Data);

    // ---- Photoshop --------------------------------------------------------------------------------------------------------

    public static byte[] Psd(
        IReadOnlyList<PsdLayer>? layers = null,
        int depth = 8,
        int extraChannels = 0,
        short mode = 3,
        bool firstExtraIsTransparency = false,
        string? layerBlock = null,
        params (ushort Id, byte[] Data)[] resources)
    {
        var bytes = depth / 8;
        var colors = mode switch { 1 or 2 or 8 => 1, 4 => 4, _ => 3 };
        using var file = new MemoryStream();
        file.Write("8BPS"u8);
        U16(file, 1);
        file.Write(new byte[6]);
        U16(file, (ushort)(colors + extraChannels));
        U32(file, Height);
        U32(file, Width);
        U16(file, (ushort)depth);
        U16(file, (ushort)mode);
        U32(file, 0);
        var resourceBytes = PsdResources([.. resources]);
        U32(file, (uint)resourceBytes.Length);
        file.Write(resourceBytes);

        using var section = new MemoryStream();
        var layerInfo = layers is { Count: > 0 } ? PsdLayers(layers, bytes, colors, firstExtraIsTransparency) : [];
        if (layerBlock is null)
        {
            U32(section, (uint)layerInfo.Length);
            section.Write(layerInfo);
            U32(section, 0); // global layer mask
        }
        else
        {
            U32(section, 0);
            U32(section, 0);
            section.Write("8BIM"u8);
            section.Write(Encoding.ASCII.GetBytes(layerBlock));
            U32(section, (uint)layerInfo.Length);
            section.Write(layerInfo);
        }

        U32(file, layers is null && layerBlock is null ? 0 : (uint)section.Length);
        if (layers is not null || layerBlock is not null)
        {
            file.Write(section.ToArray());
        }

        U16(file, 0); // not compressed
        for (var c = 0; c < colors + extraChannels; c++)
        {
            for (var i = 0; i < Width * Height; i++)
            {
                var v = (byte)(c >= colors ? (i % Width < Width / 2 ? 255 : 40) : (i * 7) + (c * 40));
                for (var b = 0; b < bytes; b++)
                {
                    file.WriteByte(v);
                }
            }
        }

        return file.ToArray();
    }

    /// <summary>The image resource block of a PSD file (also the payload of a Photoshop segment in a JPEG).</summary>
    public static byte[] PsdResources(params (ushort Id, byte[] Data)[] resources)
    {
        using var block = new MemoryStream();
        foreach (var (id, data) in resources)
        {
            block.Write("8BIM"u8);
            U16(block, id);
            U16(block, 0); // empty name
            U32(block, (uint)data.Length);
            block.Write(data);
            if (data.Length % 2 != 0)
            {
                block.WriteByte(0);
            }
        }

        return block.ToArray();
    }

    /// <summary>The resource with the names of the extra channels.</summary>
    public static (ushort Id, byte[] Data) PsdChannelNames(params string[] names)
        => (1006, names.SelectMany(n => new[] { (byte)n.Length }.Concat(Encoding.ASCII.GetBytes(n))).ToArray());

    private static byte[] PsdLayers(IReadOnlyList<PsdLayer> layers, int bytes, int colors, bool transparency)
    {
        using var info = new MemoryStream();
        U16(info, unchecked((ushort)(transparency ? -layers.Count : layers.Count)));
        foreach (var layer in layers)
        {
            var width = Width + layer.Overhang;
            var plane = (uint)(2 + (width * Height * bytes));
            U32(info, 0);
            U32(info, 0);
            U32(info, Height);
            U32(info, (uint)width);
            short[] channels = [-1, .. Enumerable.Range(0, colors).Select(c => (short)c), .. layer.Mask ? new short[] { -2 } : []];
            U16(info, (ushort)channels.Length);
            foreach (var channel in channels)
            {
                U16(info, unchecked((ushort)channel));
                U32(info, channel == -2 ? (uint)(2 + (Width * Height * bytes)) : plane);
            }

            info.Write("8BIM"u8);
            info.Write(Encoding.ASCII.GetBytes(layer.Blend));
            info.WriteByte(layer.Opacity);
            info.WriteByte(0);
            info.WriteByte((byte)(layer.Hidden ? 2 : 0));
            info.WriteByte(0);
            using var extra = new MemoryStream();
            if (layer.Mask)
            {
                U32(extra, 20);
                U32(extra, 0);
                U32(extra, 0);
                U32(extra, Height);
                U32(extra, Width);
                extra.Write([0, 0, 0, 0]);
            }
            else
            {
                U32(extra, 0);
            }

            U32(extra, 0); // blending ranges
            var name = Encoding.ASCII.GetBytes(layer.Name);
            extra.WriteByte((byte)name.Length);
            extra.Write(name);
            while (extra.Length % 4 != 0)
            {
                extra.WriteByte(0);
            }

            extra.Write("8BIMlyid"u8);
            U32(extra, 4);
            U32(extra, 7);
            if (layer.ExtraKey is { } key)
            {
                extra.Write("8BIM"u8);
                extra.Write(Encoding.ASCII.GetBytes(key));
                U32(extra, 4);
                U32(extra, 0);
            }

            U32(info, (uint)extra.Length);
            info.Write(extra.ToArray());
        }

        foreach (var layer in layers)
        {
            for (var c = 0; c < 1 + colors + (layer.Mask ? 1 : 0); c++)
            {
                U16(info, 0);
                var count = (c == 1 + colors ? Width : Width + layer.Overhang) * Height * bytes;
                info.Write(Enumerable.Repeat((byte)(c == 0 ? 255 : 60 * c), count).ToArray());
            }
        }

        while (info.Length % 4 != 0)
        {
            info.WriteByte(0);
        }

        return info.ToArray();
    }

    // ---- TIFF ------------------------------------------------------------------------------------------------------------

    /// <summary>A TIFF file with one uncompressed page and more tags.</summary>
    public static byte[] Tiff(bool bigEndian, int samples, ushort photometric, params TiffTag[] tags) => TiffPages(bigEndian, samples, photometric, 8, tags);

    /// <summary>A TIFF file with one uncompressed 8-bit (or 16-bit or 32-bit floating-point) page per item of <paramref name="pages"/>, which holds more tags.</summary>
    public static byte[] TiffPages(bool bigEndian, int samples, ushort photometric, int bits, params TiffTag[][] pages)
    {
        using var file = new MemoryStream();
        file.Write(bigEndian ? "MM\0*"u8 : "II*\0"u8);
        var next = 4;
        file.Write(new byte[4]);
        foreach (var extra in pages)
        {
            var strip = (uint)file.Length;
            for (var i = 0; i < Width * Height * samples; i++)
            {
                var value = (i % 97) / 96f;
                file.Write(bits switch
                {
                    32 => T32(bigEndian, BitConverter.SingleToUInt32Bits(value)),
                    16 => T16(bigEndian, BitConverter.HalfToUInt16Bits((Half)value)),
                    _ => [(byte)(i * 5)],
                });
            }

            var length = (uint)file.Length - strip;
            TiffTag[] tags =
            [
                Shorts(256, bigEndian, Width), Shorts(257, bigEndian, Height),
                Shorts(258, bigEndian, Enumerable.Repeat((ushort)bits, samples).ToArray()), Shorts(259, bigEndian, 1),
                Shorts(262, bigEndian, photometric), new(273, 4, 1, T32(bigEndian, strip)), Shorts(277, bigEndian, (ushort)samples),
                Shorts(278, bigEndian, Height), new(279, 4, 1, T32(bigEndian, length)), Shorts(284, bigEndian, 1),
                Shorts(339, bigEndian, Enumerable.Repeat((ushort)(bits > 8 ? 3 : 1), samples).ToArray()),
            ];
            next = WriteIfd(file, bigEndian, next, [.. tags.Where(t => extra.All(e => e.Id != t.Id)), .. extra]);
        }

        return file.ToArray();
    }

    /// <summary>Writes a directory at the end of the file, links it at <paramref name="link"/> and returns where the next one is linked.</summary>
    public static int WriteIfd(MemoryStream file, bool bigEndian, int link, IEnumerable<TiffTag> tags)
    {
        var sorted = tags.OrderBy(t => t.Id).ToArray();
        var offsets = new List<byte[]>();
        foreach (var tag in sorted)
        {
            if (file.Length % 2 != 0)
            {
                file.WriteByte(0);
            }

            offsets.Add(tag.Data.Length <= 4 ? [.. tag.Data, .. new byte[4 - tag.Data.Length]] : T32(bigEndian, (uint)file.Length));
            if (tag.Data.Length > 4)
            {
                file.Write(tag.Data);
            }
        }

        if (file.Length % 2 != 0)
        {
            file.WriteByte(0);
        }

        var start = (uint)file.Length;
        file.Write(T16(bigEndian, (ushort)sorted.Length));
        for (var i = 0; i < sorted.Length; i++)
        {
            file.Write(T16(bigEndian, sorted[i].Id));
            file.Write(T16(bigEndian, sorted[i].Type));
            file.Write(T32(bigEndian, sorted[i].Count));
            file.Write(offsets[i]);
        }

        var next = (int)file.Length;
        file.Write(new byte[4]);
        if (link >= 0)
        {
            file.Position = link;
            file.Write(T32(bigEndian, start));
            file.Position = file.Length;
        }

        return next;
    }

    public static TiffTag Shorts(ushort id, bool bigEndian, params ushort[] values) => new(id, 3, (uint)values.Length, values.SelectMany(v => T16(bigEndian, v)).ToArray());

    public static TiffTag Text(ushort id, string text) => new(id, 2, (uint)text.Length + 1, [.. Encoding.ASCII.GetBytes(text), 0]);

    public static TiffTag Blob(ushort id, byte[] data) => new(id, 7, (uint)data.Length, data);

    /// <summary>The Photoshop document data block with the layers of a TIFF file.</summary>
    public static byte[] TiffPhotoshopLayers(string key = "Layr")
    {
        using var block = new MemoryStream();
        block.Write("Adobe Photoshop Document Data Block\0"u8);
        block.Write("8BIM"u8);
        block.Write(Encoding.ASCII.GetBytes(key));
        var layers = PsdLayers([new PsdLayer("One"), new PsdLayer("Two")], 1, 3, transparency: false);
        U32(block, (uint)layers.Length);
        block.Write(layers);
        return block.ToArray();
    }

    // ---- JPEG ------------------------------------------------------------------------------------------------------------

    /// <summary>Inserts marker segments after the first bytes of a JPEG file.</summary>
    public static byte[] WithSegments(byte[] jpeg, params (byte Marker, byte[] Payload)[] segments)
        => [.. jpeg[..2], .. segments.SelectMany(s => new byte[] { 0xFF, s.Marker, (byte)((s.Payload.Length + 2) >> 8), (byte)(s.Payload.Length + 2) }.Concat(s.Payload)), .. jpeg[2..]];

    /// <summary>A JPEG with a second picture behind it that is listed in a Multi-Picture (MPF) directory.</summary>
    /// <param name="jpeg">The first picture.</param>
    /// <param name="second">The second picture.</param>
    /// <param name="type">Its type (0x010001 a preview, 0x020001 a panorama part, 0 undefined).</param>
    public static byte[] MultiPicture(byte[] jpeg, byte[] second, uint type)
    {
        const int Payload = 4 + 8 + 2 + (3 * 12) + 4 + 32;
        var primary = jpeg.Length + 4 + Payload;
        using var mpf = new MemoryStream();
        mpf.Write("MPF\0II*\0"u8);
        mpf.Write(T32(false, 8));
        mpf.Write(T16(false, 3));
        mpf.Write([.. T16(false, 0xB000), .. T16(false, 7), .. T32(false, 4), .. "0100"u8]);
        mpf.Write([.. T16(false, 0xB001), .. T16(false, 4), .. T32(false, 1), .. T32(false, 2)]);
        mpf.Write([.. T16(false, 0xB002), .. T16(false, 7), .. T32(false, 32), .. T32(false, 8 + 2 + 36 + 4)]);
        mpf.Write(T32(false, 0));
        mpf.Write([.. T32(false, 0x20030000), .. T32(false, (uint)primary), .. T32(false, 0), .. T32(false, 0)]);
        const int TiffStart = 2 + 4 + 4;
        mpf.Write([.. T32(false, type), .. T32(false, (uint)second.Length), .. T32(false, (uint)(primary - TiffStart)), .. T32(false, 0)]);
        return [.. WithSegments(jpeg, (0xE2, mpf.ToArray())), .. second];
    }

    /// <summary>The first bytes of an MP4 video, followed by data.</summary>
    public static byte[] Mp4(int size = 4000)
    {
        using var video = new MemoryStream();
        U32(video, 24);
        video.Write("ftypmp42\0\0\0\0mp42isom"u8);
        U32(video, (uint)size);
        video.Write("mdat"u8);
        video.Write(Enumerable.Range(0, size - 8).Select(i => (byte)(i * 31)).ToArray());
        return video.ToArray();
    }

    // ---- PNG -------------------------------------------------------------------------------------------------------------

    /// <summary>Inserts chunks before the picture data of a PNG file, and others after it.</summary>
    public static byte[] WithChunks(byte[] png, (string Type, byte[] Data)[] before, params (string Type, byte[] Data)[] after)
    {
        using var file = new MemoryStream();
        file.Write(PngSignature);
        var inserted = false;
        foreach (var (type, data) in Chunks(png))
        {
            if (type == "IDAT" && !inserted)
            {
                Array.ForEach(before, c => file.Write(Chunk(c.Type, c.Data)));
                inserted = true;
            }

            if (type == "IEND")
            {
                Array.ForEach(after, c => file.Write(Chunk(c.Type, c.Data)));
            }

            file.Write(Chunk(type, data));
        }

        return file.ToArray();
    }

    public static List<(string Type, byte[] Data)> Chunks(byte[] png)
    {
        var chunks = new List<(string, byte[])>();
        for (var at = 8; at + 12 <= png.Length;)
        {
            var length = (int)BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            chunks.Add((Encoding.ASCII.GetString(png, at + 4, 4), png[(at + 8)..(at + 8 + length)]));
            at += 12 + length;
        }

        return chunks;
    }

    /// <summary>An animated PNG: the plain picture is its first frame, a second one follows.</summary>
    public static byte[] AnimatedPng(byte[] png)
    {
        byte[] Frame(uint sequence) => [.. B32(sequence), .. B32(Width), .. B32(Height), .. B32(0), .. B32(0), 0, 10, 0, 100, 0, 0];
        var picture = Chunks(png).Where(c => c.Type == "IDAT").SelectMany(c => c.Data).ToArray();
        return WithChunks(png, [("acTL", [.. B32(2), .. B32(0)]), ("fcTL", Frame(0))], ("fcTL", Frame(1)), ("fdAT", [.. B32(2), .. picture]));
    }

    private static byte[] Chunk(string type, byte[] data)
    {
        byte[] body = [.. Encoding.ASCII.GetBytes(type), .. data];
        var crc = 0xFFFFFFFFu;
        foreach (var b in body)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++)
            {
                crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
            }
        }

        return [.. B32((uint)data.Length), .. body, .. B32(crc ^ 0xFFFFFFFFu)];
    }

    // ---- OpenEXR ---------------------------------------------------------------------------------------------------------

    /// <summary>An uncompressed OpenEXR file with the given channels (0 = 32-bit integer, 1 = half, 2 = float).</summary>
    public static byte[] Exr(params (string Name, int Type)[] channels)
    {
        var sorted = channels.OrderBy(c => c.Name, StringComparer.Ordinal).ToArray();
        using var file = new MemoryStream();
        file.Write([0x76, 0x2F, 0x31, 0x01, 2, 0, 0, 0]);
        using var list = new MemoryStream();
        foreach (var (name, type) in sorted)
        {
            list.Write([.. Encoding.ASCII.GetBytes(name), 0, .. L32(type), 0, 0, 0, 0, .. L32(1), .. L32(1)]);
        }

        list.WriteByte(0);
        byte[] window = [.. L32(0), .. L32(0), .. L32(Width - 1), .. L32(Height - 1)];
        Attribute("channels", "chlist", list.ToArray());
        Attribute("compression", "compression", [0]);
        Attribute("dataWindow", "box2i", window);
        Attribute("displayWindow", "box2i", window);
        Attribute("lineOrder", "lineOrder", [0]);
        Attribute("pixelAspectRatio", "float", BitConverter.GetBytes(1f));
        Attribute("screenWindowCenter", "v2f", new byte[8]);
        Attribute("screenWindowWidth", "float", BitConverter.GetBytes(1f));
        file.WriteByte(0);
        var row = sorted.Sum(c => (c.Type == 1 ? 2 : 4) * Width);
        var data = file.Length + (8 * Height);
        for (var y = 0; y < Height; y++)
        {
            file.Write(BitConverter.GetBytes((ulong)(data + (y * (8 + row)))));
        }

        for (var y = 0; y < Height; y++)
        {
            file.Write([.. L32(y), .. L32(row)]);
            foreach (var (_, type) in sorted)
            {
                for (var x = 0; x < Width; x++)
                {
                    var v = (x + 1f) / Width;
                    file.Write(type == 1 ? BitConverter.GetBytes((Half)v) : type == 2 ? BitConverter.GetBytes(v) : BitConverter.GetBytes((uint)x));
                }
            }
        }

        return file.ToArray();

        void Attribute(string name, string type, byte[] value) => file.Write([.. Encoding.ASCII.GetBytes(name), 0, .. Encoding.ASCII.GetBytes(type), 0, .. L32(value.Length), .. value]);
    }

    // ---- DirectDraw Surface --------------------------------------------------------------------------------------------

    /// <summary>A DXT1 texture of 16 × 16 pixels.</summary>
    /// <param name="mips">The number of mip levels.</param>
    /// <param name="cube">Whether it has the six faces of a cube map.</param>
    /// <param name="slices">The array size (over 1: with a DX10 header).</param>
    public static byte[] Dds(int mips = 1, bool cube = false, int slices = 1)
    {
        using var file = new MemoryStream();
        file.Write("DDS "u8);
        uint[] header = new uint[31];
        header[0] = 124;
        header[1] = 0x1 | 0x2 | 0x4 | 0x1000 | 0x80000 | (mips > 1 ? 0x20000u : 0);
        header[2] = header[3] = 16;
        header[4] = 128;
        header[6] = (uint)mips;
        header[18] = 32;
        header[19] = 4;
        header[20] = slices > 1 ? 0x30315844u : 0x31545844u; // DX10 or DXT1
        header[26] = 0x1000 | (mips > 1 || cube ? 0x8u : 0) | (mips > 1 ? 0x400000u : 0);
        header[27] = cube ? 0xFE00u : 0;
        foreach (var value in header)
        {
            file.Write(T32(false, value));
        }

        if (slices > 1)
        {
            foreach (var value in new uint[] { 71, 3, 0, (uint)slices, 0 })
            {
                file.Write(T32(false, value));
            }
        }

        for (var picture = 0; picture < slices * (cube ? 6 : 1); picture++)
        {
            for (var level = 0; level < mips; level++)
            {
                var blocks = Math.Max(1, (16 >> level) / 4);
                for (var i = 0; i < blocks * blocks; i++)
                {
                    file.Write([0x00, 0xF8, 0x1F, 0x00, (byte)(i * 17), 0x55, 0xAA, (byte)picture]);
                }
            }
        }

        return file.ToArray();
    }

    // ---- Bytes -----------------------------------------------------------------------------------------------------------

    public static byte[] Deflate(byte[] data)
    {
        using var output = new MemoryStream();
        using (var z = new ZLibStream(output, CompressionLevel.Fastest))
        {
            z.Write(data);
        }

        return output.ToArray();
    }

    public static byte[] T16(bool bigEndian, ushort value) => bigEndian ? [(byte)(value >> 8), (byte)value] : [(byte)value, (byte)(value >> 8)];

    public static byte[] T32(bool bigEndian, uint value) => bigEndian ? B32(value) : L32(unchecked((int)value));

    private static byte[] B32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];

    private static byte[] L32(int value) => BitConverter.GetBytes(value);

    private static void U16(Stream s, ushort value) => s.Write(T16(true, value));

    private static void U32(Stream s, uint value) => s.Write(B32(value));
}
