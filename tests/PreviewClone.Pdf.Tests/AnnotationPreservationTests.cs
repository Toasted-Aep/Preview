using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>Regression tests for annotation preservation on save and for link reading across the page cache.</summary>
public sealed class AnnotationPreservationTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WriteAnnotations_LeavesUntouchedForeignAnnotationsByteForByte()
    {
        var document = await fixture.OpenAsync(PdfByteBuilder.CreateForeignAnnotationsPdf());
        var handle = fixture.Engine.GetHandle(document);
        var read = await handle.GetAnnotationsAsync(0, Ct);
        Assert.Equal(4, read.Count);

        // The user deletes the square and adds a new oval; the stamp and the note thread are untouched.
        var square = Assert.Single(read, r => r.Kind == AnnotationKind.Square);
        var oval = new AnnotationRecord(Guid.NewGuid(), AnnotationKind.Circle, 0, new RectD(400, 100, 80, 60), new ColorRgba(0, 0, 255, 255), null, 2, null, null, null, null, null, null, false);
        var records = read.Where(r => r.Id != square.Id).Append(oval).ToArray();
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, records, Ct);

        var path = fixture.NewPath("foreign.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
        var text = Encoding.Latin1.GetString(await File.ReadAllBytesAsync(path, Ct));
        // PDFium compresses streams on save, so check the dictionaries: the stamp keeps its own appearance stream and
        // its foreign /NM, and the reply keeps its /IRT link to the parent note.
        Assert.Matches(@"/AP<</N \d+ 0 R >>[^\r\n]*/NM\(acrobat-stamp-1\)", text);
        Assert.Matches(@"/IRT \d+ 0 R ", text);

        var reopened = await fixture.OpenAsync(path);
        var after = await fixture.Engine.GetHandle(reopened).GetAnnotationsAsync(0, Ct);
        Assert.DoesNotContain(after, r => r.Kind == AnnotationKind.Square);
        Assert.Contains(after, r => r.Id == oval.Id && r.Kind == AnnotationKind.Circle);

        // Identities of annotations without a GUID /NM are stable across saves (no duplicate, no recreation).
        Assert.Equal(read.Where(r => r.Id != square.Id).Select(r => r.Id).Order(), after.Where(r => r.Id != oval.Id).Select(r => r.Id).Order());
    }

    [Fact]
    public async Task WriteAnnotations_RewritesOnlyChangedRecords()
    {
        var document = await fixture.OpenAsync(PdfByteBuilder.CreateForeignAnnotationsPdf());
        var handle = fixture.Engine.GetHandle(document);
        var read = await handle.GetAnnotationsAsync(0, Ct);
        var parent = Assert.Single(read, r => r.Contents == "Parent note");
        var edited = read.Select(r => r.Id == parent.Id ? r with { Contents = "Edited parent" } : r).ToArray();
        await fixture.Editor.WriteAnnotationsAsync(handle, 0, edited, Ct);

        var after = await handle.GetAnnotationsAsync(0, Ct);
        Assert.Equal(4, after.Count);
        Assert.Contains(after, r => r.Id == parent.Id && r.Contents == "Edited parent");
        Assert.Contains(after, r => r.Contents == "Reply");
    }

    [Fact]
    public async Task GetLinks_WithMoreTargetsThanThePageCache_ResolvesEveryLink()
    {
        var document = await fixture.OpenAsync(PdfByteBuilder.CreateManyLinksPdf());
        var handle = fixture.Engine.GetHandle(document);

        var links = await handle.GetLinksAsync(0, Ct);

        Assert.Equal(19, links.Count);
        Assert.Equal(Enumerable.Range(1, 19), links.Select(l => l.DestinationPageIndex ?? -1).Order());
        Assert.All(links, l => Assert.Equal(700, l.DestinationLocation?.Y ?? 0, 3));
    }
}
