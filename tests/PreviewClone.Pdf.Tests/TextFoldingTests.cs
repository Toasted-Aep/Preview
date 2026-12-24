using System.Text;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Tests;

/// <summary>How redacted text is compared with the rest of a file: one spelling for both sides, and no hits by chance.</summary>
public sealed class TextFoldingTests
{
    [Theory]
    [InlineData("J\u00DCRGEN  Wei\u00DF", "jurgen weiss")]
    [InlineData("Ju\u0308rgen", "jurgen")]
    [InlineData("J\u00A8urgen", "jurgen")]
    [InlineData("o\uFB03ce", "office")]
    [InlineData("\u0141\u00F3d\u017A", "lodz")]
    [InlineData("\u201CA\u201D \u2013 \u2018b\u2019", "\"a\" - 'b'")]
    [InlineData("a\u00AD\u200B\u0002b", "ab")]
    [InlineData("\u001Bde\u001BTag \u001B\u6672\u4652\u001Bjour", "tag jour")]
    [InlineData("\uFF21\uFF11", "a1")]
    [InlineData("\u0412\u043E\u0434\u0430", "\u0432\u043E\u0434\u0430")]
    [InlineData("\u6771\u4EAC", "\u6771\u4EAC")]
    [InlineData("\uD83D\uDE00\uD800", "\uD83D\uDE00\uD800")]
    public void Fold_BringsEverySpellingToOneForm(string text, string expected)
    {
        var folded = FoldedText.Fold(text);

        Assert.Equal(expected, folded.Text);
        Assert.Equal((folded.Text.Length, folded.Text.Length), (folded.Starts.Count, folded.Ends.Count));
        Assert.All(folded.Starts.Zip(folded.Ends), p => Assert.True(p.First >= 0 && p.First < p.Second && p.Second <= text.Length));
    }

    [Theory]
    [InlineData("Wolken\u0002 bruch", "Wolken-bruch|Wolkenbruch")]
    [InlineData("Nord- und Ostsee", "Nord- und Ostsee|Nord-und Ostsee|Nordund Ostsee")]
    [InlineData("4111- 2222", "4111- 2222")]
    [InlineData("Wolken\u0002", "Wolken")]
    [InlineData("- a", "- a")]
    public void Spellings_JoinsWordsThatALineBreakDivided(string run, string expected)
        => Assert.Equal(expected.Split('|'), FoldedText.Spellings(run));

    [Theory]
    [InlineData("Letter to Janet Smith", false)]
    [InlineData("Jane's file", true)]
    [InlineData("JANE\u00A0DOE", true)]
    [InlineData("mary-jane doe", true)]
    [InlineData("jane d\u00F6e", true)]
    [InlineData("Doe", false)]
    public void Matcher_FindsTheRunAndItsNames_ButNotLongerNames(string text, bool expected)
        => Assert.Equal(expected, RedactedTextMatcher.Create(["Jane Doe"])!.Matches(text));

    [Fact]
    public void Matcher_KeepsWhatItDoesNotUnderstand()
    {
        var matcher = RedactedTextMatcher.Create(["Jane Doe"])!;

        // Nothing is decoded or folded in a text without a hit.
        const string text = "50% of \u001Bde\u001B Wei\u00DF &amp; co \\u0041 ";
        Assert.False(matcher.TryScrub(text, out var same));
        Assert.Same(text, same);
        Assert.True(matcher.TryScrub("Wei\u00DF & Jane Doe, 50%", out var scrubbed));
        Assert.Equal("Wei\u00DF & , 50%", scrubbed);

        // The halves of a fragment come together when another one between them goes.
        Assert.True(matcher.TryScrub("a JaJane Doene Doe b", out scrubbed));
        Assert.False(matcher.Matches(scrubbed));
    }

    [Fact]
    public void Matcher_FindsShortNamesInScriptsWithoutSpaces()
    {
        var matcher = RedactedTextMatcher.Create(["\u738B\u660E"])!;
        Assert.True(matcher.TryScrub("\u62A5\u544A\u738B\u660E\u5148\u751F", out var scrubbed));
        Assert.Equal("\u62A5\u544A\u5148\u751F", scrubbed);
        Assert.True(RedactedTextMatcher.CreateForRuns(["\u738B\u660E"], 4)!.Find("\u62A5\u544A\u738B\u660E\u5148\u751F", new HashSet<int>()));
    }

    [Fact]
    public void Matcher_IgnoresLeadersAndSigns()
    {
        Assert.Null(RedactedTextMatcher.Create(["........", " ---- ", "\u2022\u2022\u2022"]));
        Assert.Null(RedactedTextMatcher.CreateForRuns(["the", "abc"], 4));
    }

    [Fact]
    public void Matcher_ForRuns_TakesShortOnesAsWholeWords()
    {
        var matcher = RedactedTextMatcher.CreateForRuns(["Rent", "Jane Doe"], 4)!;
        Assert.False(matcher.Find("The current parent", new HashSet<int>()));
        Assert.True(matcher.Find("The rent of", new HashSet<int>()));
        Assert.False(matcher.Find("Jane and others", new HashSet<int>()));
    }

