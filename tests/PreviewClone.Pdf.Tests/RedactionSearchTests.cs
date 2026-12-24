using System.Globalization;
using System.Text;
using System.Xml.Linq;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.HidingPlaces;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Redacted text that a PDF repeats outside its pages, in every spelling a program may use: it has to be gone from the written
/// file, or the report has to name the place. Harmless content has to stay, and ordinary files must not raise warnings.
/// </summary>
public sealed class RedactionSearchTests(PdfFixture fixture)
{
    private static readonly RectD s_name = new(128, 690, 300, 24);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // ------------------------------------------------------------------ text strings

    public static TheoryData<string, byte[]> Spellings()
    {
        const string decomposed = "Ju\u0308rgen Wei\u00DFflu\u00DF";
        return new()
        {
            { "PDFDocEncoding", Encoding.Latin1.GetBytes(Kept + " " + Name) },
            { "PDFDocEncoding with a ligature", Encoding.Latin1.GetBytes(Kept + " J\u00FCrgen Wei\u00DF\u0094u\u00DF") },
            { "UTF-16BE", Utf16(Kept + " " + Name) },
            { "UTF-16LE", Utf16(Kept + " " + Name, bigEndian: false) },
            { "UTF-8 with a mark", [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(Kept + " " + Name)] },
            { "UTF-8 without a mark", Encoding.UTF8.GetBytes(Kept + " " + Name) },
            { "decomposed accents", Utf16(Kept + " " + decomposed) },
            { "a ligature", Utf16(Kept + " J\u00FCrgen Wei\u00DF\uFB02u\u00DF") },
            { "language escapes", Utf16(Kept + " \u001B\u6465\u4445\u001BJ\u00FCrgen \u001B\u656E\u001BWei\u00DFflu\u00DF") },
            { "soft hyphens", Utf16(Kept + " J\u00FCr\u00ADgen Wei\u00DF\u00ADflu\u00DF") },
            { "characters without a width", Utf16(Kept + " J\u00FCrgen\u200B \u200EWei\u00DF\u200Dflu\u00DF") },
            { "special spaces", Utf16(Kept + " J\u00FCrgen\u00A0\u2009Wei\u00DFflu\u00DF") },
            { "no space", Utf16(Kept + " J\u00FCrgenWei\u00DFflu\u00DF") },
            { "capitals", Encoding.Latin1.GetBytes(Kept + " J\u00DCRGEN WEISSFLUSS") },
            { "without accents", Encoding.Latin1.GetBytes(Kept + " Jurgen Weissfluss") },
        };
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public async Task Strings_InEverySpelling_AreScrubbed(string spelling, byte[] title)
    {
        var places = new HidingPlaces();
        var outlines = places.Add("null");
        var bookmark = places.Add($"<< /Title {Hex(title)} /Parent {outlines} 0 R /Dest [{places.SecondPageNumber} 0 R /Fit] >>");
        var root = places.Add($"<< /Type /Outlines /First {bookmark} 0 R /Last {bookmark} 0 R /Count 1 >>");
        places.Catalog.Append($" /Outlines {root} 0 R");
        places.Information.Append($" /Subject {Hex(title)}");
        places.FirstPage.Append($" /Annots [<< /Type /Annot /Subtype /Text /Rect [10 10 30 30] /Contents {Hex(title)} >>]");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        var outline = reader.ResolveDictionary(reader.GetCatalog()!["Outlines"])!;
        Assert.Equal((spelling, Kept), (spelling, Text(reader, reader.ResolveDictionary(outline["First"])!["Title"])));
        Assert.Equal((spelling, Kept), (spelling, Text(reader, reader.ResolveDictionary(reader.Trailer["Info"])!["Subject"])));
        var annotations = Assert.IsType<PdfArray>(reader.Resolve(reader.GetPages()[0]["Annots"]));
        Assert.Equal((spelling, Kept), (spelling, Text(reader, reader.ResolveDictionary(annotations[0])!["Contents"])));
    }

    [Theory]
    [InlineData("/A << /S /URI /URI (https://example.invalid/?name=J%C3%BCrgen%20Wei%C3%9Fflu%C3%9F) >>")]
    [InlineData("/A << /S /JavaScript /JS (var n = \"J\\\\u00FCrgen Wei\\\\u00DFflu\\\\xDF\";) >>")]
    [InlineData("/Contents (J&#xFC;rgen Wei&szlig;flu&#223;)")]
    public async Task Strings_WithTheEscapesOfAnotherLanguage_AreScrubbed(string entries)
    {
        var places = new HidingPlaces();
        places.FirstPage.Append($" /Annots [<< /Type /Annot /Subtype /Link /Rect [10 10 30 30] {entries} >>]");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        var link = reader.ResolveDictionary(Assert.IsType<PdfArray>(reader.Resolve(reader.GetPages()[0]["Annots"]))[0])!;
        var action = reader.ResolveDictionary(link["A"]);
        Assert.Equal(string.Empty, Text(reader, action?["URI"] ?? action?["JS"] ?? link["Contents"]));
    }

    [Theory]
    [InlineData("BT /F1 12 Tf 100 700 Td (Akte ) Tj 128 0 Td (Wolken-) Tj -100 -14 Td (bruch) Tj ET")]
    [InlineData("BT /F1 12 Tf 100 700 Td (Akte ) Tj 128 0 Td [(Wol) -20 (ken) 15 (br)] TJ (uch) Tj ET")]
    public async Task Text_ThatThePageDrawsInPieces_IsFoundElsewhere(string content)
    {
        var places = new HidingPlaces { FirstContent = content };
        places.Information.Append(" /Subject (Der Wolkenbruch von Kiel)");

        var (report, reader) = await RedactAsync(places, new RectD(125, 680, 300, 40));

        AssertClean(report);
        Assert.Equal("Der  von Kiel", Text(reader, reader.ResolveDictionary(reader.Trailer["Info"])!["Subject"]));
    }

    [Fact]
    public async Task Text_WithAccentsAsGlyphsOfTheirOwn_IsFoundElsewhere()
    {
        // Old TeX fonts have the dots of an umlaut as a glyph of their own.
        var places = new HidingPlaces { FirstContent = "BT /F1 12 Tf 100 700 Td (Akte ) Tj (M\\250uller) Tj ET" };
        places.Information.Append(" /Subject (Herr M\u00FCller, Kiel)");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        Assert.Equal("Herr , Kiel", Text(reader, reader.ResolveDictionary(reader.Trailer["Info"])!["Subject"]));
    }

    [Fact]
    public async Task IdentifiersAndTables_ThatAreNoText_StayAsTheyAre()
    {
        var places = new HidingPlaces { FirstContent = "BT /F1 12 Tf 100 700 Td (Akte ) Tj (Adobe Japan1 2026) Tj ET /CS1 cs 1 sc 10 10 20 20 re f" };
        places.Resources.Append("/ColorSpace << /CS1 [/Indexed /DeviceRGB 2 (Adobe2026)] >>");
        places.Information.Append(" /CreationDate (D:20261224101500Z) /Subject (Adobe Japan1 2026)");
        var system = places.Add("<< /Registry (Adobe) /Ordering (Japan1) /Supplement 2 >>");
        places.Resources.Append($" /Properties << /P1 << /Info {system} 0 R >> >>");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        var resources = reader.ResolveDictionary(reader.GetPages()[1]["Resources"])!;
        var colours = Assert.IsType<PdfArray>(reader.Resolve(reader.ResolveDictionary(resources["ColorSpace"])!["CS1"]));
        Assert.Equal("Adobe2026", Text(reader, colours[3]));
        var information = reader.ResolveDictionary(reader.Trailer["Info"])!;
        Assert.Equal("D:20261224101500Z", Text(reader, information["CreationDate"]));
        Assert.Equal(string.Empty, Text(reader, information["Subject"]));
        var kept = reader.ResolveDictionary(reader.ResolveDictionary(reader.ResolveDictionary(resources["Properties"])!["P1"])!["Info"])!;
        Assert.Equal(("Adobe", "Japan1"), (Text(reader, kept["Registry"]), Text(reader, kept["Ordering"])));
    }

    // ------------------------------------------------------------------ XMP metadata

    public static TheoryData<string, string> Packets() => new()
    {
        { "hexadecimal references", "<dc:creator>J&#xFC;rgen Wei&#xDF;flu&#xDF;</dc:creator>" },
        { "decimal references", "<dc:creator>&#74;&#252;rgen&#32;Wei&#223;flu&#223;</dc:creator>" },
        { "a section of characters", "<dc:creator><![CDATA[J\u00FCrgen]]> Wei<![CDATA[\u00DFflu\u00DF]]></dc:creator>" },
        { "an attribute", "xmp:Nickname=\"J&#xFC;rgen Wei\u00DFflu&#223;\"" },
        { "several elements", "<dc:creator><rdf:Seq><rdf:li>J\u00FCrgen</rdf:li>\n   <rdf:li>Wei\u00DFflu\u00DF</rdf:li></rdf:Seq></dc:creator>" },
        { "pieces of a word", "<dc:description>J\u00FCr<pdfx:b>gen Wei</pdfx:b>\u00DFflu\u00DF</dc:description>" },
        { "a comment", "<dc:creator>Somebody</dc:creator><!-- J\u00FCrgen Wei\u00DFflu\u00DF -->" },
        { "the name of a property", "<pdfx:J\u00FCrgen\u21820020Wei\u00DFflu\u00DF>1</pdfx:J\u00FCrgen\u21820020Wei\u00DFflu\u00DF>" },
        { "markup as text", "<dc:description>&lt;p&gt;J&amp;uuml;rgen Wei&amp;szlig;flu&amp;szlig;&lt;/p&gt;</dc:description>" },
    };

    [Theory]
    [MemberData(nameof(Packets))]
    public async Task Metadata_InEverySpellingAndEncoding_IsRemoved(string spelling, string properties)
    {
        Encoding[] encodings = [new UTF8Encoding(false), new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, true), new UnicodeEncoding(true, false), new UTF32Encoding(true, true), new UTF32Encoding(false, false)];
        foreach (var encoding in encodings)
        {
            byte[] packet = [.. encoding.GetPreamble(), .. encoding.GetBytes(Packet(properties))];
            var places = new HidingPlaces();
            places.Catalog.Append($" /Metadata {places.AddStream(packet, "/Type /Metadata /Subtype /XML")} 0 R");

            // A writer that forgets the type: the entry of the page says what it is.
            places.SecondPage.Append($" /Metadata {places.AddStream(packet)} 0 R");

            var (report, reader) = await RedactAsync(places);

            AssertClean(report);
            Assert.Null(reader.Resolve(reader.GetCatalog()!["Metadata"]));
            Assert.True(reader.Resolve(reader.GetPages()[1]["Metadata"]) is null, $"{spelling}, {encoding.WebName}");
        }
    }

