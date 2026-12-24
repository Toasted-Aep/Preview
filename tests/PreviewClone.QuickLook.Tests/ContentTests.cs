using System.Globalization;
using System.Text;
using PreviewClone.QuickLook.Content;

namespace PreviewClone.QuickLook.Tests;

/// <summary>The readers of the file types that only Quick Look shows.</summary>
public sealed class ContentTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("quicklook-content-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    // ------------------------------------------------------------ text

    [Fact]
    public void Text_is_read_in_every_usual_encoding()
    {
        const string Text = "Größe\r\nzweite\nдритте";
        foreach (var encoding in (Encoding[])[new UTF8Encoding(false), new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode, Encoding.UTF32])
        {
            var file = TextFileReader.Decode([.. encoding.GetPreamble(), .. encoding.GetBytes(Text)], ct: Ct);
            Assert.Equal(["Größe", "zweite", "дритте"], file!.Lines);
        }

        var latin = Encoding.Unicode.GetBytes("Latin text without a mark at its beginning");
        Assert.Equal("utf-16", TextFileReader.Decode(latin, ct: Ct)!.Encoding);
        Assert.NotNull(TextFileReader.Decode([(byte)'G', (byte)'r', 0xF6, (byte)'n'], ct: Ct));
    }

    [Fact]
    public void Files_that_are_no_text_are_refused()
    {
        Assert.Null(TextFileReader.Decode(SampleFiles.Png, ct: Ct));
        Assert.Null(TextFileReader.Decode([.. Enumerable.Range(0, 4000).Select(i => (byte)(i * 37 % 256))], ct: Ct));
        Assert.Equal([string.Empty], TextFileReader.Decode([], ct: Ct)!.Lines);
    }

    [Fact]
    public async Task Long_files_and_long_lines_are_divided()
    {
        var path = Path.Combine(_folder, "long.txt");
        await File.WriteAllTextAsync(path, new string('x', 25_000) + "\nend\n" + new string('é', 2000), Ct);
        var file = await TextFileReader.ReadAsync(path, Ct, maximumBytes: 25_100);
        Assert.True(file!.IsCut);
        Assert.Equal("utf-8", file.Encoding); // a character that is cut in two at the end is no reason to doubt the encoding
        Assert.Equal([10_000, 10_000, 5_000, 3], file.WithShortLines().Lines.Take(4).Select(l => l.Length));
    }

    // ------------------------------------------------------------ source code

    [Theory]
    [InlineData("a.cs", "var x = 1.5f; // note", "var:Keyword 1.5f:Number // note:Comment")]
    [InlineData("a.cs", "string s = \"a \\\" // b\";", "string:Type \"a \\\" // b\":Text")]
    [InlineData("a.py", "def f(self): return None  # x", "def:Keyword self:Type return:Keyword None:Keyword # x:Comment")]
    [InlineData("a.json", "{ \"key\": \"text\", \"n\": -1.5, \"b\": true }", "\"key\":Tag \"text\":Text \"n\":Tag -1.5:Number \"b\":Tag true:Keyword")]
    [InlineData("a.xml", "<a href=\"x\">text</a><!-- c -->", "<a:Tag href:Attribute \"x\":Text >:Tag </a:Tag >:Tag <!-- c -->:Comment")]
    [InlineData("a.yml", "name: value # why", "name:Attribute value:Text # why:Comment")]
    [InlineData("a.sql", "SELECT * FROM t -- c", "SELECT:Keyword FROM:Keyword -- c:Comment")]
    [InlineData("a.css", ".box { color: #ff0000; }", ".box:Tag color:Attribute #ff0000:Number")]
    [InlineData("a.diff", "+added", "+added:Added")]
    [InlineData("a.unknown", "var x = 1;", "")]
    [InlineData("Dockerfile", "FROM ubuntu # x", "FROM:Keyword # x:Comment")]
    public void Source_code_is_coloured(string name, string line, string expected)
    {
        var tokens = new List<CodeToken>();
        CodeHighlighter.For(name).Next(line, 0, tokens);
        Assert.Equal(expected, string.Join(' ', tokens.Select(t => $"{line.Substring(t.Start, t.Length)}:{t.Kind}")));
    }

    [Fact]
    public void Comments_and_texts_go_on_over_several_lines()
    {
        Check("a.cs", ["/* one", "two", "three */ int x;"], CodeTokenKind.Comment);
        Check("a.py", ["x = \"\"\"one", "two", "three\"\"\" + str"], CodeTokenKind.Text);
        Check("a.html", ["<!-- one", "two", "three --> <b>"], CodeTokenKind.Comment);

        static void Check(string name, string[] lines, CodeTokenKind kind)
        {
            var highlighter = CodeHighlighter.For(name);
            var tokens = new List<CodeToken>();
            var state = highlighter.Next(lines[0], 0, null);
            Assert.NotEqual(0, state);
            Assert.Equal(state, highlighter.Next(lines[1], state, tokens));
            Assert.Equal([new CodeToken(0, 3, kind)], tokens);
            tokens.Clear();
            Assert.Equal(0, highlighter.Next(lines[2], state, tokens));
            Assert.Equal(kind, tokens[0].Kind);
            Assert.NotEqual(kind, tokens[^1].Kind);
        }
    }

    [Fact]
    public void Tokens_never_overlap_or_leave_the_line()
    {
        var random = new Random(5);
        const string Alphabet = "ab_ 01.\"'`/*#<>-=:;\\@$[]{}&\t";
        foreach (var name in (string[])["a.cs", "a.py", "a.js", "a.html", "a.json", "a.yml", "a.css", "a.ps1", "a.lua", "a.sql", "a.bat", "a.fs"])
        {
            var highlighter = CodeHighlighter.For(name);
            var state = 0;
            for (var i = 0; i < 3000; i++)
            {
                var line = string.Create(random.Next(0, 40), random, (span, r) =>
                {
                    foreach (ref var c in span)
                    {
                        c = Alphabet[r.Next(Alphabet.Length)];
                    }
                });
                var tokens = new List<CodeToken>();
                var next = highlighter.Next(line, state, tokens);
                Assert.Equal(next, highlighter.Next(line, state, null));
                var end = 0;
                foreach (var token in tokens)
                {
                    Assert.True(token.Start >= end && token.Length > 0 && token.Start + token.Length <= line.Length, $"{name}: {line}");
                    end = token.Start + token.Length;
                }

                state = next;
            }
        }
    }

    // ------------------------------------------------------------ Markdown

    [Fact]
    public void Markdown_becomes_blocks()
    {
        var path = SampleFiles.MarkdownFile(_folder);
        var document = MarkdownReader.Read(File.ReadAllText(path), _folder);
        var blocks = document.Blocks;
        Assert.Equal(["FlowParagraph", "FlowParagraph", "FlowParagraph", "FlowList", "FlowList", "FlowQuote", "FlowTable", "FlowCode", "FlowParagraph", "FlowRule", "FlowParagraph"], blocks.Select(b => b.GetType().Name));
        Assert.Equal((1, "A heading"), (((FlowParagraph)blocks[0]).Heading, ((FlowParagraph)blocks[0]).Text));

        var text = (FlowParagraph)blocks[1];
        Assert.True(text.Runs.Single(r => r.Text == "bold").IsBold);
        Assert.True(text.Runs.Single(r => r.Text == "slanted").IsItalic);
        Assert.True(text.Runs.Single(r => r.Text == "struck").IsStruck);
        Assert.True(text.Runs.Single(r => r.Text == "code").IsCode);
        Assert.Equal("https://example.com", text.Runs.Single(r => r.Text == "link").Link);

        var list = (FlowList)blocks[3];
        Assert.Equal(["1.", "2.", "3."], list.Items.Select(i => i.Marker));
        var inner = Assert.IsType<FlowList>(list.Items[1].Blocks[1]);
        Assert.Equal("◦", inner.Items[0].Marker);
        Assert.Equal([true, false], ((FlowList)blocks[4]).Items.Select(i => i.IsChecked!.Value));
        Assert.Equal("Done", ((FlowParagraph)((FlowList)blocks[4]).Items[0].Blocks[0]).Text);
        Assert.IsType<FlowQuote>(((FlowQuote)blocks[5]).Blocks[1]);

        var table = (FlowTable)blocks[6];
        Assert.True(table.Rows[0].IsHeader);
        Assert.Equal(FlowAlignment.Right, ((FlowParagraph)table.Rows[1].Cells[1].Blocks[0]).Alignment);
        Assert.Equal(("csharp", 3), (((FlowCode)blocks[7]).Language, ((FlowCode)blocks[7]).Lines.Count));

        var pictures = (FlowParagraph)blocks[8];
        Assert.Equal(Path.Combine(_folder, "red.png"), pictures.Runs.Single(r => r.Image is not null).Image!.Path);
        Assert.Contains(pictures.Runs, r => r.Text == "[Picture: Far away]" && r.Link == "https://example.com/a.png");
        Assert.Contains("\n", ((FlowParagraph)blocks[10]).Text, StringComparison.Ordinal);
        Assert.Contains("© 2026", ((FlowParagraph)blocks[10]).Text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("https://example.com/a.png")]
    [InlineData("//server/share/a.png")]
    [InlineData(@"\\server\share\a.png")]
    [InlineData("file://server/share/a.png")]
    [InlineData("missing.png")]
    [InlineData("a\0b")]
    public void A_picture_never_leads_to_another_computer(string address) => Assert.Null(MarkdownReader.ResolveImage(address, _folder));

    [Fact]
    public void Deeply_nested_markdown_does_not_crash()
    {
        MarkdownReader.Read(string.Concat(Enumerable.Repeat("> ", 500)) + "x", null);
        MarkdownReader.Read(string.Concat(Enumerable.Repeat("- ", 100)) + "x", null);
        MarkdownReader.Read(string.Concat(Enumerable.Repeat("*a ", 300)), null);
    }

    // ------------------------------------------------------------ archives

    [Fact]
    public async Task Archives_are_listed_as_a_tree()
    {
        var (zip, tar) = SampleFiles.Archives(_folder);
        var content = await ArchiveReader.ReadAsync(zip, Ct);
        Assert.Equal(["empty", "src", "Alpha.txt", "zebra.txt"], content.Entries.Select(e => e.Name));
        Assert.Equal((5, 2102L), (content.Files, content.Size));
        Assert.Equal(2090, content.Entries[1].Size);
        Assert.Equal(["app", "readme.md"], content.Entries[1].Children.Select(c => c.Name));

        var packed = await ArchiveReader.ReadAsync(tar, Ct);
        Assert.Equal(("docs", 300L), (packed.Entries.Single().Name, packed.Entries.Single().Children.Single().Size));
        var broken = Path.Combine(_folder, "broken.zip");
        await File.WriteAllBytesAsync(broken, SampleFiles.Png, Ct);
        await Assert.ThrowsAsync<InvalidDataException>(() => ArchiveReader.ReadAsync(broken, Ct));
    }

    // ------------------------------------------------------------ number formats

    [Theory]
    [InlineData(1234.5, "General", "1234.5")]
    [InlineData(0.1 + 0.2, "General", "0.3")]
    [InlineData(123456789012.0, "General", "1.23457E+11")]
    [InlineData(1234.567, "#,##0.00", "1,234.57")]
    [InlineData(-5, "0.00;(0.00)", "(5.00)")]
    [InlineData(-5, "0.0", "-5.0")]
    [InlineData(-0.001, "0.0", "0.0")]
    [InlineData(0, "0;-0;\"none\"", "none")]
    [InlineData(0.256, "0%", "26%")]
    [InlineData(0.256, "0.0%", "25.6%")]
    [InlineData(12345678, "0.0,,\" M\"", "12.3 M")]
    [InlineData(12345, "0.00E+00", "1.23E+04")]
    [InlineData(1234.5, "[$€-407] #,##0.00", "€ 1,234.50")]
    [InlineData(5, "000", "005")]
    [InlineData(5.5, "0.##", "5.5")]
    [InlineData(5, "0.##", "5.")]
    [InlineData(123456789, "000-00-0000", "123-45-6789")]
    [InlineData(2.75, "# ?/?", "2 3/4")]
    [InlineData(0.3333333, "# ??/??", "1/3")]
    [InlineData(150, "[>=100]\"big \"0;0", "big 150")]
    [InlineData(46016, "yyyy\\-mm\\-dd", "2025-12-25")]
    [InlineData(1, "yyyy-mm-dd", "1900-01-01")]
    [InlineData(61, "yyyy-mm-dd", "1900-03-01")]
    [InlineData(46016.5, "d mmm yyyy h:mm AM/PM", "25 Dec 2025 12:00 PM")]
    [InlineData(46016.75, "hh:mm:ss", "18:00:00")]
    [InlineData(1.5, "[h]:mm:ss", "36:00:00")]
    [InlineData(0.0007, "mm:ss.0", "01:00.4")]
    [InlineData(46016, "dddd", "Thursday")]
    [InlineData(-3, "yyyy", "########")]
    [InlineData(2958465.99999997, "yyyy-mm-dd", "########")]
    [InlineData(2958465.9, "yyyy-mm-dd", "9999-12-31")]
    [InlineData(2958466, "yyyy-mm-dd", "########")]
    [InlineData(5, "0[", "5")]
    [InlineData(0.99999999999999989, "[h]:mm:ss", "24:00:00")]
    [InlineData(0.0833298611111111, "[h]:mm:ss", "2:00:00")]
    [InlineData(0.99999999999999989, "[m]:ss", "1440:00")]
    [InlineData(0.99999999999999989, "[s]", "86400")]
    [InlineData(61.5, "[h]", "1476")]
    [InlineData(0.285, "0%", "29%")]
    [InlineData(0.145, "0%", "15%")]
    [InlineData(1.005, "0.00", "1.01")]
    [InlineData(-1.005, "0.00", "-1.01")]
    [InlineData(1e20, "#,##0", "100,000,000,000,000,000,000")]
    [InlineData(1.5, "0.00000000000000000000000000000000", "1.500000000000000000000000000000")]
    public void Numbers_look_as_in_a_spreadsheet(double value, string code, string expected)
        => Assert.Equal(expected, NumberFormat.Format(value, code, CultureInfo.InvariantCulture, false, out _));

    [Fact]
    public void Durations_of_files_that_count_from_1904_are_right_too()
    {
        Assert.Equal("36:00:00", NumberFormat.Format(1.5, "[h]:mm:ss", CultureInfo.InvariantCulture, true, out _));
        Assert.Equal("########", NumberFormat.Format(2957004, "yyyy", CultureInfo.InvariantCulture, true, out _));
    }

    [Theory]
    [InlineData(31, 46016, "12/25/2025")]
    [InlineData(57, 46016, "12/25/2025")]
    [InlineData(55, 0.5, "12:00:00")]
    [InlineData(55, 46016, "12/25/2025")]
    [InlineData(32, 0.75, "18:00")]
    [InlineData(7, -1234.5, "-1,234.50")]
    [InlineData(41, 0, "-")]
    [InlineData(44, 1234.5, "1,234.50")]
    public void Formats_that_files_only_number_are_known(int id, double value, string expected)
        => Assert.Equal(expected, NumberFormat.Format(value, NumberFormat.GetBuiltIn(id, CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, false, out _));

    [Fact]
    public void Numbers_without_a_format_get_shorter_in_narrow_cells()
    {
        var texts = NumberFormat.Shorten(1 / 3.0, CultureInfo.InvariantCulture).ToArray();
        Assert.Equal(("0.333333333", "0.3", "0"), (texts[0], texts[8], texts[9]));
        Assert.Equal("1.2346E+08", NumberFormat.Shorten(123456789, CultureInfo.InvariantCulture).First());
        Assert.Equal("1.2E-05", NumberFormat.Shorten(0.0000123456, CultureInfo.InvariantCulture).ElementAt(3));
        Assert.Equal("1E+15", NumberFormat.Shorten(1.234e15, CultureInfo.InvariantCulture).Last());
    }

    [Fact]
    public void A_format_can_give_a_colour_and_dates_are_recognized()
    {
        NumberFormat.Format(-1, "0;[Red]-0", CultureInfo.InvariantCulture, false, out var color);
        Assert.Equal(0xFF0000, color);
        NumberFormat.Format(1, "0;[Red]-0", CultureInfo.InvariantCulture, false, out color);
        Assert.Null(color);
        Assert.True(NumberFormat.IsDate("d/m/yy"));
        Assert.False(NumberFormat.IsDate("#,##0.00 \"days\""));
        Assert.Equal("1904-01-02", NumberFormat.Format(1, "yyyy-mm-dd", CultureInfo.InvariantCulture, true, out _));
    }

    // ------------------------------------------------------------ spreadsheets

    [Fact]
    public async Task A_workbook_shows_its_visible_sheets()
    {
        using var workbook = await Workbook.OpenAsync(SampleFiles.Workbook(_folder), Ct);
        Assert.Equal(["Overview", "Second & last"], workbook.SheetNames);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.Equal((400, 4), (sheet.RowCount, sheet.ColumnCount));
        Assert.Equal("Budget", sheet[0, 0]!.Value.Text);
        Assert.Equal((true, 0x4472C4, 0xFFFFFF, SheetAlignment.Center), (sheet[0, 0]!.Value.Style.IsBold, sheet[0, 0]!.Value.Style.Fill, sheet[0, 0]!.Value.Style.Color, sheet[0, 0]!.Value.Style.Alignment));
        Assert.Equal(new SheetRange(0, 0, 0, 3), sheet.Merged.Single());
        Assert.Equal(["Plan 2026", "TRUE", "#DIV/0!", "漢字"], Enumerable.Range(0, 4).Select(c => sheet[1, c]!.Value.Text));
        Assert.Null(sheet[2, 0]);
        Assert.Equal((4, 1), (sheet.FrozenRows, sheet.FrozenColumns));
        Assert.Equal((168, 68, 98, 0), (sheet.GetWidth(0), sheet.GetWidth(1), sheet.GetWidth(2), sheet.GetWidth(5)));
        Assert.Equal(40, sheet.GetHeight(0));
        var amount = sheet[4, 1]!.Value;
        Assert.EndsWith("€", amount.Text, StringComparison.Ordinal);
        Assert.Equal(0xFF0000, amount.Color);
        Assert.Equal(("2025-12-14", "1%"), (sheet[4, 2]!.Value.Text, sheet[4, 3]!.Value.Text));
        Assert.True(sheet[3, 0]!.Value.Style is { HasBorder: true, Wraps: true });

        var last = await workbook.ReadSheetAsync(1, Ct);
        Assert.Equal((3, 28), (last.RowCount, last.ColumnCount));
        Assert.Equal("-3", last[2, 27]!.Value.Text);
        Assert.Equal("AB", Sheet.GetColumnName(27));
    }

    [Theory]
    [InlineData("a,b,c\n1,\"x, y\",3\n", "a|b|c/1|x, y|3")]
    [InlineData("a;b\n1,5;2\n", "a|b/1,5|2")]
    [InlineData("a\tb\n1\t2\n", "a|b/1|2")]
    [InlineData("a,\"two\nlines\"\n\"say \"\"hi\"\"\",\n", "a|two\nlines/say \"hi\"|")]
    [InlineData("sep=;\nx;y", "x|y")]
    [InlineData("\"never closed", "never closed")]
    [InlineData("Sales 2026\n\nName;Value\nA;1,5\nB;2,25\n", "Sales 2026|/|/Name|Value/A|1,5/B|2,25")]
    public async Task Tables_with_separators_are_read(string text, string expected)
    {
        var path = Path.Combine(_folder, "table.csv");
        await File.WriteAllTextAsync(path, text, Ct);
        using var workbook = await Workbook.OpenAsync(path, Ct);
        var sheet = await workbook.ReadSheetAsync(0, Ct);
        Assert.Equal(expected, string.Join('/', Enumerable.Range(0, sheet.RowCount).Select(r => string.Join('|', Enumerable.Range(0, sheet.ColumnCount).Select(c => sheet[r, c]?.Text)))));
    }

    // ------------------------------------------------------------ Word and RTF

    [Fact]
    public async Task A_word_document_is_read()
    {
        var document = await WordReader.ReadAsync(SampleFiles.Document(_folder), Ct);
        Assert.Equal(new FlowPage(11906 / 15.0, 16838 / 15.0, 72, 96, 72, 96), document.Page);
        var heading = (FlowParagraph)document.Blocks[0];
        Assert.Equal(("Quarterly report", 1, 16.0), (heading.Text, heading.Heading, heading.SpaceBefore));
        Assert.Equal((true, "Georgia", 0x4472C4), (heading.Runs[0].IsBold, heading.Runs[0].Font, heading.Runs[0].Color));
        var text = (FlowParagraph)document.Blocks[1];
        Assert.Equal("Plain, strong and slanted inserted link", text.Text);
        Assert.True(text.Runs[1].IsBold);
        Assert.True(text.Runs[2] is { IsItalic: true, IsUnderlined: true, Font: "Calibri" });
        Assert.Equal("https://example.com/", text.Runs[^1].Link);
        Assert.Equal(["1.", "1.a)", "2.", "•"], document.Blocks.Skip(2).Take(4).Cast<FlowParagraph>().Select(p => p.Marker));
        Assert.Equal((96.0, -24.0), (((FlowParagraph)document.Blocks[3]).Indent, ((FlowParagraph)document.Blocks[3]).FirstLine));

        var table = (FlowTable)document.Blocks[6];
        Assert.Equal((2, 0xD9E2F3, true, true), (table.Rows[0].Cells[0].Span, table.Rows[0].Cells[0].Fill, table.Rows[0].IsHeader, table.HasBorders));
        Assert.Equal([200.0, 200, 200], table.Widths);
        var image = ((FlowParagraph)document.Blocks[7]).Runs[0].Image!;
        Assert.Equal((100.0, 50.0, "A red square"), (image.Width, image.Height, image.Description));
        Assert.Equal(SampleFiles.Png, image.Data);
        Assert.Equal("7", ((FlowParagraph)document.Blocks[8]).Text);
        var next = document.Blocks.OfType<FlowParagraph>().Single(p => p.Text == "On the next page");
        Assert.True(next.StartsPage);
    }

    [Fact]
    public void An_rtf_document_is_read()
    {
        var document = RtfReader.Read(File.ReadAllBytes(SampleFiles.RichText(_folder)), Ct);
        Assert.Equal((794, 96), ((int)Math.Round(document.Page!.Width), (int)document.Page.Left));
        var title = (FlowParagraph)document.Blocks[0];
        Assert.Equal(("Café € menu", FlowAlignment.Center, 24.0, true), (title.Text, title.Alignment, title.Runs[0].Size, title.Runs[0].IsBold));
        var text = (FlowParagraph)document.Blocks[1];
        Assert.Equal("Plain red slanted При under x2 50\u00A0% {braces}\nsecond line", text.Text);
        Assert.Equal((0xFF0000, true), (text.Runs[1].Color, text.Runs[1].IsItalic));
        Assert.Equal(1, text.Runs.Single(r => r.Text == "2").Level);
        var bullet = (FlowParagraph)document.Blocks[2];
        Assert.Equal(("A bullet", "·", 48.0, -24.0), (bullet.Text, bullet.Marker, bullet.Indent, bullet.FirstLine));
        var table = (FlowTable)document.Blocks[3];
        Assert.Equal("One Two Three Four", string.Join(' ', table.Rows.SelectMany(r => r.Cells).Select(c => ((FlowParagraph)c.Blocks[0]).Text)));
        var link = (FlowParagraph)document.Blocks[4];
        Assert.Equal(("a link end", "https://example.com/"), (link.Text, link.Runs[0].Link));
        Assert.Null(link.Runs[^1].Link);
        var image = ((FlowParagraph)document.Blocks[5]).Runs[0].Image!;
        Assert.Equal((100.0, 50.0), (image.Width, image.Height));
        Assert.Equal(SampleFiles.Png, image.Data);
    }

    [Fact]
    public async Task A_page_break_in_front_of_a_table_is_kept()
    {
        const string Table = "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>Cell</w:t></w:r></w:p></w:tc></w:tr></w:tbl>";
        const string Break = "<w:p><w:r><w:br w:type=\"page\"/></w:r></w:p>";
        const string Section = "<w:p><w:pPr><w:sectPr/></w:pPr><w:r><w:t>End of a section</w:t></w:r></w:p>";
        const string After = "<w:p><w:r><w:t>After</w:t></w:r></w:p>";
        var document = await WordReader.ReadAsync(SampleFiles.Document(_folder, After + Table + Break + Table + After + Section + Table + After), Ct);
        Assert.Equal([false, true, true], document.Blocks.OfType<FlowTable>().Select(t => t.StartsPage));
        Assert.All(document.Blocks.OfType<FlowParagraph>().Concat(document.Blocks.OfType<FlowTable>().SelectMany(t => t.Rows).SelectMany(r => r.Cells).SelectMany(c => c.Blocks).OfType<FlowParagraph>()), p => Assert.False(p.StartsPage));

        const string Row = @"\trowd\cellx3000\pard\intbl Cell\cell\row";
        var text = RtfReader.Read(Encoding.ASCII.GetBytes(@"{\rtf1 " + Row + @"\pard Text\par\page" + Row + Row + @"\pard After\par}"), Ct);
        Assert.Equal(["False 1", "Text False", "True 2", "After False"], PageStarts(text));
    }

    [Theory]
    [InlineData("<w:p><w:pPr><w:sectPr/></w:pPr><w:r><w:t>One</w:t></w:r></w:p>TABLE<w:p/><w:sectPr><w:type w:val=\"continuous\"/></w:sectPr>", "One False|False 1| False")]
    [InlineData("<w:p><w:pPr><w:sectPr><w:type w:val=\"continuous\"/></w:sectPr></w:pPr><w:r><w:t>One</w:t></w:r></w:p>TABLE<w:p/><w:sectPr/>", "One False|True 1| False")]
    [InlineData("<w:p><w:pPr><w:sectPr/></w:pPr><w:r><w:t>One</w:t></w:r></w:p><w:p><w:r><w:t>Two</w:t></w:r></w:p><w:sectPr><w:type w:val=\"continuous\"/></w:sectPr>", "One False|Two False")]
    [InlineData("<w:p><w:r><w:t>One</w:t></w:r></w:p><w:tbl><w:tr><w:tc><w:p><w:pPr><w:pageBreakBefore/></w:pPr><w:r><w:t>Cell</w:t></w:r></w:p></w:tc></w:tr></w:tbl>", "One False|True 1")]
    [InlineData("<w:p><w:r><w:t>One</w:t></w:r></w:p><w:tbl><w:tr><w:tc><w:p><w:r><w:t>Cell</w:t><w:br w:type=\"page\"/><w:t>Cell</w:t></w:r></w:p></w:tc></w:tr></w:tbl>", "One False|False 1")]
    public async Task A_page_begins_in_Word_where_the_file_says_so(string body, string expected)
    {
        body = body.Replace("TABLE", "<w:tbl><w:tr><w:tc><w:p><w:r><w:t>Cell</w:t></w:r></w:p></w:tc></w:tr></w:tbl>", StringComparison.Ordinal);
        Assert.Equal(expected.Split('|'), PageStarts(await WordReader.ReadAsync(SampleFiles.Document(_folder, body), Ct)));
    }

    [Theory]
    [InlineData(@"ROW\pard\sect\sectd ROW", "False 1| False|True 1")]
    [InlineData(@"Title\sect\sectd Next\par", "Title False|Next True")]
    [InlineData(@"One\par\pard\sect\sectd\sbknone ROW", "One False| False|False 1")]
    [InlineData(@"\sectd\sbknone One\sect Two\sect\sectd Three\par", "One False|Two False|Three True")]
    [InlineData(@"One\sect\page\sectd\sbknone Two\par", "One False|Two True")]
    [InlineData(@"One\par\trowd\cellx3000\pard\intbl Cell\page Cell\cell\row\pard Two\par", "One False|False 1|Two False")]
    [InlineData(@"One\par\trowd\cellx3000\cellx6000\pard\intbl Cell\cell Cell\page\cell\row\pard Two\par", "One False|False 1|Two False")]
    [InlineData(@"One\par\trowd\cellx3000\pard\intbl\pagebb Cell\cell\row\pard Two\par", "One False|True 1|Two False")]
    public void A_page_begins_in_Rtf_where_the_file_says_so(string body, string expected)
    {
        body = body.Replace("ROW", @"\trowd\cellx3000\pard\intbl Cell\cell\row", StringComparison.Ordinal);
        Assert.Equal(expected.Split('|'), PageStarts(RtfReader.Read(Encoding.ASCII.GetBytes(@"{\rtf1 " + body + "}"), Ct)));
    }

    [Fact]
    public async Task A_narrow_table_stands_where_the_file_says_so()
    {
        static string Table(string look) => $"<w:tbl><w:tblPr>{look}</w:tblPr><w:tr><w:tc><w:p/></w:tc></w:tr></w:tbl><w:p/>";
        var document = await WordReader.ReadAsync(SampleFiles.Document(_folder, Table(string.Empty) + Table("<w:jc w:val=\"center\"/>") + Table("<w:jc w:val=\"right\"/>")), Ct);
        Assert.Equal([FlowAlignment.Left, FlowAlignment.Center, FlowAlignment.Right], document.Blocks.OfType<FlowTable>().Select(t => t.Alignment));

        var text = RtfReader.Read(Encoding.ASCII.GetBytes(@"{\rtf1 \trowd\trqc\cellx3000\pard\intbl A\cell\row\pard\par\trowd\cellx3000\pard\intbl B\cell\row}"), Ct);
        Assert.Equal([FlowAlignment.Center, FlowAlignment.Left], text.Blocks.OfType<FlowTable>().Select(t => t.Alignment));
    }

    private static IEnumerable<string> PageStarts(FlowDocument document) =>
        document.Blocks.Select(b => b is FlowTable table ? $"{table.StartsPage} {table.Rows.Count}" : $"{((FlowParagraph)b).Text} {((FlowParagraph)b).StartsPage}");

    [Theory]
    [InlineData(@"\margt-1440\margb-720\margl1800\margr1800", 96, 48, 120)]
    [InlineData(@"\margt200000\margb0\margl1800\margr1800", 300, 0, 120)]
    public void Rtf_margins_are_never_negative(string margins, double top, double bottom, double left)
    {
        // A negative margin is an exact one; an empty paper is none at all.
        var page = RtfReader.Read(Encoding.ASCII.GetBytes(@"{\rtf1\paperw0\paperh-5" + margins + @" Text\par}"), Ct).Page!;
        Assert.Equal(new FlowPage(794, 1123, left, top, left, bottom), page);
    }

    [Fact]
    public void Damaged_rtf_ends_with_an_answer()
    {
        Assert.Throws<InvalidDataException>(() => RtfReader.Read("hello"u8.ToArray(), Ct));
        Assert.Throws<InvalidDataException>(() => RtfReader.Read(Encoding.ASCII.GetBytes(@"{\rtf1" + new string('{', 5000)), Ct));
        var whole = Encoding.ASCII.GetBytes(SampleFiles.Rtf);
        for (var i = 6; i < whole.Length; i += 7)
        {
            RtfReader.Read(whole[..i], Ct);
        }

        var random = new Random(3);
        for (var i = 0; i < 300; i++)
        {
            var copy = (byte[])whole.Clone();
            for (var j = 0; j < 12; j++)
            {
                copy[random.Next(6, copy.Length)] = (byte)random.Next(256);
            }

            RtfReader.Read(copy, Ct);
        }
    }

    // ------------------------------------------------------------ slides

    [Fact]
    public async Task Slides_take_their_look_from_the_master()
    {
        var deck = await SlidesReader.ReadAsync(SampleFiles.Presentation(_folder), Ct);
        Assert.Equal((1280.0, 720.0, 2), (deck.Width, deck.Height, deck.Slides.Count));
        var first = deck.Slides[0];
        Assert.Equal(2, first.Background.Count); // the second background of the theme is a gradient
        Assert.Equal(0xE7E6E6, first.Background[0]);
        Assert.Equal([0x4472C4], first.Shapes[0].Fill); // the bar of the master, behind everything
        var title = first.Shapes[1];
        Assert.Equal((100.0, 50.0, 1000.0, 120.0, 1), (title.X, title.Y, title.Width, title.Height, title.Anchor));
        var run = title.Text[0].Runs[0];
        Assert.Equal(("The plan", true, "Georgia", 0x1F3864, FlowAlignment.Center), (run.Text, run.IsBold, run.Font, run.Color, title.Text[0].Alignment));
        Assert.Equal(44 * 96 / 72.0, run.Size, 3);
        var body = first.Shapes[2];
        Assert.Equal(["•", "1)", "2)"], body.Text.Select(p => p.Marker));
        Assert.Equal(28 * 96 / 72.0 / 2, body.Text[0].Runs[0].Size, 3); // the text is shrunk to fit
        var ellipse = first.Shapes[3];
        Assert.Equal(("ellipse", 45.0, 900.0, 200.0, 100.0, 100.0), (ellipse.Geometry, ellipse.Rotation, ellipse.X, ellipse.Y, ellipse.Width, ellipse.Height));
        Assert.Equal((0x112233, 2.0), (ellipse.Line, ellipse.LineWidth));

        var second = deck.Slides[1];
        Assert.Equal([0xFFF2CC], second.Background);
        var picture = second.Shapes.Single(s => s.Picture is not null);
        Assert.Equal(0.25, picture.Crop[0]);
        Assert.Equal(SampleFiles.Png, picture.Picture!.Data);
        var table = second.Shapes.Single(s => s.Table is not null).Table!;
        Assert.Equal((0x4472C4, "Quarter", "Ship"), (table.Rows[0].Cells[0].Fill, ((FlowParagraph)table.Rows[0].Cells[0].Blocks[0]).Text, ((FlowParagraph)table.Rows[1].Cells[1].Blocks[0]).Text));
    }

    [Fact]
    public async Task Files_that_only_claim_to_be_office_files_fail_with_an_error()
    {
        foreach (var name in (string[])["a.docx", "a.xlsx", "a.pptx"])
        {
            var path = Path.Combine(_folder, name);
            await File.WriteAllBytesAsync(path, SampleFiles.Png, Ct);
            await Assert.ThrowsAnyAsync<Exception>(() => name.EndsWith("docx", StringComparison.Ordinal) ? WordReader.ReadAsync(path, Ct) : name.EndsWith("xlsx", StringComparison.Ordinal) ? Workbook.OpenAsync(path, Ct) : SlidesReader.ReadAsync(path, Ct));
            File.Delete(path); // nothing keeps it open
        }
    }

    [Fact(Explicit = true)]
    public void Write_the_samples_for_the_checks_of_the_app()
    {
        var folder = Environment.GetEnvironmentVariable("QUICKLOOK_SAMPLES") ?? throw new InvalidOperationException("Set QUICKLOOK_SAMPLES to a folder.");
        Directory.CreateDirectory(folder);
        SampleFiles.Workbook(folder);
        SampleFiles.Document(folder);
        SampleFiles.Presentation(folder);
        SampleFiles.RichText(folder);
        SampleFiles.MarkdownFile(folder);
        SampleFiles.Archives(folder);
    }
}
