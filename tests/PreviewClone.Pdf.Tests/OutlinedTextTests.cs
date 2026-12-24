using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.DirectTextRenderer;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Generated FreeText appearances of text that Helvetica cannot show. PDFium's rendering of the saved file is compared with
/// Direct2D's rendering of the same text, which shares no code with the engine.
/// </summary>
public sealed class OutlinedTextTests(PdfFixture fixture)
{
    private const double PageWidth = 400;
    private const double PageHeight = 300;
    private const double Scale = 4;

    private const string Cyrillic = "Съешь же ещё этих мягких французских булок, да выпей чаю. ВЕЛИКИЙ ЦЕНТР ОБЪЁМА ЖЮРИ";
    private const string Chinese = "天地玄黄，宇宙洪荒。日月盈昃，辰宿列张。寒来暑往，秋收冬藏。";
    private const string Arabic = "مرحبا بالعالم، هذا نص عربي 123";
    private const string Vietnamese = "ẮẰẲẴẶắằẳẵặẤẦẨẪẬấầẩẫậẾỀỂỄỆếềểễệỐỒỔỖỘốồổỗộ";

    private static readonly RectD s_box = new(40, 60, 200, 180);
    private static readonly ColorRgba s_blue = new(0, 0, 255, 255);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static TheoryData<string> Texts() =>
    [
        Chinese,
        Cyrillic,
        Arabic,
        Vietnamese,
        "Mixed 混合文字 text with 中文 and English words that wrap 換行",
        "\U0001F600 smile \U0001F680 \U0001F468\u200D\U0001F469\u200D\U0001F467 \u2764\uFE0F ok",
        "क्षत्रिय हिन्दी में लिखा गया पाठ",
        "e\u0301te\u0301 a\u0308 n\u0303 x\u0302\u0323",
        "ภาษาไทยที่นี่",
        "שלום עולם (abc) 42",
        "日本語テキスト 한국어 𠀀𠮷",
        "a → b ≤ c ✓ ∑ λ",
        "tab\there",
    ];

    // ------------------------------------------------------------------ text that Helvetica shows