    [Fact]
    public async Task Metadata_ThatIsHarmless_Stays_InEveryEncoding()
    {
        Encoding[] encodings = [new UTF8Encoding(false), new UTF8Encoding(true), new UnicodeEncoding(false, true), new UnicodeEncoding(true, false), new UTF32Encoding(true, true)];
        foreach (var encoding in encodings)
        {
            byte[] packet = [.. encoding.GetPreamble(), .. encoding.GetBytes(Packet("<dc:creator>J&#xF6;rg Wei&#xDF;</dc:creator>"))];
            var places = new HidingPlaces();
            places.Catalog.Append($" /Metadata {places.AddStream(packet, "/Type /Metadata /Subtype /XML")} 0 R");

            var (report, reader) = await RedactAsync(places);

            AssertClean(report);
            Assert.Equal(packet, PdfFilters.Decode(Assert.IsType<PdfStream>(reader.Resolve(reader.GetCatalog()!["Metadata"]))));
        }
    }

    [Theory]
    [InlineData("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><broken></x:xmpmeta>")]
    [InlineData("<!DOCTYPE x [<!ENTITY n \"J&#252;rgen\">]><x>&n;</x>")]
    [InlineData("<\u0001\u0002\u0003\u0004")]
    [InlineData("no markup at all")]
    public async Task Metadata_ThatNobodyCanRead_IsRemoved_AndTheUserIsTold(string packet)
    {
        var places = new HidingPlaces();
        places.Catalog.Append($" /Metadata {places.AddStream(Encoding.UTF8.GetBytes(packet), "/Type /Metadata /Subtype /XML")} 0 R");

        var (report, reader) = await RedactAsync(places);

        Assert.True(report.Verified);
        Assert.Contains("Metadata of the PDF could not be read", Assert.Single(report.Warnings), StringComparison.Ordinal);
        Assert.Null(reader.Resolve(reader.GetCatalog()!["Metadata"]));
    }

