using System.Buffers.Binary;
using System.Text;

namespace PreviewClone.Imaging.Tests.TestSupport;

/// <summary>
/// A small, independent reader and writer for the parts of a PSD file that hold pixels, written from Adobe's "Photoshop File
/// Formats Specification": the header, the layers with their channels, and the merged image. A negative layer count says that
/// the first extra channel of the merged image is its transparency; the merged colours are then blended with white.
/// </summary>
internal sealed class PsdReference
{
    private readonly byte[] _data;
    private int _position;

    private PsdReference(byte[] data) => _data = data;

    /// <summary>A layer: its rectangle and its channels (-1 is transparency, 0.. are the colours).</summary>
    internal sealed record Layer(int Left, int Top, int Right, int Bottom, IReadOnlyDictionary<int, int[]> Channels);

    public int Width { get; private set; }

    public int Height { get; private set; }

    public int Depth { get; private set; }

    /// <summary>1 is gray, 3 is RGB, 4 is CMYK.</summary>
    public int Mode { get; private set; }

    /// <summary>The signed layer count, or <see langword="null"/> when the file has no layer section.</summary>
    public int? LayerCount { get; private set; }

    public List<Layer> Layers { get; } = [];

    /// <summary>The planes of the merged image, colours first.</summary>
    public List<int[]> Merged { get; } = [];

    /// <summary>Blends a plain colour with white the way the merged image stores it.</summary>
    public static int OverWhite(int color, int alpha, int depth)
    {
        long top = depth == 16 ? 65535 : 255;
        return (int)(((color * (long)alpha) + ((top - alpha) * top) + (top / 2)) / top);
    }

    /// <summary>Reads a file (raw samples only, which is what the App writes).</summary>
    public static PsdReference Read(byte[] data)
    {
        var psd = new PsdReference(data);
        psd.Parse();
        return psd;
    }

    /// <summary>Builds a file from planes.</summary>
    /// <param name="hasMergedData">Written into the version info resource; <see langword="false"/> means "saved without maximum compatibility".</param>
    public static byte[] Write(int width, int height, int depth, int mode, IReadOnlyList<int[]> merged, int? layerCount = null, IReadOnlyList<IReadOnlyDictionary<int, int[]>>? layers = null, bool? hasMergedData = null)
    {
        var file = new MemoryStream();
        file.Write("8BPS"u8);
        Put16(file, 1);
        file.Write(new byte[6]);
        Put16(file, merged.Count);
        Put32(file, height);
        Put32(file, width);
        Put16(file, depth);
        Put16(file, mode);
        Put32(file, 0);

        var resources = new MemoryStream();
        if (hasMergedData is { } merge)
        {
            resources.Write("8BIM"u8);
            Put16(resources, 1057);
            Put16(resources, 0);
            var info = new MemoryStream();
            Put32(info, 1);
            info.WriteByte(merge ? (byte)1 : (byte)0);
            Put32(info, 1);
            Put16(info, 'W');
            Put32(info, 1);
            Put16(info, 'R');
            Put32(info, 1);
            PutBlock(resources, info);
        }

        PutBlock(file, resources);
        if (layers is null)
        {
            Put32(file, 0);
        }
        else
        {
            var records = new MemoryStream();
            var pixels = new MemoryStream();
            Put16(records, layerCount ?? -layers.Count);
            foreach (var layer in layers)
            {
                Put32(records, 0);
                Put32(records, 0);
                Put32(records, height);
                Put32(records, width);
                Put16(records, layer.Count);
                foreach (var (id, plane) in layer)
                {
                    Put16(records, id);
                    Put32(records, 2 + (plane.Length * depth / 8));
                    Put16(pixels, 0);
                    PutPlane(pixels, plane, depth);
                }

                records.Write("8BIMnorm"u8);
                records.Write([255, 0, 0, 0]);
                Put32(records, 12);
                Put32(records, 0);
                Put32(records, 0);
                records.Write([1, (byte)'A', 0, 0]);
            }

            records.Write(pixels.ToArray());
            var section = new MemoryStream();
            PutBlock(section, records);
            Put32(section, 0);
            PutBlock(file, section);
        }

        Put16(file, 0);
        foreach (var plane in merged)
        {
            PutPlane(file, plane, depth);
        }

        return file.ToArray();
    }

    private static void Put16(MemoryStream stream, int value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    private static void Put32(MemoryStream stream, int value)
    {
        Put16(stream, value >> 16);
        Put16(stream, value);
    }

    private static void PutBlock(MemoryStream stream, MemoryStream content)
    {
        if (content.Length % 2 != 0)
        {
            content.WriteByte(0);
        }

        Put32(stream, (int)content.Length);
        stream.Write(content.ToArray());
    }

    private static void PutPlane(MemoryStream stream, int[] plane, int depth)
    {
        foreach (var value in plane)
        {
            if (depth == 16)
            {
                Put16(stream, value);
            }
            else
            {
                stream.WriteByte((byte)value);
            }
        }
    }

    private void Parse()
    {
        if (Encoding.ASCII.GetString(_data, 0, 4) != "8BPS" || BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(4)) != 1)
        {
            throw new InvalidDataException("Not a PSD file.");
        }

        _position = 12;
        var channels = Next16();
        Height = Next32();
        Width = Next32();
        Depth = Next16();
        Mode = Next16();
        SkipBlock();
        SkipBlock();
        var size = Next32();
        var end = _position + size;
        if (size > 0)
        {
            var infoSize = Next32();
            if (infoSize > 0)
            {
                ReadLayers();
            }
        }

        _position = end;
        if (Next16() != 0)
        {
            throw new InvalidDataException("The merged image is compressed.");
        }

        for (var i = 0; i < channels; i++)
        {
            Merged.Add(NextPlane(Width * Height));
        }

        if (_position != _data.Length)
        {
            throw new InvalidDataException($"{_data.Length - _position} bytes after the merged image.");
        }
    }

    private void ReadLayers()
    {
        var count = (short)Next16();
        LayerCount = count;
        var records = new List<(int Left, int Top, int Right, int Bottom, List<(int Id, int Length)> Channels)>();
        for (var i = 0; i < Math.Abs(count); i++)
        {
            int top = Next32(), left = Next32(), bottom = Next32(), right = Next32();
            var ids = new List<(int Id, int Length)>();
            var channelCount = Next16();
            for (var c = 0; c < channelCount; c++)
            {
                ids.Add(((short)Next16(), Next32()));
            }

            _position += 12; // signature, blend mode, opacity, clipping, flags, filler
            SkipBlock();
            records.Add((left, top, right, bottom, ids));
        }

        foreach (var record in records)
        {
            var planes = new Dictionary<int, int[]>();
            foreach (var (id, length) in record.Channels)
            {
                var start = _position;
                if (Next16() != 0)
                {
                    throw new InvalidDataException("A layer is compressed.");
                }

                planes[id] = NextPlane((record.Right - record.Left) * (record.Bottom - record.Top));
                _position = start + length;
            }

            Layers.Add(new Layer(record.Left, record.Top, record.Right, record.Bottom, planes));
        }
    }

    private int Next16()
    {
        var value = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_position));
        _position += 2;
        return value;
    }

    private int Next32()
    {
        var value = BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(_position));
        _position += 4;
        return value;
    }

    private void SkipBlock()
    {
        var size = Next32();
        _position += size;
    }

    private int[] NextPlane(int count)
    {
        var plane = new int[count];
        for (var i = 0; i < count; i++)
        {
            plane[i] = Depth == 16 ? Next16() : _data[_position++];
        }

        return plane;
    }
}
