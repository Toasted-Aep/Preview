using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PreviewClone.QuickLook.Content;
using Xunit;

namespace PreviewClone.QuickLook.Tests;

/// <summary>What Quick Look reads from font files. The fonts are written here; the web font is a repacked font of Windows.</summary>
public sealed class FontReaderTests
{
    private const int English = 0x409;
    private const int German = 0x407;

    [Fact]
    public void A_font_tells_its_names_weight_and_glyphs()
    {
        var font = Assert.Single(FontReader.Describe(Font(
            weight: 700,
            isItalic: true,
            characters: "ABCabc",
            (3, German, 1, "Prüfschrift"),
            (3, English, 1, "Test Family"),
            (3, English, 2, "Bold Italic"),
            (3, English, 4, "Test Family Bold Italic"),
            (3, English, 5, "Version 1.5"),
            (3, English, 8, "A maker"),
            (3, English, 0, "Nobody")), TestContext.Current.CancellationToken));

        Assert.Equal(("Test Family", "Bold Italic", "Test Family Bold Italic"), (font.Family, font.Style, font.FullName));
        Assert.Equal((700, true, 42), (font.Weight, font.IsItalic, font.Glyphs));
        Assert.Equal(("Version 1.5", "A maker", "Nobody"), (font.Version, font.Maker, font.Copyright));
        Assert.True(font.HasLatin);
        Assert.Empty(font.Sample);
    }

    [Fact]
    public void The_typographic_names_win_and_missing_ones_are_made_up()
    {
        var font = Assert.Single(FontReader.Describe(Font(300, false, "Aa", (3, English, 1, "Test Light"), (3, English, 2, "Regular"), (3, English, 16, "Test"), (3, English, 17, "Light")), TestContext.Current.CancellationToken));
        Assert.Equal(("Test", "Light", "Test Light"), (font.Family, font.Style, font.FullName));

        var nameless = Assert.Single(FontReader.Describe(Font(400, false, "Aa"), TestContext.Current.CancellationToken));
        Assert.Equal(("Unknown font", "Regular", "Unknown font Regular"), (nameless.Family, nameless.Style, nameless.FullName));

        var old = Assert.Single(FontReader.Describe(Font(400, false, "Aa", (1, 0, 1, "Old Mac")), TestContext.Current.CancellationToken));
        Assert.Equal("Old Mac", old.Family);
    }

    [Fact]
    public void A_symbol_font_shows_its_own_characters()
    {
        var font = Assert.Single(FontReader.Describe(Font(400, false, "\uE001\uE002\uE003", (3, English, 1, "Symbols")), TestContext.Current.CancellationToken));
        Assert.False(font.HasLatin);
        Assert.Equal("\uE001\uE002\uE003", font.Sample);
    }

    [Fact]
    public void A_collection_has_several_fonts()
    {
        byte[] first = Font(400, false, "Aa", (3, English, 1, "One")), second = Font(400, false, "Aa", (3, English, 1, "Two"));
        const int Header = 20;
        var data = new byte[Header + first.Length + second.Length];
        "ttcf"u8.CopyTo(data);
        U32(data, 4, 0x10000);
        U32(data, 8, 2);
        U32(data, 12, Header);
        U32(data, 16, (uint)(Header + first.Length));
        Move(first, Header).CopyTo(data, Header);
        Move(second, Header + first.Length).CopyTo(data, Header + first.Length);

        Assert.Equal(["One", "Two"], FontReader.Describe(data, TestContext.Current.CancellationToken).Select(f => f.Family));
    }

    [Fact]
    public void Damaged_files_are_refused_and_never_crash()
    {
        Assert.Throws<InvalidDataException>(() => FontReader.Describe([], TestContext.Current.CancellationToken));
        Assert.Throws<InvalidDataException>(() => FontReader.Describe(Encoding.ASCII.GetBytes("this is only a text, not a font"), TestContext.Current.CancellationToken));
        var font = Font(400, false, "ABCabc", (3, English, 1, "Test"));
        var random = new Random(5);
        for (var i = 0; i < 3000; i++)
        {
            var copy = font[..random.Next(1, font.Length + 1)];
            for (var n = random.Next(0, 4); n > 0; n--)
            {
                copy[random.Next(copy.Length)] = (byte)random.Next(256);
            }

            try
            {
                FontReader.Describe(copy, TestContext.Current.CancellationToken);
            }
            catch (InvalidDataException)
            {
                // Refused.
            }
        }
    }

    [Fact]
    public async Task A_web_font_is_unpacked()
    {
        var source = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "segoeui.ttf");
        Assert.SkipUnless(File.Exists(source), "This Windows has no Segoe UI.");
        var original = await File.ReadAllBytesAsync(source, TestContext.Current.CancellationToken);
        var path = Path.Combine(Path.GetTempPath(), $"PreviewClone-{Guid.NewGuid():N}.woff");
        try
        {
            await File.WriteAllBytesAsync(path, ToWoff(original), TestContext.Current.CancellationToken);
            Assert.True(FontReader.IsWebFont(await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken)));
            Assert.False(FontReader.IsWebFont(original));

            var unpacked = await FontReader.LoadAsync(path, TestContext.Current.CancellationToken);

