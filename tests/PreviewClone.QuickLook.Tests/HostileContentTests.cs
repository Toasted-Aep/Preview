using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using PreviewClone.QuickLook.Content;

namespace PreviewClone.QuickLook.Tests;

/// <summary>Files that are made to do harm, and ordinary ones with something unusual in them: each ends with an answer, soon and with little memory.</summary>
public sealed class HostileContentTests : IDisposable
{
    private const string W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private const string Rel = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string PackageRel = "http://schemas.openxmlformats.org/package/2006/relationships";
    private readonly string _folder = Directory.CreateTempSubdirectory("quicklook-hostile-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ------------------------------------------------------------ Word

    [Theory]
    [InlineData("ins")]
    [InlineData("customXml")]
    public async Task Elements_inside_each_other_without_end_are_refused(string name)
    {
        var path = Word($"{Repeat($"<w:{name}>", 100_000)}<w:p/>{Repeat($"</w:{name}>", 100_000)}");
        await Assert.ThrowsAsync<InvalidDataException>(() => WordReader.ReadAsync(path, Ct));
    }

    [Fact]
    public async Task More_elements_than_fit_in_memory_are_refused()
    {
        var path = Word(Repeat("<w:p/>", 5_000_000));
        Assert.True(new FileInfo(path).Length < 200_000);
        await Assert.ThrowsAsync<InvalidDataException>(() => WordReader.ReadAsync(path, Ct));
    }

    [Fact]
    public async Task Reading_ends_when_the_user_goes_on()
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(100);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WordReader.ReadAsync(Word(Repeat("<w:p/>", 3_900_000)), stop.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10));
    }

    [Theory]
    [InlineData("2000000000", "lowerLetter", "%1.", 41)]
    [InlineData("-100", "decimal", "%1.", 2)]
    [InlineData("0", "upperLetter", "%1.", 1)]
    [InlineData("3000", "decimal", "%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1%1", 64)]
    public async Task Numbers_of_lists_stay_short(string start, string format, string text, int longest)
    {
        var document = await WordReader.ReadAsync(Word(Item(1), $"<w:abstractNum w:abstractNumId=\"0\"><w:lvl w:ilvl=\"0\"><w:start w:val=\"{start}\"/><w:numFmt w:val=\"{format}\"/><w:lvlText w:val=\"{text}\"/></w:lvl></w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/></w:num>"), Ct);
        Assert.InRange(((FlowParagraph)document.Blocks[0]).Marker!.Length, 1, longest);
    }

    [Fact]
    public async Task A_list_begins_at_the_number_that_was_set()
    {
        const string Numbering = "<w:abstractNum w:abstractNumId=\"0\"><w:lvl w:ilvl=\"0\"><w:start w:val=\"1\"/><w:numFmt w:val=\"decimal\"/><w:lvlText w:val=\"%1.\"/></w:lvl></w:abstractNum><w:num w:numId=\"1\"><w:abstractNumId w:val=\"0\"/><w:lvlOverride w:ilvl=\"0\"><w:startOverride w:val=\"5\"/></w:lvlOverride></w:num>";
        var document = await WordReader.ReadAsync(Word(Item(1) + Item(1), Numbering), Ct);
        Assert.Equal(["5.", "6."], document.Blocks.Cast<FlowParagraph>().Select(p => p.Marker));
    }

    [Fact]
    public async Task A_picture_that_is_shown_often_is_kept_once()
    {
        const string Picture = "<w:p><w:r><w:drawing><wp:inline xmlns:wp=\"http://schemas.openxmlformats.org/drawingml/2006/wordprocessingDrawing\"><wp:extent cx=\"952500\" cy=\"952500\"/><a:blip xmlns:a=\"http://schemas.openxmlformats.org/drawingml/2006/main\" r:embed=\"rIdPicture\"/></wp:inline></w:drawing></w:r></w:p>";
        var document = await WordReader.ReadAsync(Word(Repeat(Picture, 300), relationships: $"<Relationship Id=\"rIdPicture\" Type=\"{Rel}/image\" Target=\"media/image1.png\"/>", extra: ("word/media/image1.png", SampleFiles.Png)), Ct);
        var pictures = document.Blocks.Cast<FlowParagraph>().Select(p => p.Runs.Single().Image!.Data).ToArray();
        Assert.Equal(300, pictures.Length);
        Assert.All(pictures, p => Assert.Same(pictures[0], p));
    }

    [Theory]
    [InlineData("https://www.exa mple.com")]
    [InlineData("http://[broken")]
    [InlineData("mailto:a@b.example, c@d.example")]
    public async Task One_mistyped_address_does_not_hide_the_document(string address)
    {
        var link = $"<Relationship Id=\"rIdLink\" Type=\"{Rel}/hyperlink\" Target=\"{address}\" TargetMode=\"External\"/>";
        var path = Word("<w:p><w:hyperlink r:id=\"rIdLink\"><w:r><w:t>a link</w:t></w:r></w:hyperlink></w:p>", relationships: link);
        var before = await File.ReadAllBytesAsync(path, Ct);
        var document = await WordReader.ReadAsync(path, Ct);
        Assert.Equal("a link", ((FlowParagraph)document.Blocks.Single()).Text);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));

        using var workbook = await Workbook.OpenAsync(Sheet("<row r=\"1\"><c r=\"A1\"><v>7</v></c></row>", relationships: link), Ct);
        Assert.Equal("7", (await workbook.ReadSheetAsync(0, Ct))[0, 0]!.Value.Text);
    }

    // ------------------------------------------------------------ spreadsheets

    [Fact]
    public async Task Rows_and_merged_cells_outside_of_a_sheet_are_left_out()
    {
        var path = Sheet(
            "<row r=\"2147483640\"><c><v>1</v></c></row><row r=\"1\"><c r=\"A1\"><v>2</v></c><c r=\"ZZZZZZZZZZZZ1\"><v>3</v></c></row><row r=\"0\"><c><v>4</v></c></row><row r=\"1048576\"><c r=\"XFD1048576\"><v>5</v></c></row>",
            merges: "<mergeCell ref=\"A3:B2147483640\"/><mergeCell ref=\"A0:A2\"/><mergeCell ref=\"C5:B4\"/><mergeCell ref=\"XFE1:XFF2\"/>");
        using var workbook = await Workbook.OpenAsync(path, Ct);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.Equal((1_048_576, 16_384), (sheet.RowCount, sheet.ColumnCount));
        Assert.Equal(("2", "5"), (sheet[0, 0]!.Value.Text, sheet[1_048_575, 16_383]!.Value.Text));
        Assert.Equal(new SheetRange(2, 0, 1_048_575, 1), sheet.Merged.Single());

        // Everything is selected: only the rows that exist are looked at.
        var clock = Stopwatch.StartNew();
        var text = sheet.GetText(new SheetRange(0, 0, sheet.RowCount - 1, sheet.ColumnCount - 1));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5));
        Assert.StartsWith("2" + Environment.NewLine, text, StringComparison.Ordinal);
        Assert.EndsWith("\t5", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Merged_cells_are_found_at_any_length()
    {
        var merges = "<mergeCell ref=\"A2:A5000\"/><mergeCell ref=\"C3:D4\"/>";
        using var workbook = await Workbook.OpenAsync(Sheet("<row r=\"5000\"><c r=\"A5000\"><v>1</v></c></row>", merges), Ct);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.Equal((4999, 0), (sheet.FindMerged(4999, 0)!.Value.LastRow, sheet.FindMerged(4999, 0)!.Value.Column));
        Assert.Null(sheet.FindMerged(5000, 0));
        var area = new MergedArea();
        area.Update(sheet, new SheetRange(4000, 0, 4050, 10));
        Assert.Equal(1, area[4025, 0]!.Value.Row);
        Assert.Null(area[4025, 1]);
        Assert.Null(area[2, 2]);
        area.Update(sheet, new SheetRange(0, 0, 9, 5));
        Assert.Equal((null, new SheetRange(2, 2, 3, 3), new SheetRange(1, 0, 4999, 0)), (area[1, 2], area[3, 3], area[9, 0]));
        area.Update(sheet, new SheetRange(0, 6, 9, 9));
        Assert.Null(area[3, 7]);
    }

    [Fact]
    public async Task One_strange_cell_or_format_does_not_take_the_others_with_it()
    {
        var path = Sheet(
            "<row r=\"1\"><c r=\"A1\" s=\"1\"><v>5</v></c><c r=\"B1\" s=\"2\"><v>2958465.99999997</v></c><c r=\"C1\"><v>0.5</v></c><c r=\"D1\" s=\"2\"><v>NaN</v></c><c r=\"E1\" s=\"3\"><v>1</v></c></row>",
            formats: $"<numFmt numFmtId=\"164\" formatCode=\"{new string('0', 1_000_000)}\"/><numFmt numFmtId=\"165\" formatCode=\"yyyy-mm-dd\"/><numFmt numFmtId=\"166\" formatCode=\"0[\"/>",
            styles: "<xf numFmtId=\"164\"/><xf numFmtId=\"165\"/><xf numFmtId=\"166\"/>");
        using var workbook = await Workbook.OpenAsync(path, Ct);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.Equal(["5", "########"], Enumerable.Range(0, 2).Select(c => sheet[0, c]!.Value.Text));
        Assert.Equal((0.5, true), (sheet[0, 2]!.Value.Plain, double.IsNaN(sheet[0, 1]!.Value.Plain)));
        Assert.Equal("1", sheet[0, 4]!.Value.Text);
    }

    // ------------------------------------------------------------ tables with separators and Markdown

    [Fact]
    public async Task Long_lines_of_tables_and_markdown_stay_whole()
    {
        var table = Path.Combine(_folder, "wide.csv");
        await File.WriteAllTextAsync(table, string.Join(',', Enumerable.Range(0, 3000).Select(i => "value" + i)) + "\n1,2\n", Ct);
        using var workbook = await Workbook.OpenAsync(table, Ct);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.Equal((2, 3000, "value2999"), (sheet.RowCount, sheet.ColumnCount, sheet[0, 2999]!.Value.Text));

        var file = TextFileReader.Decode(Encoding.UTF8.GetBytes(new string('a', 9_999) + "\U0001F600" + new string('b', 12_000) + "\nend"), ct: Ct)!;
        Assert.Equal(2, file.Lines.Count);
        var shorter = file.WithShortLines();
        Assert.Equal([9_999, 10_000, 2_002, 3], shorter.Lines.Select(l => l.Length));
        Assert.Equal(string.Concat(file.Lines), string.Concat(shorter.Lines));
    }

    [Fact]
    public async Task A_table_that_is_cut_ends_with_a_whole_row_and_says_so()
    {
        var path = Path.Combine(_folder, "long.csv");
        await using (var stream = File.Create(path))
        {
            stream.Write("id,amount\n"u8);
            var line = "1234567,1234567\n"u8.ToArray();
            for (var i = 0; i < 2_100_000; i++)
            {
                stream.Write(line);
            }
        }

        using var workbook = await Workbook.OpenAsync(path, Ct);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.True(sheet.IsCut);
        Assert.Equal(("1234567", "1234567"), (sheet[sheet.RowCount - 1, 0]!.Value.Text, sheet[sheet.RowCount - 1, 1]!.Value.Text));
    }

    [Fact]
    public void Numbers_further_down_get_the_room_they_need()
    {
        var text = TextFileReader.Decode(Encoding.UTF8.GetBytes("id,name\n" + string.Join('\n', Enumerable.Range(1, 1500).Select(i => $"{(long)i * i * i * i},x")) + "\n1,a text that does not count so far down\n"), ct: Ct)!;
        var sheet = SeparatedText.Read(text, null, Ct);
        Assert.InRange(sheet.GetWidth(0), 13 * 7.6, 200);
        Assert.Equal(48, sheet.GetWidth(1));
    }

    [Fact]
    public void A_row_without_end_is_cut()
    {
        var sheet = SeparatedText.Read(TextFileReader.Decode(Encoding.UTF8.GetBytes(new string(',', 2_000_000)), ct: Ct)!, ',', Ct);
        Assert.Equal((1, 16_384, true), (sheet.RowCount, sheet.ColumnCount, sheet.IsCut));
    }

    [Theory]
    [InlineData(@"\\?\UNC\localhost\share\a.png")]
    [InlineData(@"\??\UNC\localhost\share\a.png")]
    [InlineData(@"\\.\UNC\localhost\share\a.png")]
    [InlineData("//localhost/share/a.png")]
    public void No_spelling_of_an_address_leads_to_another_computer(string address)
    {
        Assert.Null(MarkdownReader.ResolveImage(address, _folder));
        Assert.False(FolderBoundary.IsOnDrive(Path.GetFullPath(address, _folder)) && File.Exists(Path.GetFullPath(address, _folder)));
    }

    [Fact]
    public void Files_beside_a_document_are_found_in_every_folder()
    {
        File.WriteAllBytes(Path.Combine(_folder, "a.png"), SampleFiles.Png);
        Assert.Equal(Path.Combine(_folder, "a.png"), MarkdownReader.ResolveImage("a.png", _folder));
        Assert.True(FolderBoundary.Contains(@"D:\a.png", @"D:\"));
        Assert.True(FolderBoundary.Contains(@"D:\b\a.png", @"D:\b"));
        Assert.False(FolderBoundary.Contains(@"D:\bc\a.png", @"D:\b"));
    }

    // ------------------------------------------------------------ fonts of documents

    [Theory]
    [InlineData("Calibri", true)]
    [InlineData("MS ゴシック", true)]
    [InlineData(@"\\203.0.113.5\s\f.ttf#F", false)]
    [InlineData("file://203.0.113.5/f.ttf#F", false)]
    [InlineData("ms-appx:///f.ttf", false)]
    [InlineData("", false)]
    public void Documents_name_fonts_but_no_files(string name, bool isKept) => Assert.Equal(isKept ? name : null, new FlowRun("x") { Font = name }.Font);

    // ------------------------------------------------------------ RTF

    [Fact]
    public void Text_in_front_of_a_link_is_not_part_of_it()
    {
        var document = RtfReader.Read(Encoding.ASCII.GetBytes("{\\rtf1 Click {\\field{\\*\\fldinst{HYPERLINK \"https://example.com/\"}}{\\fldrslt here}} or {\\b0 not}{ at }{all}.\\par}"), Ct);
        var runs = ((FlowParagraph)document.Blocks.Single()).Runs;
        Assert.Equal([("Click ", null), ("here", "https://example.com/"), (" or not at all.", null)], runs.Select(r => (r.Text, r.Link)));
    }

    [Fact]
    public void Endless_tables_of_rtf_are_cut()
    {
        var text = new StringBuilder("{\\rtf1\\trowd\\cellx1000 ");
        for (var i = 0; i < 1_000_000; i++)
        {
            text.Append("\\cell").Append(i % 4 == 3 ? "\\row" : string.Empty);
        }

        var document = RtfReader.Read(Encoding.ASCII.GetBytes(text.Append('}').ToString()), Ct);
        Assert.True(document.IsCut);
        Assert.InRange(((FlowTable)document.Blocks[0]).Rows.Count, 1000, 25_000);
    }

    // ------------------------------------------------------------ archives and fonts

    [Theory]
    [InlineData((byte)'x')]
    [InlineData((byte)'L')]
    public async Task A_header_that_unpacks_to_gigabytes_is_refused(byte type)
    {
        var path = Path.Combine(_folder, "bomb.tar.gz");
        await using (var stream = new GZipStream(File.Create(path), CompressionLevel.Optimal))
        {
            const long Length = 64L * 1024 * 1024;
            stream.Write(Header("././@LongLink", type, Length));
            var filler = new byte[1024 * 1024];
            Array.Fill(filler, (byte)'a');
            for (var i = 0; i < Length / filler.Length; i++)
            {
                stream.Write(filler);
            }
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveReader.ReadAsync(path, Ct));
    }

    [Fact]
    public async Task Listing_a_packed_archive_ends_when_the_user_goes_on()
    {
        var path = Path.Combine(_folder, "large.tgz");
        await using (var stream = new GZipStream(File.Create(path), CompressionLevel.Fastest))
        {
            const long Length = 1024L * 1024 * 1024;
            stream.Write(Header("disk.img", (byte)'0', Length));
            var filler = new byte[1024 * 1024];
            for (var i = 0; i < Length / filler.Length; i++)
            {
                stream.Write(filler);
            }

            stream.Write(Header("last.txt", (byte)'0', 0));
            stream.Write(new byte[1024]);
        }

        var content = await ArchiveReader.ReadAsync(path, Ct);
        Assert.Equal(["disk.img", "last.txt"], content.Entries.Select(e => e.Name));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        stop.CancelAfter(30);
        var clock = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ArchiveReader.ReadAsync(path, stop.Token));
        Assert.True(clock.Elapsed < TimeSpan.FromMilliseconds(400), clock.Elapsed.ToString());
    }

    [Fact]
    public void A_font_that_names_its_characters_again_and_again_is_read_quickly()
    {
        // One table of characters: 32,767 parts that all run from 0 to 0xFFFF, and 1,000 records that lead to it.
        const int Segments = 32_767, Records = 1_000;
        var map = 4 + (8 * Records);
        var table = new byte[map + 16 + (8 * Segments)];
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(2), Records);
        for (var i = 0; i < Records; i++)
        {
            BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(4 + (8 * i)), 3);
            BinaryPrimitives.WriteUInt32BigEndian(table.AsSpan(8 + (8 * i)), (uint)map);
        }

        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(map), 4);
        BinaryPrimitives.WriteUInt16BigEndian(table.AsSpan(map + 6), 2 * Segments);
        table.AsSpan(map + 14, 2 * Segments).Fill(0xFF);
        byte[] font = [0, 1, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0, (byte)'c', (byte)'m', (byte)'a', (byte)'p', 0, 0, 0, 0, 0, 0, 0, 28, 0, 0, 0, 0, .. table];
        var clock = Stopwatch.StartNew();
        Assert.True(Assert.Single(FontReader.Describe(font, Ct)).HasLatin);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), clock.Elapsed.ToString());
    }

    // ------------------------------------------------------------ helpers

    private static byte[] Header(string name, byte type, long length)
    {
        var header = new byte[512];
        Encoding.ASCII.GetBytes(name, header);
        Encoding.ASCII.GetBytes("0000644\00000000\00000000\0", header.AsSpan(100));
        Encoding.ASCII.GetBytes(Convert.ToString(length, 8).PadLeft(11, '0') + "\000000000000\0        ", header.AsSpan(124));
        header[156] = type;
        Encoding.ASCII.GetBytes("ustar\00000", header.AsSpan(257));
        Encoding.ASCII.GetBytes(Convert.ToString(header.Sum(b => b), 8).PadLeft(6, '0') + "\0 ", header.AsSpan(148));
        return header;
    }

    private static string Repeat(string text, int count) => new StringBuilder(text.Length * count).Insert(0, text, count).ToString();

    private static string Item(int list) => $"<w:p><w:pPr><w:numPr><w:ilvl w:val=\"0\"/><w:numId w:val=\"{list}\"/></w:numPr></w:pPr><w:r><w:t>x</w:t></w:r></w:p>";

    private string Word(string body, string? numbering = null, string relationships = "", params (string Name, object Content)[] extra)
    {
        var path = Path.Combine(_folder, "test.docx");
        SampleFiles.WritePackage(
            path,
            [
                ("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Default Extension=\"png\" ContentType=\"image/png\"/><Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/><Override PartName=\"/word/numbering.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.numbering+xml\"/></Types>"),
                ("_rels/.rels", $"<Relationships xmlns=\"{PackageRel}\"><Relationship Id=\"rId1\" Type=\"{Rel}/officeDocument\" Target=\"word/document.xml\"/></Relationships>"),
                ("word/_rels/document.xml.rels", $"<Relationships xmlns=\"{PackageRel}\"><Relationship Id=\"rIdNumbers\" Type=\"{Rel}/numbering\" Target=\"numbering.xml\"/>{relationships}</Relationships>"),
                ("word/numbering.xml", $"<w:numbering xmlns:w=\"{W}\">{numbering}</w:numbering>"),
                ("word/document.xml", $"<w:document xmlns:w=\"{W}\" xmlns:r=\"{Rel}\"><w:body>{body}</w:body></w:document>"),
                .. extra,
            ]);
        return path;
    }

    private string Sheet(string rows, string merges = "", string formats = "", string styles = "", string relationships = "", string properties = "")
    {
        var path = Path.Combine(_folder, "test.xlsx");
        SampleFiles.WritePackage(
            path,
            ("[Content_Types].xml", "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/><Default Extension=\"xml\" ContentType=\"application/xml\"/><Override PartName=\"/xl/workbook.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml\"/><Override PartName=\"/xl/worksheets/sheet1.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml\"/><Override PartName=\"/xl/styles.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml\"/></Types>"),
            ("_rels/.rels", $"<Relationships xmlns=\"{PackageRel}\"><Relationship Id=\"rId1\" Type=\"{Rel}/officeDocument\" Target=\"xl/workbook.xml\"/></Relationships>"),
            ("xl/workbook.xml", $"<workbook xmlns=\"{S}\" xmlns:r=\"{Rel}\">{properties}<sheets><sheet name=\"One\" sheetId=\"1\" r:id=\"rId1\"/></sheets></workbook>"),
            ("xl/_rels/workbook.xml.rels", $"<Relationships xmlns=\"{PackageRel}\"><Relationship Id=\"rId1\" Type=\"{Rel}/worksheet\" Target=\"worksheets/sheet1.xml\"/><Relationship Id=\"rId2\" Type=\"{Rel}/styles\" Target=\"styles.xml\"/></Relationships>"),
            ("xl/worksheets/_rels/sheet1.xml.rels", $"<Relationships xmlns=\"{PackageRel}\">{relationships}</Relationships>"),
            ("xl/styles.xml", $"<styleSheet xmlns=\"{S}\"><numFmts>{formats}</numFmts><cellXfs><xf numFmtId=\"0\"/>{styles}</cellXfs></styleSheet>"),
            ("xl/worksheets/sheet1.xml", $"<worksheet xmlns=\"{S}\"><sheetData>{rows}</sheetData><mergeCells>{merges}</mergeCells></worksheet>"));
        return path;
    }
}