    [Fact]
    public void Matcher_WithVeryManyRuns_IsFast_AndStillExact()
    {
        var random = new Random(7);
        var runs = Enumerable.Range(0, 60_000).Select(i => $"customer {random.Next(100_000, 999_999)} {i}").ToList();
        var matcher = RedactedTextMatcher.Create(runs)!;
        var text = new StringBuilder();
        for (var i = 0; i < 40_000; i++)
        {
            text.Append("customer 10 of the list; ");
        }

        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(matcher.Matches(text.ToString()));
        Assert.True(matcher.Matches(text.Append(runs[31_234]).ToString()));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public void Matcher_InATextThatIsMadeToExhaustIt_GivesUpAndCountsItAsFound()
    {
        var matcher = RedactedTextMatcher.Create([new string('a', 20_000) + "b"])!;
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.True(matcher.TryScrub(new string('a', 400_000), out var scrubbed));

        Assert.Equal(string.Empty, scrubbed);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"{watch.Elapsed}");
    }

    [Fact]
    public void GarbageOfAFontOrACipher_HoldsNoRunsByChance()
    {
        // 200 names against 8 MB of letters and 8 MB of random bytes.
        var random = new Random(3);
        var names = Enumerable.Range(0, 200).Select(_ => new string([.. Enumerable.Range(0, 6).Select(_ => (char)('a' + random.Next(26)))])).ToList();
        var matcher = RedactedTextMatcher.CreateForRuns(names, 4)!;
        var letters = new char[8 << 20];
        for (var i = 0; i < letters.Length; i++)
        {
            letters[i] = (char)('a' + random.Next(26));
        }

        var bytes = new byte[8 << 20];
        random.NextBytes(bytes);

        Assert.False(matcher.Find(new string(letters), new HashSet<int>(), matcher.GetChanceLimit(letters.Length)));
        Assert.False(matcher.FindLiteral(bytes, new HashSet<int>()));
        Encoding.Unicode.GetBytes(names[17]).CopyTo(bytes, (2 << 20) - 5);
        Assert.True(matcher.FindLiteral(bytes, new HashSet<int>()));
    }

    [Theory]
    [InlineData("<x:xmpmeta xmlns:x=\"adobe:ns:meta/\" x:xmptk=\"Core\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"><rdf:Description xmlns:dc=\"http://purl.org/dc/elements/1.1/\"><dc:title>Plan</dc:title></rdf:Description></rdf:RDF></x:xmpmeta>")]
    public void Matcher_DoesNotTakeTheNamesOfAStandardForText(string packet)
    {
        foreach (var word in new[] { "Title", "Description", "Adobe", "Resource", "Meta" })
        {
            Assert.False(RedactedTextMatcher.Create([word])!.MatchesXml(Encoding.UTF8.GetBytes(packet)), word);
        }

        Assert.True(RedactedTextMatcher.Create(["Plan"])!.MatchesXml(Encoding.UTF8.GetBytes(packet)));
    }

    /// <summary>The bytes of a packet that was decrypted with the wrong method: every 256th begins with '&lt;', none is XML.</summary>
    [Fact]
    public void Garbage_IsNeverTakenForAPacket()
    {
        var random = new Random(11);
        for (var i = 0; i < 20_000; i++)
        {
            var data = new byte[random.Next(16, 400)];
            random.NextBytes(data);
            data[0] = (byte)'<';
            Assert.Null(XmlText.TryRead(data));
            Assert.False(XmlText.HasPacketMarks(data));
        }
    }

    [Theory]
    [InlineData("Plain", "506C61696E")]
    [InlineData("Gr\u00FC\u00DFe", "4772FCDF65")]
    [InlineData("a\u2014b", "FEFF006120140062")]
    [InlineData("\u00FE\u00FFx", "FEFF00FE00FF0078")]
    public void TextStrings_AreEncodedSoThatEveryReaderSeesTheSame(string text, string expected)
    {
        var bytes = PdfTextEncoding.Encode(text);

        Assert.Equal(expected, Convert.ToHexString(bytes));
        Assert.Equal(text, PdfTextEncoding.Decode(bytes));
    }

    [Fact]
    public void TextStrings_InPdfDocEncoding_HaveItsSpecialCharacters()
        => Assert.Equal("\u2022\u2026\u2014\uFB01\u0160\u20AC\u02D8", PdfTextEncoding.Decode([0x80, 0x83, 0x84, 0x93, 0x97, 0xA0, 0x18]));

    [Fact]
    public void AReport_KeepsWhatIsUnderTheBoxesApartFromTheRestOfTheFile()
    {
        var clean = RedactionReport.Empty;
        var unsearched = clean with { Verified = false, Warnings = ["not searched"] };

        Assert.True(clean.AreasVerified);
        Assert.True(unsearched.AreasVerified);
        Assert.False(new RedactionReport(0, 0, 0, 0, 0, [], false).AreasVerified);
        Assert.Equal((true, false), (clean.Combine(unsearched).AreasVerified, clean.Combine(unsearched).Verified));
        Assert.False(unsearched.Combine(new RedactionReport(0, 0, 0, 0, 0, [], false)).AreasVerified);
    }
}
