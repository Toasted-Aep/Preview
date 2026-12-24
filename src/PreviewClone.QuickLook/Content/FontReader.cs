using System.Buffers.Binary;
using System.Text;
using Windows.Win32;
using Windows.Win32.Graphics.DirectWrite;

namespace PreviewClone.QuickLook.Content;

/// <summary>What a font file says about itself.</summary>
/// <param name="Family">The family.</param>
/// <param name="Style">The style, for example Bold Italic.</param>
/// <param name="FullName">Both together.</param>
/// <param name="Weight">The weight, from 100 to 900.</param>
/// <param name="IsItalic">Whether it is slanted.</param>
/// <param name="Glyphs">How many glyphs it has.</param>
/// <param name="Version">The version.</param>
/// <param name="Maker">Who made it.</param>
/// <param name="Copyright">The copyright notice.</param>
public sealed record FontDescription(string Family, string Style, string FullName, int Weight, bool IsItalic, int Glyphs, string Version, string Maker, string Copyright)
{
    /// <summary>Gets a value indicating whether it has Latin letters; symbol fonts have none.</summary>
    public bool HasLatin { get; init; } = true;

    /// <summary>Gets some characters of a font without Latin letters.</summary>
    public string Sample { get; init; } = string.Empty;
}

/// <summary>Reads font files. Web fonts (WOFF, WOFF2) are unpacked first.</summary>
public static class FontReader
{
    private const int LargestFile = 200 * 1024 * 1024;
    private const int MostRecords = 64;
    private const int MostCharacters = 200_000; // the usual plane has 65,536, and a font can describe it more than once

