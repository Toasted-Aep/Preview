using System.Text;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

public sealed class SanitizerTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Rewrite_DropsOrphansAndSupersededRevisions_KeepsTheLiveContent()
    {
        var input = RedactionPdfs.OrphanAndIncrementalUpdate();
        Assert.True(PdfRawInspector.ContainsText(input, "OLDSECRET"));
        Assert.True(PdfRawInspector.ContainsText(input, "ORPHANSECRET"));

        var output = PdfSanitizer.Rewrite(input, out var statistics);

        Assert.False(PdfRawInspector.ContainsText(output, "OLDSECRET"));
        Assert.False(PdfRawInspector.ContainsText(output, "ORPHANSECRET"));
        Assert.Equal(1, statistics.ObjectsDropped);
        Assert.DoesNotContain("/Prev", Encoding.Latin1.GetString(output), StringComparison.Ordinal);
        var reopened = fixture.Handle(await fixture.OpenAsync(output));
        Assert.Equal("Replacement text", (await reopened.GetPageTextAsync(0, Ct)).Trim());
    }

    [Fact]
    public async Task Rewrite_ReadsXrefAndObjectStreams_AndWritesOnlyReachableObjects()
    {
        var input = RedactionPdfs.ObjectStreamFile();
        Assert.True(PdfRawInspector.ContainsText(input, "OBJSTMSECRET"));
        var original = fixture.Handle(await fixture.OpenAsync(input));
        Assert.Equal("Object stream text", (await original.GetPageTextAsync(0, Ct)).Trim());

        var output = PdfSanitizer.Rewrite(input, out var statistics);

        Assert.False(PdfRawInspector.ContainsText(output, "OBJSTMSECRET"));
        Assert.False(statistics.UsedRecovery);
        Assert.Equal(5, statistics.ObjectsWritten); // catalog, pages, page, font, content
        var text = Encoding.Latin1.GetString(output);
        Assert.DoesNotContain("/ObjStm", text, StringComparison.Ordinal);
        Assert.Contains("\nxref\n0 6\n", text, StringComparison.Ordinal);
        var reopened = fixture.Handle(await fixture.OpenAsync(output));
        Assert.Equal("Object stream text", (await reopened.GetPageTextAsync(0, Ct)).Trim());
    }

    [Fact]
    public async Task Rewrite_RecoversAFileWithABrokenStartxref()
    {
        var input = RedactionPdfs.OrphanAndIncrementalUpdate();
        var text = Encoding.Latin1.GetString(input);
        var broken = Encoding.Latin1.GetBytes(text[..text.LastIndexOf("startxref", StringComparison.Ordinal)] + "startxref\n999999\n%%EOF\n");

        var output = PdfSanitizer.Rewrite(broken, out var statistics);

        Assert.True(statistics.UsedRecovery);
        Assert.False(PdfRawInspector.ContainsText(output, "ORPHANSECRET"));
        var reopened = fixture.Handle(await fixture.OpenAsync(output));
        Assert.Equal("Replacement text", (await reopened.GetPageTextAsync(0, Ct)).Trim());
    }

    [Fact]
    public async Task SanitizedSave_OfAnEncryptedDocument_KeepsEncryptionAndContent()
    {
        var path = fixture.WriteTemp(PdfByteBuilder.CreateEncryptedPdf("user", "owner"));
        var document = await fixture.OpenAsync(path, "user");
        var handle = fixture.Handle(document);
        var expected = await handle.GetPageTextAsync(0, Ct);

        var output = fixture.NewPath("sanitized-encrypted.pdf");
        await fixture.Editor.SaveAsync(handle, output, new PdfSaveOptions { Sanitize = true }, Ct);

        Assert.Contains("/Encrypt", Encoding.Latin1.GetString(await File.ReadAllBytesAsync(output, Ct)), StringComparison.Ordinal);
        var reopened = fixture.Handle(await fixture.OpenAsync(output, "user"));
        Assert.Equal(expected, await reopened.GetPageTextAsync(0, Ct));
    }

    [Fact]
    public void RawInspector_FindsHexEncodedAndTjSplitText_InCompressedStreams()
    {
        var content = Encoding.Latin1.GetBytes("BT /F1 12 Tf [(SEC) -30 <524554> 12 (42)] TJ ET");
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var compressed = RedactionPdfs.Deflate(content);
        b.Add($"<< /Filter /FlateDecode /Length {compressed.Length} >>\nstream\n{Encoding.Latin1.GetString(compressed)}\nendstream");
        b.Set(catalog, "<< /Type /Catalog >>");
        var file = b.Build(catalog);

        Assert.True(PdfRawInspector.ContainsText(file, "SECRET42"));
        Assert.False(PdfRawInspector.ContainsText(file, "SECRET43"));
        Assert.Contains(PdfRawInspector.ScanStreams(file), s => s.Decoded is { } d && d.AsSpan().SequenceEqual(content));
    }
}
