using System.Buffers.Binary;
using System.Text;

namespace PreviewClone.Scene3D.Export.Heif;

/// <summary>One ISO base media file format box located in a byte buffer.</summary>
/// <param name="Type">The four-character box type.</param>
/// <param name="Offset">The offset of the box header.</param>
/// <param name="HeaderSize">The header size (8, or 16 with a 64-bit size).</param>
/// <param name="Size">The total box size.</param>
internal readonly record struct IsoBox(string Type, int Offset, int HeaderSize, int Size)
{
    /// <summary>Gets the offset of the box content.</summary>
    public int ContentOffset => Offset + HeaderSize;

    /// <summary>Gets the content length.</summary>
    public int ContentLength => Size - HeaderSize;

    /// <summary>Gets the offset just past the box.</summary>
    public int End => Offset + Size;
}

/// <summary>Bounds-checked ISO BMFF (ISO/IEC 14496-12) box parsing over an in-memory file.</summary>
internal static class IsoBmff
{
    /// <summary>Lists the boxes in <c>[start, end)</c>.</summary>
    /// <param name="data">The file bytes.</param>
    /// <param name="start">The first box offset.</param>
    /// <param name="end">The end of the container.</param>
    /// <returns>The boxes in order.</returns>
    /// <exception cref="InvalidDataException">A box header is truncated or a size is out of bounds.</exception>
    public static List<IsoBox> ReadBoxes(ReadOnlySpan<byte> data, int start, int end)
    {
        if (start < 0 || end > data.Length || start > end)
        {
            throw new InvalidDataException("The box range is outside the file.");
        }

        var boxes = new List<IsoBox>();
        var offset = start;
        while (offset < end)
        {
            if (end - offset < 8)
            {
                throw new InvalidDataException($"Truncated box header at offset {offset}.");
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(data[offset..]);
            var type = Encoding.ASCII.GetString(data.Slice(offset + 4, 4));
            var header = 8;
            if (size == 1)
            {
                if (end - offset < 16)
                {
                    throw new InvalidDataException($"Truncated 64-bit box header at offset {offset}.");
                }

                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data[(offset + 8)..]);
                header = 16;
            }
            else if (size == 0)
            {
                size = end - offset;
            }

            if (size < header || size > end - offset)
            {
                throw new InvalidDataException($"Box '{type}' at offset {offset} has an invalid size {size}.");
            }

            boxes.Add(new IsoBox(type, offset, header, (int)size));
            offset += (int)size;
        }

        return boxes;
    }

    /// <summary>Returns the first box of a type in <c>[start, end)</c>, or <see langword="null"/>.</summary>
    public static IsoBox? Find(ReadOnlySpan<byte> data, int start, int end, string type)
    {
        foreach (var box in ReadBoxes(data, start, end))
        {
            if (box.Type == type)
            {
                return box;
            }
        }

        return null;
    }

    /// <summary>Returns the first box of a type inside a container box (skipping <paramref name="skip"/> content bytes).</summary>
    public static IsoBox? FindChild(ReadOnlySpan<byte> data, IsoBox parent, string type, int skip = 0)
        => Find(data, parent.ContentOffset + skip, parent.End, type);

    /// <summary>Returns the first box of a type inside a container box, or throws.</summary>
    public static IsoBox RequireChild(ReadOnlySpan<byte> data, IsoBox parent, string type, int skip = 0)
        => FindChild(data, parent, type, skip) ?? throw new InvalidDataException($"Box '{parent.Type}' has no '{type}' box.");

    /// <summary>Reads a big-endian UInt16 with a bounds check.</summary>
    public static ushort U16(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(Slice(data, offset, 2));

    /// <summary>Reads a big-endian UInt32 with a bounds check.</summary>
    public static uint U32(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(Slice(data, offset, 4));

    /// <summary>Reads a big-endian UInt64 with a bounds check.</summary>
    public static ulong U64(ReadOnlySpan<byte> data, int offset) => BinaryPrimitives.ReadUInt64BigEndian(Slice(data, offset, 8));

    /// <summary>Reads a four-character code.</summary>
    public static string FourCC(ReadOnlySpan<byte> data, int offset) => Encoding.ASCII.GetString(Slice(data, offset, 4));

    /// <summary>Reads a NUL-terminated UTF-8 string that ends before <paramref name="end"/>; advances <paramref name="offset"/>.</summary>
    public static string CString(ReadOnlySpan<byte> data, ref int offset, int end)
    {
        var limit = Math.Min(end, data.Length);
        var start = offset;
        while (offset < limit && data[offset] != 0)
        {
            offset++;
        }

        var text = Encoding.UTF8.GetString(data[start..offset]);
        offset = Math.Min(offset + 1, limit);
        return text;
    }

    /// <summary>Returns a bounds-checked slice.</summary>
    public static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> data, long offset, long length)
    {
        if (offset < 0 || length < 0 || offset + length > data.Length)
        {
            throw new InvalidDataException($"Read of {length} bytes at offset {offset} is outside the file.");
        }

        return data.Slice((int)offset, (int)length);
    }
}

/// <summary>Writes ISO BMFF boxes (big-endian) into memory; box sizes are patched when a box closes.</summary>
internal sealed class IsoBoxWriter
{
    private readonly MemoryStream _stream = new();

    /// <summary>Gets the current length.</summary>
    public int Length => (int)_stream.Length;

    /// <summary>Writes a box.</summary>
    /// <param name="type">The four-character type.</param>
    /// <param name="body">Writes the content.</param>
    public void Box(string type, Action<IsoBoxWriter> body)
    {
        var start = _stream.Position;
        U32(0);
        FourCC(type);
        body(this);
        var end = _stream.Position;
        _stream.Position = start;
        U32(checked((uint)(end - start)));
        _stream.Position = end;
    }

    /// <summary>Writes a full box (version and flags first).</summary>
    /// <param name="type">The four-character type.</param>
    /// <param name="version">The version.</param>
    /// <param name="flags">The 24-bit flags.</param>
    /// <param name="body">Writes the content after version and flags.</param>
    public void FullBox(string type, byte version, uint flags, Action<IsoBoxWriter> body)
        => Box(type, w =>
        {
            w.U32(((uint)version << 24) | (flags & 0xFFFFFF));
            body(w);
        });

    /// <summary>Writes a byte.</summary>
    public void U8(byte value) => _stream.WriteByte(value);

    /// <summary>Writes a big-endian UInt16.</summary>
    public void U16(ushort value)
    {
        Span<byte> buffer = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
        _stream.Write(buffer);
    }

    /// <summary>Writes a big-endian UInt32.</summary>
    public void U32(uint value)
    {
        Span<byte> buffer = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(buffer, value);
        _stream.Write(buffer);
    }

    /// <summary>Writes a four-character code.</summary>
    public void FourCC(string code)
    {
        if (code.Length != 4)
        {
            throw new ArgumentException("A four-character code is required.", nameof(code));
        }

        Span<byte> buffer = stackalloc byte[4];
        Encoding.ASCII.GetBytes(code, buffer);
        _stream.Write(buffer);
    }

    /// <summary>Writes raw bytes.</summary>
    public void Bytes(ReadOnlySpan<byte> bytes) => _stream.Write(bytes);

    /// <summary>Writes a NUL-terminated UTF-8 string.</summary>
    public void CString(string text)
    {
        _stream.Write(Encoding.UTF8.GetBytes(text));
        _stream.WriteByte(0);
    }

    /// <summary>Returns the written bytes.</summary>
    public byte[] ToArray() => _stream.ToArray();
}