    /// <summary>Reads the fonts of a file; a collection has several.</summary>
    /// <param name="data">The file, unpacked.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The fonts.</returns>
    /// <exception cref="InvalidDataException">The file is no font.</exception>
    public static IReadOnlyList<FontDescription> Describe(byte[] data, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            if (Tag(data, 0) != "ttcf")
            {
                return [ReadFace(data, 0, ct)];
            }

            var count = Math.Min(64, U32(data, 8));
            return [.. Enumerable.Range(0, (int)count).Select(i => ReadFace(data, (int)U32(data, 12 + (4 * i)), ct))];
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or OverflowException)
        {
            throw new InvalidDataException("The font file is damaged.", ex);
        }
    }

    /// <summary>Reads a font file and unpacks it when it is a web font.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The font as TrueType or OpenType.</returns>
    public static async Task<byte[]> LoadAsync(string path, CancellationToken ct)
    {
        if (new FileInfo(path).Length > LargestFile)
        {
            throw new InvalidDataException("The font file is too large.");
        }

        var data = await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
        return IsWebFont(data) ? await Task.Run(() => Unpack(data), ct).ConfigureAwait(false) : data;
    }

    /// <summary>Returns whether the data is a web font.</summary>
    /// <param name="data">The file.</param>
    /// <returns><see langword="true"/> for WOFF and WOFF2.</returns>
    public static bool IsWebFont(byte[] data) => data is { Length: > 44 } && Tag(data, 0) is "wOFF" or "wOF2";

    /// <summary>Unpacks a web font with DirectWrite.</summary>
    /// <param name="data">The file.</param>
    /// <returns>The font as TrueType or OpenType.</returns>
    public static unsafe byte[] Unpack(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var id = typeof(IDWriteFactory5).GUID;
        PInvoke.DWriteCreateFactory(DWRITE_FACTORY_TYPE.DWRITE_FACTORY_TYPE_ISOLATED, &id, out var instance).ThrowOnFailure();
        var factory = (IDWriteFactory5)instance;
        IDWriteFontFileStream stream;
        fixed (byte* bytes = data)
        {
            factory.UnpackFontFile(Tag(data, 0) == "wOFF" ? DWRITE_CONTAINER_TYPE.DWRITE_CONTAINER_TYPE_WOFF : DWRITE_CONTAINER_TYPE.DWRITE_CONTAINER_TYPE_WOFF2, bytes, (uint)data.Length, out stream);
        }

        stream.GetFileSize(out var size);
        if (size > LargestFile)
        {
            throw new InvalidDataException("The font file is too large.");
        }

        void* start;
        void* context;
        stream.ReadFileFragment(&start, 0, size, &context);
        try
        {
            return new ReadOnlySpan<byte>(start, (int)size).ToArray();
        }
        finally
        {
            stream.ReleaseFileFragment(context);
        }
    }

    private static FontDescription ReadFace(byte[] data, int offset, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Tag(data, offset) is not ("OTTO" or "true" or "\0\u0001\0\0"))
        {
            throw new InvalidDataException("This is not a font.");
        }

        var tables = new Dictionary<string, (int Offset, int Length)>(StringComparer.Ordinal);
        for (var i = 0; i < U16(data, offset + 4); i++)
        {
            var entry = offset + 12 + (16 * i);
            tables[Tag(data, entry)] = (checked((int)U32(data, entry + 8)), checked((int)U32(data, entry + 12)));
        }

        var names = tables.TryGetValue("name", out var name) ? ReadNames(data, name.Offset) : [];
        var family = Name(16) ?? Name(1) ?? "Unknown font";
        var style = Name(17) ?? Name(2) ?? "Regular";
        var hasMetrics = tables.TryGetValue("OS/2", out var metrics);
        var characters = tables.TryGetValue("cmap", out var map) ? ReadCharacters(data, map.Offset) : [];
        var hasLatin = characters.Count == 0 || (characters.Contains('A') && characters.Contains('a'));
        return new FontDescription(
            family,
            style,
            Name(4) ?? $"{family} {style}",
            hasMetrics ? Math.Clamp((int)U16(data, metrics.Offset + 4), 1, 1000) : 400,
            hasMetrics && (U16(data, metrics.Offset + 62) & 1) != 0,
            tables.TryGetValue("maxp", out var most) ? U16(data, most.Offset + 4) : 0,
            Name(5) ?? string.Empty,
            Name(8) ?? Name(9) ?? string.Empty,
            Name(0) ?? string.Empty)
        {
            HasLatin = hasLatin,
            Sample = hasLatin ? string.Empty : string.Concat(characters.Where(c => c > 32 && !char.IsSurrogate((char)c)).Take(120).Select(c => (char)c)),
        };

        string? Name(int id) => names.TryGetValue(id, out var value) && value.Length > 0 ? value : null;
    }

    private static Dictionary<int, string> ReadNames(byte[] data, int table)
    {
        // English names of Windows are best, then any of Windows, then the ones of the old Macintosh.
        var names = new Dictionary<int, (int Rank, string Text)>();
        var count = U16(data, table + 2);
        var texts = table + U16(data, table + 4);
        for (var i = 0; i < count; i++)
        {
            var record = table + 6 + (12 * i);
            int platform = U16(data, record), language = U16(data, record + 4), id = U16(data, record + 6), length = U16(data, record + 8), offset = texts + U16(data, record + 10);
            if (id > 25 || platform is not (0 or 1 or 3))
            {
                continue;
            }

            var rank = platform == 3 ? language == 0x409 ? 0 : (language & 0x3FF) == 9 ? 1 : 3 : platform == 0 ? 2 : 4;
            if (!names.TryGetValue(id, out var known) || rank < known.Rank)
            {
                names[id] = (rank, (platform == 1 ? Encoding.Latin1 : Encoding.BigEndianUnicode).GetString(data, offset, length).Trim());
            }
        }

        return names.ToDictionary(n => n.Key, n => n.Value.Text);
    }

    /// <summary>Returns the characters of the font in the usual plane.</summary>
    private static SortedSet<int> ReadCharacters(byte[] data, int table)
    {
        var characters = new SortedSet<int>();
        var visited = 0;
        for (var i = 0; i < Math.Min(MostRecords, (int)U16(data, table + 2)); i++)
        {
            var record = table + 4 + (8 * i);
            var map = table + checked((int)U32(data, record + 4));
            if (U16(data, record) is not (0 or 3) || U16(data, map) != 4)
            {
                continue;
            }

            var segments = U16(data, map + 6) / 2;
            for (var s = 0; s < segments && visited < MostCharacters; s++)
            {
                int end = U16(data, map + 14 + (2 * s)), start = U16(data, map + 16 + (2 * segments) + (2 * s));
                for (var c = start; c <= end && c < 0xFFFF; c++)
                {
                    visited++;
                    characters.Add(c);
                }
            }
        }

        return characters;
    }

    private static string Tag(byte[] data, int offset) => Encoding.Latin1.GetString(data, offset, 4);

    private static ushort U16(byte[] data, int offset) => BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
}