    /// <summary>What was written before outlines existed (hashes of the content, the extra glyph names and the size).</summary>
    [Theory]
    [InlineData("ascii", "box", "08909CD541D91909BEBC4601A313D0E9")]
    [InlineData("ascii", "form", "3885A0BF0F1F15D3A67E9A6415724E18")]
    [InlineData("ascii", "comb", "8B8465B3BA534423A02F097920367F8A")]
    [InlineData("winansi", "box", "BCE9E947DAB4E1BBCF8F59DB202D02A0")]
    [InlineData("winansi", "form", "9F3877A605AD519F95719BF999227010")]
    [InlineData("winansi", "comb", "3C01F45C940421CBED9D4F3E364FE92C")]
    [InlineData("turkish", "box", "9EA91B4612E4059CC8EF7DC1DDE52A0E")]
    [InlineData("turkish", "form", "DA5A150385427BE927233BDD1A7DE51B")]
    [InlineData("turkish", "comb", "05E673868EC7417594070E5F44BCB32C")]
    [InlineData("polish", "box", "1A15C98FC9FE38C38503370E3413A4A7")]
    [InlineData("polish", "form", "F3B68D2C07FDE55E4D7977E1D553CD64")]
    [InlineData("polish", "comb", "D06533CFF3A6F0B972FF279C85D076D8")]
    [InlineData("vietnamese", "box", "5175DDEA924B3BE85FEDF1C1C71DE329")]
    [InlineData("vietnamese", "form", "CE3B382641B5E9CEC919553B8770D93E")]
    [InlineData("vietnamese", "comb", "64002A3B507849658F9DD362AB87F7FD")]
    [InlineData("romanian", "box", "3F6FCED1D296569E90CD89311444F034")]
    [InlineData("romanian", "form", "62DB43A0A62AB1A6544E7C5766E632CE")]
    [InlineData("romanian", "comb", "9729C75BC8EC102CDF026F3BD08A9DDD")]
    public void LatinText_IsWrittenExactlyAsBefore(string language, string mode, string hash)
    {
        var text = language switch
        {
            "ascii" => "Text box with enough words to need a second line, and (brackets) \\ too",
            "winansi" => "Größe: 12 € – “naïve” café… ½ × 3 ÷ 4 ± ß Æ Ø Œ ™",
            "turkish" => "Gülşen Yılmaz, İstanbul'da ğ Ğ",
            "polish" => "Zażółć gęślą jaźń\nPchnąć w tę łódź",
            "vietnamese" => "Tiếng Việt: ẩm thực, đường phố",
            _ => "Știință și țară",
        };
        var red = new ColorRgba(200, 0, 0, 255);

        var a = mode switch
        {
            "box" => AppearanceStreams.FreeText(new RectD(40, 100, 150, 60), text, 12, 0, red, ColorRgba.White, 2, s_blue, wrap: true),
            "form" => AppearanceStreams.FreeText(new RectD(40, 100, 220, 24), text, null, 0, red, null, 0),
            _ => AppearanceStreams.FreeText(new RectD(40, 100, 220, 24), text, 10, 12, red, null, 0),
        };

        Assert.NotNull(a);
        var written = a.Content + "|" + string.Join(",", a.Differences.Select(d => $"{d.Code}={d.GlyphName}")) + "|" + a.FontSize.ToString("R", CultureInfo.InvariantCulture);
        Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(written)))[..32]);
        Assert.Equal(AppearanceStreams.FontResourceName, a.FontResourceName);
    }

    // ------------------------------------------------------------------ text that needs outlines

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task TextBox_ShowsInEveryViewer_WhatTheCanvasShows(string text)
    {
        RequireFonts(text);
        var (handle, bytes) = await WriteAsync(TextBox(text));

        // The box has a border of 2 points and a padding of 2.
        var expected = Draw(PageWidth, PageHeight, Scale, new Piece(text, "Segoe UI", 12, s_box.Left + 4, PageHeight - s_box.Bottom + 4, s_box.Width - 8));

        await AssertShowsAsync(handle, expected);
        AssertHasNoWrongCodes(bytes);
        var read = Assert.Single(await handle.GetAnnotationsAsync(0, Ct));
        Assert.Equal(text, read.Contents);
        Assert.Equal(s_blue, read.BorderColor);
    }

    [Theory]
    [MemberData(nameof(Texts))]
    public async Task FormText_ShowsInEveryViewer_WhatTheCanvasShows(string text)
    {
        RequireFonts(text);
        var field = new RectD(20, 200, 360, 24);
        var (handle, bytes) = await WriteAsync(FormText(text, field) with { FontSize = 7 });

        // One line that does not wrap; the capital letters are centred in the field.
        var baseline = PageHeight - (field.Top + ((field.Height - (7 * 0.718)) / 2));
        var expected = Draw(PageWidth, PageHeight, Scale, new Piece(text, "Arial", 7, field.Left + 2, baseline, Baseline: true));

        await AssertShowsAsync(handle, expected);
        AssertHasNoWrongCodes(bytes);
        Assert.Equal(text, Assert.Single(await handle.GetAnnotationsAsync(0, Ct)).Contents);
    }

    [Fact]
    public async Task FormText_OfSeveralLines_KeepsTheLineDistanceOfHelvetica()
    {
        const string Text = "第一行\nвторая\r\nثالث";
        RequireFonts(Text);
        var field = new RectD(20, 100, 200, 60);
        var (handle, _) = await WriteAsync(FormText(Text, field) with { FontSize = 12 });

        var first = PageHeight - (field.Bottom - 2 - (12 * 0.8));
        var pieces = Text.Split('\n').Select((line, i) => new Piece(line.TrimEnd('\r'), "Arial", 12, field.Left + 2, first + (i * 12 * 1.15), Baseline: true)).ToArray();

        await AssertShowsAsync(handle, Draw(PageWidth, PageHeight, Scale, pieces));
    }

    [Theory]
    [InlineData("王小明1990")]
    [InlineData("Ж\U0001F600e\u0301𠀀क्षि7")]
    public async Task CombCells_HoldOneCharacterEach_HoweverManyCodesItTakes(string text)
    {
        RequireFonts(text);
        var field = new RectD(20, 200, 200, 30);
        var (handle, _) = await WriteAsync(FormText(text, field) with { FontSize = 14, CombCells = 10 });

        var characters = new List<string>();
        for (var e = StringInfo.GetTextElementEnumerator(text); e.MoveNext();)
        {
            characters.Add(e.GetTextElement());
        }

        var baseline = PageHeight - (field.Top + ((field.Height - (14 * 0.718)) / 2));
        var pieces = characters.Select((c, i) => new Piece(c, "Arial", 14, field.Left + (i * 20), baseline, Baseline: true, CenterWidth: 20)).ToArray();

        await AssertShowsAsync(handle, Draw(PageWidth, PageHeight, Scale, pieces));
    }

    [Fact]
    public async Task ATextBox_BreaksAWordThatIsWiderThanTheBox_AndDrawsNothingOutside()
    {
        var text = new string('Ж', 60) + " " + string.Concat(Enumerable.Repeat(Chinese, 40));
        RequireFonts(text);
        var (handle, _) = await WriteAsync(TextBox(text));

        var expected = Draw(PageWidth, PageHeight, Scale, new Piece(text, "Segoe UI", 12, s_box.Left + 4, PageHeight - s_box.Bottom + 4, s_box.Width - 8));
        CutBelow(expected, s_box.Top + 2);
        await AssertShowsAsync(handle, expected);
        Assert.True(AppearanceStreams.FreeText(s_box, text, 12, 0, ColorRgba.Black, null, 2, s_blue, wrap: true)!.Content.Length < 1_500_000, "lines below the box are written");
    }

    [Theory]
    [InlineData("Hello 天地 end", true)]
    [InlineData("Привет", true)]
    [InlineData("Gülşen Yılmaz", false)]
    public async Task APlainTextBox_IsNotLeftToPdfium_WhichDropsWhatWinAnsiDoesNotHave(string text, bool outlined)
    {
        RequireFonts(text);
        var record = TextBox(text) with { BorderColor = null };
        var (handle, _) = await WriteAsync(record);

        // Rendering makes PDFium write an appearance of its own into a box that has none, and the next save would keep it.
        await handle.RenderAsync(new PdfRenderRequest(0, 1, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        var (reopened, bytes) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle);

        if (outlined)
        {
            AssertHasNoWrongCodes(bytes);
            await AssertShowsAsync(reopened, Draw(PageWidth, PageHeight, Scale, new Piece(text, "Segoe UI", 12, s_box.Left + 4, PageHeight - s_box.Bottom + 4, s_box.Width - 8)), new RectD(44, 64, 192, 172));
        }
        else
        {
            var reader = PdfFileReader.Open(bytes);
            var normal = Assert.IsType<PdfStream>(reader.Resolve(reader.ResolveDictionary(Assert.Single(FreeTexts(bytes))["AP"])!["N"]));
            var fonts = reader.ResolveDictionary(reader.ResolveDictionary(normal.Dictionary["Resources"])!["Font"])!;
            var names = ((PdfArray)reader.Resolve(reader.ResolveDictionary(reader.ResolveDictionary(fonts[AppearanceStreams.FontResourceName])!["Encoding"])!["Differences"])!).Items.OfType<PdfName>().Select(n => n.Value);
            Assert.Equal(["scedilla", "dotlessi"], names);
        }

        var read = Assert.Single(await reopened.GetAnnotationsAsync(0, Ct));
        Assert.True(AnnotationRecordMatcher.SameContent(read, record), $"{read} is not {record}");
        Assert.Null(read.BorderColor);
        Assert.Null(read.FontSize);
    }

    [Fact]
    public async Task ATextBoxInAnEncryptedFile_IsDrawnToo()
    {
        RequireFonts(Chinese);
        var bytes = EncryptedPdfFactory.Encrypt(BlankPdf(), EncryptionProfile.AesR6, HostilePdfs.User, HostilePdfs.Owner);
        var (handle, written) = await WriteAsync(TextBox(Chinese), bytes, HostilePdfs.User);

        await AssertShowsAsync(handle, Draw(PageWidth, PageHeight, Scale, new Piece(Chinese, "Segoe UI", 12, s_box.Left + 4, PageHeight - s_box.Bottom + 4, s_box.Width - 8)));
        Assert.Empty(QpdfCheck.Decrypt(written, HostilePdfs.Owner).Problems);
    }

    [Fact]
    public async Task ScrubbingTheText_RemovesItsOutlines_WhichNoSearchWouldFind()
    {
        RequireFonts(Chinese);
        var (_, bytes) = await WriteAsync(TextBox(Chinese));
        Assert.NotNull(Assert.Single(FreeTexts(bytes))["AP"]);

        var scrubbed = PdfSanitizer.Rewrite(bytes, new PdfSanitizeOptions { RedactedText = ["宇宙洪荒"] }, out var statistics);

        var box = Assert.Single(FreeTexts(scrubbed));
        Assert.Null(box["AP"]);
        Assert.DoesNotContain("宇宙洪荒", ((PdfString)box["Contents"]!).ToText(), StringComparison.Ordinal);
        Assert.Equal(1, statistics.StringsScrubbed);
        Assert.DoesNotContain(PdfRawInspector.ScanStreams(scrubbed), s => s.Decoded is { } d && Encoding.Latin1.GetString(d).Contains(" cm\n", StringComparison.Ordinal));
    }

    [Fact]
    public async Task FlattenedText_KeepsItsShapes()
    {
        RequireFonts(Chinese);
        var handle = fixture.Handle(await fixture.OpenAsync(BlankPdf()));
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, [TextBox(Chinese)], Ct);
        var (flat, _) = await M3TestHelpers.SaveAndReopenAsync(fixture, handle, PdfSaveOptions.Default with { FlattenAnnotations = true });

        Assert.Empty(await flat.GetAnnotationsAsync(0, Ct));
        await AssertShowsAsync(flat, Draw(PageWidth, PageHeight, Scale, new Piece(Chinese, "Segoe UI", 12, s_box.Left + 4, PageHeight - s_box.Bottom + 4, s_box.Width - 8)));
    }

    // ------------------------------------------------------------------ text that cannot be drawn

    [Theory]
    [InlineData("private use")]
    [InlineData("half a pair")]
    [InlineData("unassigned")]
    public async Task TextWithoutAGlyph_GetsNoAppearance(string what)
    {
        // Half a surrogate pair does not survive as test data.
        var text = what + " " + (what switch { "private use" => '\uE123', "half a pair" => '\uD83D', _ => '\u0378' }) + " here";
        var box = TextBox(text);
        var form = FormText(text, new RectD(20, 20, 200, 20));
        var (handle, bytes) = await WriteAsync([box, form], BlankPdf());

        Assert.All(FreeTexts(bytes), a => Assert.Null(a["AP"]));
        var read = await handle.GetAnnotationsAsync(0, Ct);
        var after = Assert.Single(read, r => r.Id == box.Id);
        Assert.Equal(s_blue, after.BorderColor);
        Assert.Equal(box.Stroke, after.Stroke);
        Assert.Equal(AnnotationPrivateMarkers.FormText, Assert.Single(read, r => r.Id == form.Id).PrivateMarker);
        if (!text.Contains('\uD83D', StringComparison.Ordinal))
        {
            Assert.All(read, r => Assert.Equal(text, r.Contents)); // PDFium does not keep half a pair
        }
    }

    // ------------------------------------------------------------------ long text

    [Theory]
    [InlineData("chinese")]
    [InlineData("emoji")]
    [InlineData("mixed")]
    public async Task AVeryLongText_IsDrawnAsFarAsItIsVisible_WithoutHoldingUpTheWorker(string kind)
    {
        // DirectWrite takes minutes for a million characters that come from a fallback font.
        var unit = kind switch { "chinese" => Chinese, "emoji" => "\U0001F600\U0001F680", _ => "word 字 слово " };
        RequireFonts(unit);
        var text = string.Concat(Enumerable.Repeat(unit, 1_200_000 / unit.Length));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var box = AppearanceStreams.FreeText(s_box, text, 12, 0, ColorRgba.Black, ColorRgba.White, 2, s_blue, wrap: true);
        var line = AppearanceStreams.FreeText(new RectD(20, 200, 360, 24), text, 9, 0, ColorRgba.Black, null, 0);
        var elapsed = watch.Elapsed;

        Assert.NotNull(box);
        Assert.NotNull(line);
        Assert.True(elapsed < TimeSpan.FromSeconds(3), $"it took {elapsed}");
        Assert.Equal(AppearanceStreams.FreeText(new RectD(20, 200, 360, 24), text[..(unit.Length * 1000)], 9, 0, ColorRgba.Black, null, 0)!.Content, line.Content);

        var (handle, _) = await WriteAsync(TextBox(text));
        var visible = text[..(unit.Length * (1_000 / unit.Length))];
        var expected = Draw(PageWidth, PageHeight, Scale, new Piece(visible, "Segoe UI", 12, s_box.Left + 4, PageHeight - s_box.Bottom + 4, s_box.Width - 8));
        CutBelow(expected, s_box.Top + 2);
        await AssertShowsAsync(handle, expected);
        Assert.Equal(text.Length, Assert.Single(await handle.GetAnnotationsAsync(0, Ct)).Contents!.Length);
    }

    [Fact]
    public async Task ATextOfManyPieces_BreaksItsLinesWhereTheCanvasDoes()
    {
        // About 5,000 characters on one page, with paragraphs, right-to-left words and very long words in between.
        var parts = new[] { Chinese, "word ", Cyrillic + "\n", Arabic + " ", "\U0001F600", new string('Щ', 90) + " ", "क्षत्रिय ", "\n\n" };
        RequireFonts(string.Concat(parts));
        var text = string.Concat(Enumerable.Range(0, 300).Select(i => parts[i * i % parts.Length] + i.ToString(CultureInfo.InvariantCulture)));
        Assert.True(text.Length > 3_000, $"{text.Length}");
        var box = new RectD(2, 2, 396, 296);
        var (handle, _) = await WriteAsync(TextBox(text) with { Bounds = box, FontSize = 4 });

        var expected = Draw(PageWidth, PageHeight, Scale, new Piece(text, "Segoe UI", 4, box.Left + 4, PageHeight - box.Bottom + 4, box.Width - 8));
        CutBelow(expected, box.Top + 2);
        await AssertShowsAsync(handle, expected);
    }

    [Theory]
    [InlineData("a page of tiny Chinese")]
    [InlineData("invisible characters")]
    [InlineData("one character of a million marks")]
    public void TextThatWouldTakeTooMuch_GetsNoAppearance(string what)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var (text, size, cells) = what switch
        {
            "a page of tiny Chinese" => (string.Concat(Enumerable.Repeat(Chinese, 10_000)), 1.0, 0),
            "invisible characters" => ("字" + new string('\u200B', 1_000_000), 12.0, 0),
            _ => ("x" + new string('\u0301', 1_000_000), 12.0, 5),
        };

        Assert.Null(AppearanceStreams.FreeText(new RectD(0, 0, 595, 842), text, size, cells, ColorRgba.Black, null, 1, s_blue, wrap: true));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"it took {watch.Elapsed}");
    }

    [Fact]
    public void AFullPageOfChinese_IsDrawn()
    {
        // 2,500 characters: an A4 page at 12 points.
        const string Characters = "的一是不了人我在有他这中大来上国个到说们为子和你地出道也时年得就那要下以生会自着去之过家学对可她里后小么心多天而能好都然没日于起还发成事只作当想看文无开手十用主行方又如前所本见经头面公同三已老从动两长";
        RequireFonts(Characters);
        var text = string.Concat(Enumerable.Repeat(Characters, 30))[..2_500];

        var appearance = AppearanceStreams.FreeText(new RectD(0, 0, 595, 842), text, 12, 0, ColorRgba.Black, null, 1, s_blue, wrap: true);

        Assert.NotNull(appearance);
        TestContext.Current.TestOutputHelper?.WriteLine($"{appearance.Content.Length:N0} bytes");
        Assert.True(appearance.Content.All(char.IsAscii));
    }

    // ------------------------------------------------------------------ helpers

    private static AnnotationRecord TextBox(string text)
        => new(Guid.NewGuid(), AnnotationKind.FreeText, 0, s_box, ColorRgba.Black, ColorRgba.White, 2, text, null, null, null, null, null, false) { BorderColor = s_blue };

    private static AnnotationRecord FormText(string text, RectD field)
        => new(Guid.NewGuid(), AnnotationKind.FreeText, 0, field, ColorRgba.Black, null, 0, text, null, null, null, null, null, false)
        {
            PrivateMarker = AnnotationPrivateMarkers.FormText,
            HasBorder = false,
            FontSize = 12,
        };

    private static byte[] BlankPdf()
    {
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var page = b.Add(string.Create(CultureInfo.InvariantCulture, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] >>"));
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        return b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R >>"), " /ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>]");
    }

    /// <summary>Removes what the appearance cuts off at the lower border of a box.</summary>
    private static void CutBelow(bool[,] ink, double bottom)
    {
        for (var y = (int)Math.Round((PageHeight - bottom) * Scale); y < ink.GetLength(0); y++)
        {
            for (var x = 0; x < ink.GetLength(1); x++)
            {
                ink[y, x] = false;
            }
        }
    }

    private static IReadOnlyList<PdfDictionary> FreeTexts(byte[] file)
    {
        var reader = PdfFileReader.Open(file, HostilePdfs.User);
        return ((PdfArray)reader.Resolve(reader.GetPages()[0]["Annots"])!).Items.Select(reader.ResolveDictionary).OfType<PdfDictionary>().Where(a => a.GetName("Subtype") == "FreeText").ToList();
    }

    /// <summary>The appearance draws paths; it does not show codes of a font that has no such glyphs.</summary>
    private static void AssertHasNoWrongCodes(byte[] file)
    {
        var reader = PdfFileReader.Open(file);
        var normal = Assert.IsType<PdfStream>(reader.Resolve(reader.ResolveDictionary(Assert.Single(FreeTexts(file))["AP"])!["N"]));
        var content = Encoding.Latin1.GetString(PdfFilters.Decode(normal, reader.Resolve)!);
        Assert.DoesNotContain(" Tj", content, StringComparison.Ordinal);
        Assert.Contains(" c\n", content, StringComparison.Ordinal);
    }

    private Task<(PdfiumDocumentHandle Handle, byte[] Bytes)> WriteAsync(AnnotationRecord record) => WriteAsync([record], BlankPdf());

    private Task<(PdfiumDocumentHandle Handle, byte[] Bytes)> WriteAsync(AnnotationRecord record, byte[] file, string password) => WriteAsync([record], file, password);

    private async Task<(PdfiumDocumentHandle Handle, byte[] Bytes)> WriteAsync(IReadOnlyList<AnnotationRecord> records, byte[] file, string? password = null)
    {
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(file), password));
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, records, Ct);
        var path = fixture.NewPath("text.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
        return (fixture.Handle(await fixture.OpenAsync(path, password)), await File.ReadAllBytesAsync(path, Ct));
    }

    /// <summary>Compares PDFium's rendering with the reference: the same ink in the same places, and no other ink.</summary>
    /// <param name="handle">The saved file.</param>
    /// <param name="expected">The reference.</param>
    /// <param name="inside">The only part of the page to look at, for a box with a dark border.</param>
    private static async Task AssertShowsAsync(PdfiumDocumentHandle handle, bool[,] expected, RectD? inside = null)
    {
        var image = await handle.RenderAsync(new PdfRenderRequest(0, Scale, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        var actual = new bool[expected.GetLength(0), expected.GetLength(1)];
        for (var y = 0; y < actual.GetLength(0); y++)
        {
            for (var x = 0; x < actual.GetLength(1); x++)
            {
                var isInside = inside is not { } r || (x >= r.Left * Scale && x < r.Right * Scale && y >= (PageHeight - r.Bottom) * Scale && y < (PageHeight - r.Top) * Scale);
                actual[y, x] = isInside && image.GetPixel(x, y)[0] < 128; // the blue channel: the blue border is not ink
            }
        }

        var (missing, wanted) = Coverage(expected, actual);
        var (extra, drawn) = Coverage(actual, expected);
        Assert.True(wanted > 100, "the reference is empty");
        Assert.True(missing > 0.97 && extra > 0.97, $"{missing:P1} of {wanted:N0} expected pixels are drawn, {extra:P1} of {drawn:N0} drawn pixels are expected");
    }
}