    [Fact]
    public async Task Metadata_WithAPictureOfThePage_LosesThePicture_AndKeepsTheRest()
    {
        var places = new HidingPlaces();
        var packet = Packet("<xmp:Thumbnails><rdf:Alt><rdf:li rdf:parseType=\"Resource\"><xmpGImg:width>2</xmpGImg:width><xmpGImg:image>/9j/PICTURE</xmpGImg:image></rdf:li></rdf:Alt></xmp:Thumbnails><dc:title>Kept title</dc:title>");
        places.Catalog.Append($" /Metadata {places.AddStream(Encoding.UTF8.GetBytes(packet), "/Type /Metadata /Subtype /XML")} 0 R");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        var written = Encoding.UTF8.GetString(PdfFilters.Decode(Assert.IsType<PdfStream>(reader.Resolve(reader.GetCatalog()!["Metadata"])))!);
        Assert.DoesNotContain("PICTURE", written, StringComparison.Ordinal);
        Assert.Contains("<dc:title>Kept title</dc:title>", written, StringComparison.Ordinal);
        Assert.EndsWith("<?xpacket end=\"w\"?>", written, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ rich text, scripts, long texts, forms

    [Theory]
    [InlineData("<p>Akte J&#xFC;rgen Wei&#223;flu\u00DF, Kiel</p>", "Akte , Kiel")]
    [InlineData("<p>Akte J\u00FCrgen <b>Wei\u00DF</b>flu\u00DF</p>", null)]
    public async Task RichText_IsScrubbed_OrRemovedWhenTheTextIsInPieces(string body, string? expected)
    {
        var rich = $"<?xml version=\"1.0\"?><body xmlns=\"http://www.w3.org/1999/xhtml\">{body}</body>";
        foreach (var isStream in new[] { false, true })
        {
            var places = new HidingPlaces();
            var value = isStream ? $"{places.AddStream(Utf16(rich))} 0 R" : Hex(Utf16(rich));
            places.FirstPage.Append($" /Annots [<< /Type /Annot /Subtype /Text /Rect [10 10 30 30] /Contents (note) /RC {value} >>]");

            var (report, reader) = await RedactAsync(places);

            AssertClean(report);
            var note = reader.ResolveDictionary(Assert.IsType<PdfArray>(reader.Resolve(reader.GetPages()[0]["Annots"]))[0])!;
            var written = reader.Resolve(note["RC"]) switch
            {
                PdfStream s => new PdfString(PdfFilters.Decode(s)!, false).ToText(),
                PdfString s => s.ToText(),
                _ => string.Empty,
            };
            if (expected is null)
            {
                Assert.Equal((isStream, string.Empty), (isStream, written));
            }
            else
            {
                Assert.Contains($"<p>{expected}</p>", written, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public async Task ScriptsAndLongValues_InStreams_AreScrubbed()
    {
        var places = new HidingPlaces();
        var script = places.AddStream(Encoding.Latin1.GetBytes($"app.alert('{Name}');"));
        var value = places.AddStream(RedactionPdfs.Deflate(Utf16($"Sehr lang: {Name}.")), "/Filter /FlateDecode");
        var field = places.Add($"<< /FT /Tx /T (long) /V {value} 0 R /Type /Annot /Subtype /Widget /Rect [10 10 90 30] >>");
        places.FirstPage.Append($" /Annots [{field} 0 R]");
        places.Catalog.Append($" /OpenAction << /S /JavaScript /JS {script} 0 R >> /AcroForm << /Fields [{field} 0 R] >>");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        Assert.Equal("app.alert('');", Text(reader, reader.ResolveDictionary(reader.GetCatalog()!["OpenAction"])!["JS"]));
        var fields = Assert.IsType<PdfArray>(reader.Resolve(reader.ResolveDictionary(reader.GetCatalog()!["AcroForm"])!["Fields"]));
        Assert.Equal("Sehr lang: .", Text(reader, reader.ResolveDictionary(fields[0])!["V"]));
    }

    public static TheoryData<string, bool, bool> Forms() => new()
    {
        { "<name>J&#xFC;rgen Wei\u00DFflu&#223;</name>", true, false },
        { "<name>J\u00FCrgen Wei\u00DFflu\u00DF</name>", true, true },
        { "<n1>J\u00FCrgen Wei</n1><n2>\u00DFflu\u00DF</n2>", false, true },
        { "<name>J\u00FCrgen</nam>", false, true },
    };

    [Theory]
    [MemberData(nameof(Forms))]
    public async Task XfaForms_AreScrubbed_OrRemovedWithANote(string data, bool isKept, bool inParts)
    {
        var places = new HidingPlaces();
        string[] parts = ["<xdp:xdp xmlns:xdp=\"http://ns.adobe.com/xdp/\">", $"<xfa:datasets xmlns:xfa=\"http://www.xfa.org/schema/xfa-data/1.0/\"><xfa:data><form>{data}<city>Kiel</city></form></xfa:data></xfa:datasets>", "</xdp:xdp>"];
        var entry = inParts
            ? "[" + string.Join(' ', parts.Select((p, i) => $"(part{i}) {places.AddStream(Encoding.UTF8.GetBytes(p))} 0 R")) + "]"
            : $"{places.AddStream(Encoding.UTF8.GetBytes(string.Concat(parts)))} 0 R";
        places.Catalog.Append($" /AcroForm << /Fields [] /XFA {entry} >>");

        var (report, reader) = await RedactAsync(places);

        var form = reader.ResolveDictionary(reader.GetCatalog()!["AcroForm"])!;
        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        if (isKept)
        {
            AssertClean(report);
            var xfa = PdfFilters.Decode(Assert.IsType<PdfStream>(reader.Resolve(form["XFA"])))!;
            Assert.Equal("Kiel", XDocument.Parse(Encoding.UTF8.GetString(xfa)).Root!.Value.Trim());
        }
        else
        {
            Assert.Contains("XFA description of the form", Assert.Single(report.Warnings), StringComparison.Ordinal);
            Assert.Null(form["XFA"]);
        }
    }

    [Fact]
    public async Task XfaForms_ThatAreHarmless_StayAsTheyAre()
    {
        var places = new HidingPlaces();
        var part = places.AddStream("<xdp:xdp xmlns:xdp=\"http://ns.adobe.com/xdp/\"><a>Kiel</a></xdp:xdp>"u8.ToArray());
        places.Catalog.Append($" /AcroForm << /Fields [] /XFA {part} 0 R >>");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        Assert.Contains("Kiel", Text(reader, reader.ResolveDictionary(reader.GetCatalog()!["AcroForm"])!["XFA"]), StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ names

    [Fact]
    public async Task NamedDestinations_GetANeutralName_AndTheirLinksStillWork()
    {
        var places = new HidingPlaces();
        var name = Hex(Encoding.Latin1.GetBytes(Name));
        var target = $"[{places.SecondPageNumber} 0 R /Fit]";
        var leaf1 = places.Add($"<< /Limits [(Anfang) {name}] /Names [(Anfang) [{places.FirstPageNumber} 0 R /Fit] {name} << /D {target} >>] >>");
        var leaf2 = places.Add($"<< /Limits [(Kapitel) (Zusatz)] /Names [(Kapitel) {target} (Zusatz) {target}] >>");
        var outlines = places.Add("null");
        var second = places.Add($"<< /Title (Zusatz) /Parent {outlines} 0 R /Dest (Zusatz) >>");
        var first = places.Add($"<< /Title (Person) /Parent {outlines} 0 R /Next {second} 0 R /Dest {name} >>");
        var root = places.Add($"<< /Type /Outlines /First {first} 0 R /Last {second} 0 R /Count 2 >>");
        places.Catalog.Append($" /Outlines {root} 0 R /Names << /Dests << /Kids [{leaf1} 0 R {leaf2} 0 R] >> >>");
        places.FirstPage.Append($" /Annots [<< /Type /Annot /Subtype /Link /Rect [10 10 30 30] /A << /S /GoTo /D {name} >> >>]");

        var (report, bytes) = await RedactToBytesAsync(places.Build(), s_name);

        AssertClean(report);
        AssertNoName(bytes);
        var handle = fixture.Handle(await fixture.OpenAsync(bytes));
        var outline = await handle.GetOutlineAsync(Ct);
        Assert.Equal([("Person", 1), ("Zusatz", 1)], outline.Select(n => (n.Title, n.PageIndex)));
        var links = await handle.GetLinksAsync(0, Ct);
        Assert.Equal(1, Assert.Single(links).DestinationPageIndex);
    }

    [Fact]
    public async Task NamedDestinations_OfOldFiles_GetANeutralName_AndTheirLinksStillWork()
    {
        var places = new HidingPlaces();
        const string name = "/J#C3#BCrgen#20Wei#C3#9Fflu#C3#9F";
        places.Catalog.Append($" /Dests << /Anfang [{places.FirstPageNumber} 0 R /Fit] {name} [{places.SecondPageNumber} 0 R /Fit] >>");
        places.FirstPage.Append($" /Annots [<< /Type /Annot /Subtype /Link /Rect [10 10 30 30] /Dest {name} >>]");

        var (report, bytes) = await RedactToBytesAsync(places.Build(), s_name);

        AssertClean(report);
        AssertNoName(bytes);
        var handle = fixture.Handle(await fixture.OpenAsync(bytes));
        Assert.Equal(1, Assert.Single(await handle.GetLinksAsync(0, Ct)).DestinationPageIndex);
    }

    [Fact]
    public async Task Names_ThatCannotBeChanged_AreReported()
    {
        var places = new HidingPlaces();
        places.Resources.Append(" /ColorSpace << /CS1 [/Separation /J#FCrgen#20Wei#DFflu#DF /DeviceGray << /FunctionType 2 /Domain [0 1] /N 1 >>] >>");
        places.Information.Append(" /J#FCrgen#20Wei#DFflu#DF (1)");

        var (report, reader) = await RedactAsync(places);

        Assert.False(report.Verified);
        Assert.Contains("a name that the file uses internally", Assert.Single(report.Warnings), StringComparison.Ordinal);
        Assert.Equal(["Producer"], reader.ResolveDictionary(reader.Trailer["Info"])!.Entries.Select(e => e.Key));
    }

    // ------------------------------------------------------------------ page content

    [Theory]
    [InlineData("(J\u00FCrgen Wei\u00DFflu\u00DF und mehr)", true)]
    [InlineData("<FEFF004A00FC007200670065006E0020005700650069 00DF0066006C007500DF0020 0075006E00640020006D006500680072>", true)]
    [InlineData("(J\u00FCrgen Wei\u00DFflu\u00DF und mehr)", false)]
    public async Task ReplacementText_OfMarkedContent_GoesWithTheTextItStandsFor(string text, bool isDirect)
    {
        // Three text objects share the text; the redaction covers the second one, or the first two.
        var places = new HidingPlaces();
        places.Resources.Append($" /Properties << /P1 << /ActualText {text} >> >>");
        var mark = isDirect ? $"/Span << /ActualText {text} /MCID 0 >> BDC" : "/Span /P1 BDC";
        places.FirstContent = $"{mark} BT /F1 12 Tf 100 700 Td (J\u00FCrgen) Tj ET BT /F1 12 Tf 200 700 Td (Wei\u00DFflu\u00DF) Tj ET BT /F1 12 Tf 400 700 Td (und mehr) Tj ET EMC";
        foreach (var (left, kept) in new[] { (190, "J\u00FCrgen"), (90, null) })
        {
            var (report, bytes) = await RedactToBytesAsync(places.Build(), new RectD(left, 690, 300 - left, 24));

            var reader = PdfFileReader.Open(bytes);
            var content = Encoding.Latin1.GetString(reader.GetPageContent(reader.GetPages()[0])!);
            Assert.DoesNotContain("ActualText (J", content, StringComparison.Ordinal);
            var shown = await fixture.Handle(await fixture.OpenAsync(bytes)).GetPageTextAsync(0, Ct);
            Assert.DoesNotContain("flu", shown, StringComparison.Ordinal);
            Assert.Contains("und mehr", shown, StringComparison.Ordinal);
            Assert.Equal(kept is not null, shown.Contains("rgen", StringComparison.Ordinal));
            Assert.DoesNotContain("ActualText", content, StringComparison.Ordinal);
            var property = reader.ResolveDictionary(reader.ResolveDictionary(reader.ResolveDictionary(reader.GetPages()[0]["Resources"])?["Properties"])?["P1"]);
            Assert.Null(isDirect ? null : property?["ActualText"]);
            Assert.False(PdfRawInspector.ContainsText(bytes, "flu\u00DF"));
            AssertClean(report);
        }
    }

    [Theory]
    [InlineData("BT /F1 12 Tf 100 700 Td (J\u00FCr) Tj [(gen Wei\u00DF) -20 (fl) 15 (u\u00DF)] TJ ET")]
    [InlineData("BT /F2 12 Tf 100 700 Td <0105010601070108> Tj <0109010A010B010C010D010E010F0110011101120113> Tj ET")]
    public async Task ACopyOnAnotherPage_IsReportedWithItsPage(string content)
    {
        // The second font has codes of its own that only its character map explains.
        var places = new HidingPlaces { SecondContent = content };
        var map = new StringBuilder("/CIDInit /ProcSet findresource begin 12 dict begin begincmap /CMapName /X def 1 begincodespacerange <0000> <FFFF> endcodespacerange 15 beginbfchar\n");
        for (var i = 0; i < Name.Length; i++)
        {
            map.Append(CultureInfo.InvariantCulture, $"<{0x105 + i:X4}> <{(int)Name[i]:X4}>\n");
        }

        var characters = places.AddStream(Encoding.ASCII.GetBytes(map.Append("endbfchar endcmap end end").ToString()));
        var descriptor = places.Add("<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 >>");
        var descendant = places.Add($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 600 /FontDescriptor {descriptor} 0 R >>");
        places.Fonts.Append($"/F2 {places.Add($"<< /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [{descendant} 0 R] /ToUnicode {characters} 0 R >>")} 0 R");

        var (report, _) = await RedactAsync(places);

        var warning = Assert.Single(report.Warnings);
        Assert.Contains("still occur", warning, StringComparison.Ordinal);
        Assert.Contains("page 2", warning, StringComparison.Ordinal);
        Assert.DoesNotContain("rgen", warning, StringComparison.Ordinal);
        Assert.True(report.Verified);
    }

    [Fact]
    public async Task ACopyThatNoPageShows_IsReported()
    {
        // A form that no page draws, and the replacement text of marked content without a glyph.
        foreach (var content in new[] { $"BT /F1 12 Tf 5 5 Td [(J\u00FCr) -5 (gen Wei\u00DF) 9 (flu\u00DF)] TJ ET", "/Span << /Alt <FEFF004A00FC007200670065006E0020005700650069 00DF0066006C007500DF> >> BDC EMC" })
        {
            var places = new HidingPlaces();
            var form = places.AddStream(Encoding.Latin1.GetBytes(content), "/Type /XObject /Subtype /Form /BBox [0 0 200 20]");
            places.Resources.Append($" /XObject << /Fm1 {form} 0 R >>");

            var (report, _) = await RedactAsync(places);

            Assert.False(report.Verified);
            Assert.Contains("content that the pages do not show", Assert.Single(report.Warnings), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task ChoicesAndCaptionsOfFormFields_AreScrubbed()
    {
        var places = new HidingPlaces();
        var look = places.AddStream(Encoding.Latin1.GetBytes($"BT /F1 12 Tf 5 5 Td ({Name}) Tj ET"), "/Type /XObject /Subtype /Form /BBox [0 0 200 20] /Resources << /Font << /F1 5 0 R >> >>");
        var choice = places.Add($"<< /Type /Annot /Subtype /Widget /FT /Ch /T (pick) /Opt [[(k1) ({Name})] (Other)] /V (k1) /DA (/F1 10 Tf 0 g) /Rect [72 200 272 220] /AP << /N {look} 0 R >> >>");
        var button = places.Add($"<< /Type /Annot /Subtype /Widget /FT /Btn /Ff 65536 /T (go) /MK << /CA (Call {Name}) /RC (x) >> /DA (/F1 10 Tf 0 g) /Rect [72 160 272 180] /AP << /N {look} 0 R >> >>");
        places.SecondPage.Append($" /Annots [{choice} 0 R {button} 0 R]");
        places.Catalog.Append($" /AcroForm << /Fields [{choice} 0 R {button} 0 R] /DR << /Font << /F1 5 0 R >> >> /DA (/F1 10 Tf 0 g) >>");

        var (report, bytes) = await RedactToBytesAsync(places.Build(), s_name);

        AssertClean(report);
        AssertNoName(bytes);
        Assert.True(PdfRawInspector.ContainsText(bytes, "Other"));
    }

    [Fact]
    public async Task ARedactedNumber_IsNotFoundInCoordinatesAndTables()
    {
        // "612 792", "100 700" and "500" are everywhere in a PDF, but not as text.
        var places = new HidingPlaces
        {
            FirstContent = "BT /F1 12 Tf 100 700 Td (Nr ) Tj (100 700) Tj ET BT /F1 12 Tf 100 650 Td (Size ) Tj (612 792) Tj ET BT /F1 12 Tf 100 600 Td (Sum ) Tj (500) Tj ET",
            SecondContent = "BT /F1 12 Tf 100 700 Td [(No) 500 (thing) 500 (here)] TJ ET 500 500 100 700 re f",
        };
        places.Fonts.Append($"/F3 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica-Bold /FirstChar 32 /LastChar 34 /Widths [500 500 500] /Encoding << /Type /Encoding /Differences [32 /space /500] >> >>");

        var report = RedactionReport.Empty;
        foreach (var area in new[] { new RectD(119, 690, 60, 24), new RectD(127, 640, 60, 24), new RectD(127, 590, 60, 24) })
        {
            (report, _) = await RedactToBytesAsync(places.Build(), area);
            AssertClean(report);
            Assert.True(report.GlyphsRemoved is >= 3 and <= 7, $"{report.GlyphsRemoved}");
        }

        // In data of an unknown kind it is a copy like any other.
        var data = places.AddStream("order 612 792 of today"u8.ToArray());
        places.Catalog.Append($" /Extra {data} 0 R");
        (report, _) = await RedactToBytesAsync(places.Build(), new RectD(127, 640, 60, 24));
        Assert.False(report.Verified);
    }

    [Fact]
    public async Task RedactedGlyphsThatNoCharacterMapExplains_AreReported_BecauseCopiesCannotBeFound()
    {
        var places = new HidingPlaces { FirstContent = "BT /F2 12 Tf 100 700 Td <0105010601070108> Tj ET" };
        var descriptor = places.Add("<< /Type /FontDescriptor /FontName /Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 >>");
        var descendant = places.Add($"<< /Type /Font /Subtype /CIDFontType2 /BaseFont /Test /CIDSystemInfo << /Registry (Adobe) /Ordering (Identity) /Supplement 0 >> /DW 600 /FontDescriptor {descriptor} 0 R >>");
        places.Fonts.Append($"/F2 << /Type /Font /Subtype /Type0 /BaseFont /Test /Encoding /Identity-H /DescendantFonts [{descendant} 0 R] >>");
        var (report, bytes) = await RedactToBytesAsync(places.Build(), new RectD(95, 690, 100, 24));

        Assert.True(report.AreasVerified);
        Assert.False(report.Verified);
        Assert.Contains("does not say which characters", Assert.Single(report.Warnings), StringComparison.Ordinal);
        Assert.Equal(4, report.GlyphsRemoved);
        Assert.NotEmpty(bytes);
    }

    [Fact]
    public async Task ACopyInAnAnnotationThatIsKept_IsReportedWithItsPage()
    {
        var places = new HidingPlaces();
        var look = places.AddStream(Encoding.Latin1.GetBytes($"BT /F1 12 Tf 5 5 Td ({Name}) Tj ET"), "/Type /XObject /Subtype /Form /BBox [0 0 200 20] /Resources << /Font << /F1 5 0 R >> >>");
        places.SecondPage.Append($" /Annots [<< /Type /Annot /Subtype /Stamp /Rect [100 100 300 120] /AP << /N {look} 0 R >> >>]");

        var (report, _) = await RedactAsync(places);

        Assert.Contains("page 2", Assert.Single(report.Warnings), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTextOfARemovedTextBox_IsScrubbedToo()
    {
        var places = new HidingPlaces { FirstContent = "BT /F1 12 Tf 100 300 Td (Akte) Tj ET" };
        places.FirstPage.Append($" /Annots [<< /Type /Annot /Subtype /FreeText /DA (/Helv 12 Tf 0 g) /Rect [130 692 280 712] /Contents ({Name}) >>]");
        places.Information.Append($" /Subject (Akte {Name})");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        Assert.Equal(Kept, Text(reader, reader.ResolveDictionary(reader.Trailer["Info"])!["Subject"]));
    }

    // ------------------------------------------------------------------ attachments and private data

    public static TheoryData<string, byte[]> FilesNobodyCanSearch() => new()
    {
        { "report.docx", [0x50, 0x4B, 3, 4, 20, 0, 0, 0, 8, 0, 1, 2, 3] },
        { "photo.png", [0x89, 0x50, 0x4E, 0x47, 13, 10, 26, 10, 0, 0, 0, 13] },
        { "old.pdf", Encoding.ASCII.GetBytes("%PDF-1.4\n1 0 obj") },
        { "letter.rtf", Encoding.ASCII.GetBytes("{\\rtf1 J\\'fcrgen}") },
        { "mail.eml", Encoding.ASCII.GetBytes("Subject: x\r\nContent-Transfer-Encoding: base64\r\n\r\nSsO8cmdlbg==") },
        { "page.html", Encoding.ASCII.GetBytes("<html><img src=\"data:image/png;base64," + new string('A', 400) + "\"/></html>") },
    };

    [Theory]
    [MemberData(nameof(FilesNobodyCanSearch))]
    public async Task AnAttachmentThatCannotBeSearched_IsNamed_AndTheFileIsNotVerified(string name, byte[] data)
    {
        var places = new HidingPlaces();
        places.Attach(name, data);

        var (report, _) = await RedactAsync(places);

        Assert.False(report.Verified);
        var warning = Assert.Single(report.Warnings);
        Assert.Contains("could not be searched", warning, StringComparison.Ordinal);
        Assert.Contains(name, warning, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("invoice.xml", "<invoice><buyer>J&#xFC;rgen Wei\u00DFflu\u00DF</buyer></invoice>")]
    [InlineData("list.csv", "Nr;Name\r\n1;Wei\u00DFflu\u00DF, J.\r\n2;J\u00FCrgen  Wei\u00DFflu\u00DF\r\n")]
    public async Task AnAttachmentWithTheText_IsReported(string name, string content)
    {
        foreach (var encoding in new[] { Encoding.UTF8, Encoding.Latin1, Encoding.Unicode })
        {
            var places = new HidingPlaces();
            places.Attach(name, encoding == Encoding.Latin1 ? encoding.GetBytes("<?xml version=\"1.0\" encoding=\"ISO-8859-1\"?>" + content) : [.. encoding.GetPreamble(), .. encoding.GetBytes(content)]);

            var (report, _) = await RedactAsync(places);

            Assert.False(report.Verified);
            var warning = Assert.Single(report.Warnings);
            Assert.Contains("still occur", warning, StringComparison.Ordinal);
            Assert.Contains(name, warning, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task AnOrdinaryFile_RaisesNoWarnings()
    {
        // An electronic invoice: attached XML, metadata, a font program, a colour profile, a picture, a tagged page.
        var places = new HidingPlaces
        {
            FirstContent = $"/P << /MCID 0 >> BDC BT /F1 12 Tf 100 700 Td (Akte ) Tj ({Name}) Tj ET EMC q 40 0 0 40 72 600 cm /Im1 Do Q",
            SecondContent = "BT /F1 12 Tf 100 700 Td (Contents, Normal, Title and other words of any file) Tj ET",
        };
        places.Attach("factur-x.xml", "<Invoice><ID>4711</ID><Seller>Muster GmbH</Seller></Invoice>"u8.ToArray());
        var noise = new byte[200_000];
        new Random(1).NextBytes(noise);
        var picture = places.AddStream(noise[..1200], "/Type /XObject /Subtype /Image /Width 20 /Height 20 /BitsPerComponent 8 /ColorSpace /DeviceRGB");
        var photo = places.AddStream(noise, "/Type /XObject /Subtype /Image /Width 2000 /Height 2000 /BitsPerComponent 8 /ColorSpace /DeviceRGB /Filter /DCTDecode");
        places.Resources.Append($" /XObject << /Im1 {picture} 0 R /Im2 {photo} 0 R >>");
        var profile = places.AddStream(noise[..3000], "/N 3");
        var font = places.AddStream(noise, $"/Length1 {noise.Length}");
        var descriptor = places.Add($"<< /Type /FontDescriptor /FontName /AAAAAA+Test /Flags 4 /FontBBox [0 0 1000 1000] /ItalicAngle 0 /Ascent 800 /Descent -200 /CapHeight 700 /StemV 80 /FontFile2 {font} 0 R >>");
        places.Fonts.Append($"/F9 << /Type /Font /Subtype /TrueType /BaseFont /AAAAAA+Test /FontDescriptor {descriptor} 0 R >>");
        var packet = places.AddStream(Encoding.UTF8.GetBytes(Packet("<dc:title>Rechnung</dc:title>")), "/Type /Metadata /Subtype /XML");
        places.Catalog.Append($" /Metadata {packet} 0 R /OutputIntents [<< /Type /OutputIntent /S /GTS_PDFA1 /OutputConditionIdentifier (sRGB) /DestOutputProfile {profile} 0 R >>]");
        places.Catalog.Append(" /MarkInfo << /Marked true >> /PieceInfo << /InDesign << /LastModified (D:20260101) /Private << /DocumentID (x) >> >> >>");

        var (report, reader) = await RedactAsync(places);

        AssertClean(report);
        Assert.NotNull(reader.Resolve(reader.GetCatalog()!["Metadata"]));
        Assert.NotNull(reader.Resolve(reader.GetCatalog()!["PieceInfo"]));
    }

    [Fact]
    public async Task PrivateDataOfAProgram_WithACopyOfThePage_IsRemoved_AndTheUserIsTold()
    {
        var places = new HidingPlaces();
        var copy = places.AddStream([1, 2, 3, 4]);
        places.FirstPage.Append($" /PieceInfo << /Illustrator << /LastModified (D:20260101) /Private << /AIPrivateData1 {copy} 0 R >> >> >>");

        var (report, reader) = await RedactAsync(places);

        Assert.True(report.Verified);
        Assert.Contains("Private data", Assert.Single(report.Warnings), StringComparison.Ordinal);
        Assert.Null(reader.GetPages()[0]["PieceInfo"]);
    }

    // ------------------------------------------------------------------ encrypted files, by the hundred

    /// <summary>
    /// The review found that a packet that was decrypted twice is garbage that starts with '&lt;' once in 256 files, and was
    /// then kept. Every file here has a key of its own, so 600 packets would show it.
    /// </summary>
    [Fact]
    public async Task HundredsOfEncryptedFiles_KeepHarmlessMetadata_AndLoseTheRest()
    {
        const int Files = 300;
        var harmless = Packet("<dc:title>Harmless title</dc:title>");
        var telling = Packet("<dc:creator>J&#xFC;rgen Wei&#xDF;flu&#xDF;</dc:creator>");
        var profiles = EncryptionProfile.All;
        for (var i = 0; i < Files; i++)
        {
            var places = new HidingPlaces();
            places.Information.Append(CultureInfo.InvariantCulture, $" /Number ({i})");
            var tellingIsFirst = i % 2 == 0;
            var first = places.AddStream(Encoding.UTF8.GetBytes(tellingIsFirst ? telling : harmless), "/Type /Metadata /Subtype /XML");
            var second = places.AddStream(RedactionPdfs.Deflate(Encoding.UTF8.GetBytes(tellingIsFirst ? harmless : telling)), "/Type /Metadata /Subtype /XML /Filter /FlateDecode");
            places.Catalog.Append($" /Metadata {first} 0 R");
            places.SecondPage.Append($" /Metadata {second} 0 R");
            var password = $"open-{i}";
            var profile = profiles[i % profiles.Count];
            var file = EncryptedPdfFactory.Encrypt(places.Build(), profile, password, $"owner-{i}", objectStreams: i % 3 == 0);
            var document = await fixture.OpenAsync(fixture.WriteTemp(file), password);

            var (report, bytes) = await RedactToBytesAsync(fixture.Handle(document), s_name);
            await document.DisposeAsync();

            Assert.True(report.Verified && report.Warnings.Count == 0, $"File {i} ({profile.Name}): {string.Join(" | ", report.Warnings)}");
            var reader = PdfFileReader.Open(bytes, password);
            var (ofDocument, ofPage) = (Read(reader, reader.GetCatalog()!["Metadata"]), Read(reader, reader.GetPages()[1]["Metadata"]));
            Assert.Equal((i, tellingIsFirst ? null : harmless, tellingIsFirst ? harmless : null), (i, ofDocument, ofPage));
            if (i < 2 * profiles.Count && QpdfCheck.IsAvailable)
            {
                var plain = QpdfCheck.Decrypt(bytes, password);
                Assert.Empty(plain.Problems);
                AssertNoName(plain.Plain);
            }
        }

        static string? Read(PdfFileReader reader, PdfObject? entry) => reader.Resolve(entry) is PdfStream s ? Encoding.UTF8.GetString(PdfFilters.Decode(s)!) : null;
    }

    // ------------------------------------------------------------------ helpers

    private static void AssertClean(RedactionReport report)
    {
        Assert.True(report.Warnings.Count == 0, string.Join(" | ", report.Warnings));
        Assert.True(report.Verified);
    }

    private static void AssertNoName(byte[] plain)
    {
        foreach (var part in new[] { "rgen", "flu\u00DF" })
        {
            Assert.False(PdfRawInspector.ContainsText(plain, part), $"\"{part}\" is still in the file.");
        }
    }

    private static string Text(PdfFileReader reader, PdfObject? value) => reader.Resolve(value) switch
    {
        PdfString s => s.ToText(),
        PdfStream s => new PdfString(PdfFilters.Decode(s)!, false).ToText(),
        _ => string.Empty,
    };

    private async Task<(RedactionReport Report, PdfFileReader Reader)> RedactAsync(HidingPlaces places, RectD? area = null)
    {
        var (report, bytes) = await RedactToBytesAsync(places.Build(), area ?? s_name);
        return (report, PdfFileReader.Open(bytes));
    }

    private async Task<(RedactionReport Report, byte[] Bytes)> RedactToBytesAsync(byte[] file, RectD area)
        => await RedactToBytesAsync(fixture.Handle(await fixture.OpenAsync(file)), area);

    private async Task<(RedactionReport Report, byte[] Bytes)> RedactToBytesAsync(IPdfDocumentHandle handle, RectD area)
    {
        var order = Enumerable.Range(0, handle.PageCount).Select(_ => Guid.NewGuid()).ToArray();
        var path = fixture.NewPath("redacted.pdf");
        var report = await new PdfiumRedactionService().RedactToFileAsync(
            handle, [new RedactionRect(Guid.NewGuid(), order[0], area)], RedactionOptions.Default with { PageOrder = order }, path, Ct);
        return (report, await File.ReadAllBytesAsync(path, Ct));
    }
}
