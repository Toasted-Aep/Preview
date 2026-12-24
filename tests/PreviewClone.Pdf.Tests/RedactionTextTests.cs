using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.RedactionTestHelpers;

namespace PreviewClone.Pdf.Tests;

public sealed class RedactionTextTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private async Task<PdfiumDocumentHandle> OpenTextPageAsync() => fixture.Handle(await fixture.OpenAsync(RedactionPdfs.TextPage()));

    [Fact]
    public async Task PartiallyCoveredText_LosesOnlyCoveredGlyphs_AndSurvivorsKeepTheirBoxes()
    {
        var handle = await OpenTextPageAsync();
        var rect = await FindAsync(handle, 0, "SECRET1234");
        var before = await ReadCharsAsync(handle, 0);

        var report = await RedactAsync(handle, (0, rect));

        Assert.Equal(10, report.GlyphsRemoved);
        Assert.Equal(1, report.TextObjectsRebuilt);
        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.Empty(report.Warnings);
        var after = await ReadCharsAsync(handle, 0);
        AssertNothingUnder(after, [rect]);
        AssertSurvivorsUnmoved(before, after, [rect]);
        var text = await handle.GetPageTextAsync(0, Ct);
        Assert.DoesNotContain("SECRET1234", text, StringComparison.Ordinal);
        Assert.Contains("Account", text, StringComparison.Ordinal);
        Assert.Contains("balance", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TextFullyInside_IsRemovedWithoutRebuilding()
    {
        var handle = await OpenTextPageAsync();
        var rect = (await FindAsync(handle, 0, "TOPSECRET")).Inflate(2);

        var report = await RedactAsync(handle, (0, rect));

        Assert.Equal(9, report.GlyphsRemoved);
        Assert.Equal(0, report.TextObjectsRebuilt);
        Assert.DoesNotContain("TOPSECRET", await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
    }

    [Fact]
    public async Task KernedTextWithCharacterSpacing_SurvivorsAreRealignedAfterRegeneration()
    {
        var handle = await OpenTextPageAsync();
        var rect = await FindAsync(handle, 0, "QWERTY");
        var before = await ReadCharsAsync(handle, 0);

        var report = await RedactAsync(handle, (0, rect));

        Assert.True(report.Verified, string.Join(" | ", report.Warnings));
        Assert.Empty(report.Warnings);
        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var after = await ReadCharsAsync(reopened, 0);
        AssertNothingUnder(after, [rect]);
        AssertSurvivorsUnmoved(before, after, [rect]);
    }

    [Fact]
    public async Task SanitizedSave_LeavesNoRedactedStringInAnyStream_AndKeepsOtherText()
    {
        var handle = await OpenTextPageAsync();
        var secret = await FindAsync(handle, 0, "SECRET1234");
        var top = (await FindAsync(handle, 0, "TOPSECRET")).Inflate(1);
        var kerned = await FindAsync(handle, 0, "QWERTY");
        await RedactAsync(handle, (0, secret), (0, top), (0, kerned));

        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle);

        foreach (var redacted in new[] { "SECRET1234", "TOPSECRET", "QWERTY", "SECRET" })
        {
            Assert.False(PdfRawInspector.ContainsText(bytes, redacted), $"'{redacted}' survived in the sanitized file.");
        }

        Assert.True(PdfRawInspector.ContainsText(bytes, "Public header stays"));
        PdfSanitizer.Rewrite(bytes, out var again);
        Assert.Equal(0, again.ObjectsDropped); // the saved file holds no unreferenced object at all
        var text = await reopened.GetPageTextAsync(0, Ct);
        Assert.Contains("Public header stays", text, StringComparison.Ordinal);
        Assert.Contains("end of line", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET", text, StringComparison.Ordinal);
        Assert.Empty(await reopened.SearchAsync("QWERTY", PdfSearchOptions.Default, Ct));
    }

    [Fact]
    public async Task RedactedFile_ReopensAndRendersBlackBoxOverTheRedaction()
    {
        var handle = await OpenTextPageAsync();
        var rect = await FindAsync(handle, 0, "SECRET1234");
        await RedactAsync(handle, (0, rect));

        var (reopened, _) = await SaveAndReopenAsync(fixture, handle);
        var image = await reopened.RenderAsync(PdfRenderRequest.ForDisplay(0, 1.0), Ct);

        // PDF y-up → image y-down at 1 px per point on a 792 pt tall page.
        var center = rect.Center;
        var pixel = image.GetPixel((int)center.X, (int)(792 - center.Y));
        Assert.True(pixel[0] < 16 && pixel[1] < 16 && pixel[2] < 16, "The redaction is not painted black.");
        var header = await FindAsync(reopened, 0, "Public header stays");
        Assert.False(header.IsEmpty);
    }

    [Fact]
    public async Task TextOutsideRedaction_RemainsExtractableAndSearchable()
    {
        var handle = await OpenTextPageAsync();
        var rect = await FindAsync(handle, 0, "SECRET1234");
        await RedactAsync(handle, (0, rect));

        var hits = await handle.SearchAsync("Public header stays", PdfSearchOptions.Default, Ct);

        Assert.Single(hits);
        Assert.Single(await handle.SearchAsync("balance", PdfSearchOptions.Default, Ct));
    }

    [Fact]
    public async Task MultiPage_RedactsOnlyTheTargetedPages()
    {
        var bytes = await TestPdfFactory.CreateAsync(
            fixture.Worker,
            new TestPage(612, 792, [new("alpha CONFIDENTIAL omega", 72, 700)]),
            new TestPage(612, 792, [new("CONFIDENTIAL untouched page", 72, 700)]),
            new TestPage(612, 792, [new("third CONFIDENTIAL page", 72, 500)]));
        var handle = fixture.Handle(await fixture.OpenAsync(bytes));
        var first = await FindAsync(handle, 0, "CONFIDENTIAL");
        var third = await FindAsync(handle, 2, "CONFIDENTIAL");

        var report = await RedactAsync(handle, (0, first), (2, third));

        Assert.Equal(24, report.GlyphsRemoved);
        Assert.Equal(2, report.TextObjectsRebuilt);
        var (reopened, saved) = await SaveAndReopenAsync(fixture, handle);
        Assert.DoesNotContain("CONFIDENTIAL", await reopened.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
        Assert.Contains("CONFIDENTIAL untouched page", await reopened.GetPageTextAsync(1, Ct), StringComparison.Ordinal);
        Assert.DoesNotContain("CONFIDENTIAL", await reopened.GetPageTextAsync(2, Ct), StringComparison.Ordinal);
        Assert.Contains("third", await reopened.GetPageTextAsync(2, Ct), StringComparison.Ordinal);
        Assert.True(PdfRawInspector.ContainsText(saved, "CONFIDENTIAL untouched page"));
    }

    [Fact]
    public async Task NoRedactions_ReturnsEmptyReportWithoutMutating()
    {
        var handle = await OpenTextPageAsync();
        var revision = handle.Revision;

        var report = await new PdfiumRedactionService().ApplyAsync(handle, [], RedactionOptions.Default, Ct);

        Assert.Same(RedactionReport.Empty, report);
        Assert.Equal(revision, handle.Revision);
    }

    [Fact]
    public async Task UnknownPage_OrMissingPageOrder_IsRejected()
    {
        var handle = await OpenTextPageAsync();
        var redaction = new RedactionRect(Guid.NewGuid(), Guid.NewGuid(), new RectD(0, 0, 10, 10));
        var service = new PdfiumRedactionService();

        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(handle, [redaction], RedactionOptions.Default, Ct));
        await Assert.ThrowsAsync<ArgumentException>(() => service.ApplyAsync(handle, [redaction], new RedactionOptions { PageOrder = [Guid.NewGuid()] }, Ct));
    }

    [Fact]
    public async Task RemoveTextOff_LeavesTextButStillPaintsTheBox()
    {
        var handle = await OpenTextPageAsync();
        var rect = await FindAsync(handle, 0, "SECRET1234");

        var report = await RedactAsync(handle, new RedactionOptions(RemoveText: false), (0, rect));

        Assert.Equal(0, report.GlyphsRemoved);
        Assert.Contains("SECRET1234", await handle.GetPageTextAsync(0, Ct), StringComparison.Ordinal);
    }
}