            Assert.Equal(FontReader.Describe(original, TestContext.Current.CancellationToken)[0], FontReader.Describe(unpacked, TestContext.Current.CancellationToken)[0]);
            Assert.Equal("Segoe UI", FontReader.Describe(unpacked, TestContext.Current.CancellationToken)[0].Family);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static byte[] Font(int weight, bool isItalic, string characters, params (int Platform, int Language, int Id, string Text)[] names)
    {
        var os2 = new byte[96];
        U16(os2, 4, weight);
        U16(os2, 62, isItalic ? 1 : 0);
        var maxp = new byte[6];
        U16(maxp, 4, 42);
        (string Tag, byte[] Data)[] tables = [("OS/2", os2), ("cmap", Characters(characters)), ("maxp", maxp), ("name", Names(names))];
        var offset = 12 + (16 * tables.Length);
        var font = new byte[offset + tables.Sum(t => (t.Data.Length + 3) & ~3)];
        U32(font, 0, 0x10000);
        U16(font, 4, tables.Length);
        for (var i = 0; i < tables.Length; i++)
        {
            Encoding.ASCII.GetBytes(tables[i].Tag).CopyTo(font, 12 + (16 * i));
            U32(font, 12 + (16 * i) + 8, (uint)offset);
            U32(font, 12 + (16 * i) + 12, (uint)tables[i].Data.Length);
            tables[i].Data.CopyTo(font, offset);
            offset += (tables[i].Data.Length + 3) & ~3;
        }

        return font;
    }

    /// <summary>In a collection the tables are counted from the start of the file.</summary>
    private static byte[] Move(byte[] font, int by)
    {
        var moved = (byte[])font.Clone();
        for (var i = 0; i < BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4)); i++)
        {
            var at = 12 + (16 * i) + 8;
            U32(moved, at, BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(at)) + (uint)by);
        }

        return moved;
    }

    private static byte[] Names((int Platform, int Language, int Id, string Text)[] names)
    {
        var texts = new MemoryStream();
        var table = new byte[6 + (12 * names.Length)];
        U16(table, 2, names.Length);
        U16(table, 4, table.Length);
        for (var i = 0; i < names.Length; i++)
        {
            var (platform, language, id, text) = names[i];
            var bytes = (platform == 1 ? Encoding.Latin1 : Encoding.BigEndianUnicode).GetBytes(text);
            int[] record = [platform, platform == 3 ? 1 : 0, language, id, bytes.Length, (int)texts.Length];
            for (var n = 0; n < record.Length; n++)
            {
                U16(table, 6 + (12 * i) + (2 * n), record[n]);
            }

            texts.Write(bytes);
        }

        return [.. table, .. texts.ToArray()];
    }

    private static byte[] Characters(string characters)
    {
        // Format 4 with one segment for each character, and the last one that every such table has.
        var segments = characters.Order().Select(c => (int)c).Append(0xFFFF).ToArray();
        var table = new byte[12 + 16 + (8 * segments.Length)];
        U16(table, 2, 1);
        U16(table, 4, 3);
        U16(table, 6, 1);
        U32(table, 8, 12);
        U16(table, 12, 4);
        U16(table, 14, table.Length - 12);
        U16(table, 18, 2 * segments.Length);
        for (var i = 0; i < segments.Length; i++)
        {
            U16(table, 12 + 14 + (2 * i), segments[i]);
            U16(table, 12 + 16 + (2 * segments.Length) + (2 * i), segments[i]);
        }

        return table;
    }

    private static byte[] ToWoff(byte[] font)
    {
        var count = BinaryPrimitives.ReadUInt16BigEndian(font.AsSpan(4));
        var directory = new byte[44 + (20 * count)];
        var body = new MemoryStream();
        for (var i = 0; i < count; i++)
        {
            var entry = font.AsSpan(12 + (16 * i), 16);
            int offset = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[8..]), length = (int)BinaryPrimitives.ReadUInt32BigEndian(entry[12..]);
            var packed = new MemoryStream();
            using (var zlib = new ZLibStream(packed, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(font, offset, length);
            }

            var data = packed.Length < length ? packed.ToArray() : font[offset..(offset + length)];
            var at = 44 + (20 * i);
            entry[..4].CopyTo(directory.AsSpan(at));
            U32(directory, at + 4, (uint)(directory.Length + body.Length));
            U32(directory, at + 8, (uint)data.Length);
            U32(directory, at + 12, (uint)length);
            entry[4..8].CopyTo(directory.AsSpan(at + 16));
            body.Write(data);
            body.Write(new byte[-data.Length & 3]);
        }

        "wOFF"u8.CopyTo(directory);
        font.AsSpan(0, 4).CopyTo(directory.AsSpan(4));
        U32(directory, 8, (uint)(directory.Length + body.Length));
        U16(directory, 12, count);
        U32(directory, 16, (uint)(12 + (16 * count) + Enumerable.Range(0, count).Sum(i => (BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(12 + (16 * i) + 12)) + 3) & ~3u)));
        U16(directory, 20, 1);
        return [.. directory, .. body.ToArray()];
    }

    private static void U16(byte[] data, int offset, int value) => BinaryPrimitives.WriteUInt16BigEndian(data.AsSpan(offset), (ushort)value);

    private static void U32(byte[] data, int offset, uint value) => BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(offset), value);
}
