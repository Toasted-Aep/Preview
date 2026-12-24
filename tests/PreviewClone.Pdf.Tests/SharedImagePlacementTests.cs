using System.Text;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.M3TestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Remove Background on an image that a file draws several times from one image XObject: only the edited placement changes.
/// </summary>
public sealed class SharedImagePlacementTests(PdfFixture fixture)
{
    private const string User = "user-pw";
    private const string Owner = "owner-pw";

    // The placements of the first page in content order, each 100 x 50 pt: two drawn by the page, two by a form drawn twice.
    private static readonly (double X, double Y)[] Placements = [(100, 600), (300, 600), (100, 400), (300, 400)];

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PdfiumImageObjectEditor _editor = new();

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    public async Task ReplaceImage_ChangesOnlyTheEditedPlacement(int edited, bool encrypted)
    {
        var source = CreateSharedImagePdf();
        var password = encrypted ? User : null;
        var handle = fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(encrypted ? EncryptedPdfFactory.Encrypt(source, EncryptionProfile.AesR6, User, Owner, objectStreams: true) : source), password));
        var infos = await _editor.GetImageObjectsAsync(handle, 0, Ct);
        Assert.Equal(4, infos.Count);
        var before = await RenderAsync(handle);
        var secondPage = await RenderAsync(handle, 1);
        var chars = await RedactionTestHelpers.ReadCharsAsync(handle, 0);

        var snapshot = await _editor.ReplaceImageAsync(handle, infos[edited].Ref, M3ImageObjectTests.CutOut(), Ct);

        var (_, written) = await SaveAsync(handle);
        if (encrypted)
        {
            Assert.DoesNotContain(QpdfCheck.Decrypt(written, User).Problems, p => !p.Contains("reported number of objects", StringComparison.Ordinal));
        }

        foreach (var opened in new[] { handle, fixture.Handle(await fixture.OpenAsync(fixture.WriteTemp(written), password)) })
        {
            var after = await _editor.GetImageObjectsAsync(opened, 0, Ct);
            Assert.Equal(infos.Select(i => (i.Ref, i.Quad)), after.Select(i => (i.Ref, i.Quad)));
            Assert.Equal(Enumerable.Range(0, 4).Select(i => i == edited), after.Select(i => i.HasSoftMask));
            var image = await RenderAsync(opened);
            for (var i = 0; i < Placements.Length; i++)
            {
                // The left half of the picture is red; cut out, the green page background shows there.
                Assert.Equal(i == edited ? (0, 204, 0) : (0, 0, 220), PixelAt(image, Placements[i].X + 25, Placements[i].Y + 25));
                Assert.Equal((220, 0, 0), PixelAt(image, Placements[i].X + 75, Placements[i].Y + 25));
            }

            Assert.True((await RenderAsync(opened, 1)).ContentEquals(secondPage), "the other page changed");
            var text = await RedactionTestHelpers.ReadCharsAsync(opened, 0);
            Assert.Equal(chars.Select(c => (c.Text, c.Origin)), text.Select(c => (c.Text, c.Origin)));
        }

        // One undo puts the shared image back everywhere.
        await _editor.RestoreImageAsync(handle, snapshot, Ct);
        Assert.True((await RenderAsync(handle)).ContentEquals(before));
        Assert.DoesNotContain(await _editor.GetImageObjectsAsync(handle, 0, Ct), i => i.HasSoftMask);
    }

    [Fact]
    public async Task ReplaceImage_Again_ReusesTheCopyOfThePlacement()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(CreateSharedImagePdf()));
        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 1), M3ImageObjectTests.CutOut(), Ct);
        var first = PdfFileReader.Open((await SaveAsync(handle)).Bytes);

        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 1), M3ImageObjectTests.CutOut(), Ct);

        var second = PdfFileReader.Open((await SaveAsync(handle)).Bytes);
        Assert.Equal(PageContents(first), PageContents(second));
        Assert.Equal(PdfFileStructure.GetImagePlacements(first, 0)!.Select(p => p.Reference!.Number), PdfFileStructure.GetImagePlacements(second, 0)!.Select(p => p.Reference!.Number));
        Assert.Equal([false, true, false, false], (await _editor.GetImageObjectsAsync(handle, 0, Ct)).Select(i => i.HasSoftMask));
    }

    [Fact]
    public async Task ReplaceImage_ThatIsDrawnOnce_StaysInPlace_EvenWhenOtherPagesListIt()
    {
        var bytes = CreateSharedImagePdf(contents: ["q 100 0 0 50 100 600 cm /Im1 Do Q", string.Empty], secondPageContents: string.Empty);
        var handle = fixture.Handle(await fixture.OpenAsync(bytes));

        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 0), M3ImageObjectTests.CutOut(), Ct);

        var before = PdfFileReader.Open(bytes);
        var after = PdfFileReader.Open((await SaveAsync(handle)).Bytes);
        Assert.Equal(PageContents(before), PageContents(after));
        Assert.Equal(PdfFileStructure.GetImagePlacements(before, 0)![0].Reference!.Number, PdfFileStructure.GetImagePlacements(after, 0)![0].Reference!.Number);
    }

    [Theory]
    [InlineData("annotation")]
    [InlineData("pattern")]
    [InlineData("other page")]
    public async Task ReplaceImage_KeepsTheOriginal_ForEveryOtherUseOfIt(string use)
    {
        var handle = fixture.Handle(await fixture.OpenAsync(CreateSharedImagePdf(
            contents: ["q 100 0 0 50 100 600 cm /Im1 Do Q", use == "pattern" ? "/Pattern cs /P1 scn 300 200 100 50 re f" : string.Empty],
            secondPageContents: use == "other page" ? "q 100 0 0 50 300 200 cm /Im1 Do Q" : string.Empty,
            withAnnotation: use == "annotation",
            withPattern: use == "pattern")));
        var page = use == "other page" ? 1 : 0;
        Assert.Equal((0, 0, 220), PixelAt(await RenderAsync(handle, page), 325, 225));

        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 0), M3ImageObjectTests.CutOut(), Ct);

        Assert.Equal((255, 255, 255), PixelAt(await RenderAsync(handle), 125, 625));      // cut out
        Assert.Equal((0, 0, 220), PixelAt(await RenderAsync(handle, page), 325, 225));  // still red
    }

    [Fact]
    public async Task ReplaceImage_KeepsTheMarkedContentOfTheEditedPlacement()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(CreateSharedImagePdf(
            contents: ["/Figure << /MCID 0 >> BDC q 100 0 0 50 100 600 cm /Im1 Do Q EMC", "/Figure << /MCID 1 >> BDC q 100 0 0 50 300 600 cm % the picture\n /Im1 %again\nDo Q EMC"])));

        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 1), M3ImageObjectTests.CutOut(), Ct);

        var after = await _editor.GetImageObjectsAsync(handle, 0, Ct);
        Assert.Equal([((int?)0, false), (1, true)], after.Select(i => (i.Mcid, i.HasSoftMask)));
    }

    private static string PageContents(PdfFileReader reader)
        => Encoding.Latin1.GetString(reader.GetPageContent(reader.GetPages()[0])!);

    private async Task<(string Path, byte[] Bytes)> SaveAsync(PdfiumDocumentHandle handle)
    {
        var path = fixture.NewPath("shared.pdf");
        await fixture.Editor.SaveAsync(handle, path, PdfSaveOptions.Default, Ct);
        return (path, await File.ReadAllBytesAsync(path, Ct));
    }

    /// <summary>
    /// Two pages that inherit one resource dictionary with one 40 x 20 image (left half red, right half blue) and one form
    /// that draws it. The first page has two content streams (green background, the four <see cref="Placements"/>, a line of
    /// text); the second page draws the image and the form too, and shares the first page's second content stream.
    /// </summary>
    private static byte[] CreateSharedImagePdf(string[]? contents = null, string? secondPageContents = null, bool withAnnotation = false, bool withPattern = false)
    {
        var raw = new byte[40 * 20 * 3];
        for (var i = 0; i < raw.Length; i += 3)
        {
            raw[i % 120 < 60 ? i : i + 2] = 220;
        }

        contents ??=
        [
            "0 0.8 0 rg 90 390 320 270 re f q 100 0 0 50 100 600 cm /Im1 Do Q",
            "q 100 0 0 50 300 600 cm /Im1 Do Q q 1 0 0 1 100 400 cm /Fm1 Do Q q 1 0 0 1 300 400 cm /Fm1 Do Q BT /F1 12 Tf 1.5 Tc 72 700 Td (Caption text) Tj ET",
        ];
        var b = new PdfByteBuilder();
        var catalog = b.Reserve();
        var pages = b.Reserve();
        var resources = b.Reserve();
        var helv = b.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var image = b.Add($"<< /Type /XObject /Subtype /Image /Width 40 /Height 20 /ColorSpace /DeviceRGB /BitsPerComponent 8 /Filter /ASCIIHexDecode /Length {(raw.Length * 2) + 1} >>\nstream\n{Convert.ToHexString(raw)}>\nendstream");
        const string DrawImage = "q 100 0 0 50 0 0 cm /Im1 Do Q";
        var form = b.Add($"<< /Type /XObject /Subtype /Form /BBox [0 0 100 50] /Resources << /XObject << /Im1 {image} 0 R >> >> /Length {DrawImage.Length} >>\nstream\n{DrawImage}\nendstream");
        const string DrawPattern = "100 0 0 50 0 0 cm /Im1 Do";

        // The pattern has the page tree's resources: the same dictionary leads to the image in two ways.
        var pattern = b.Add($"<< /Type /Pattern /PatternType 1 /PaintType 1 /TilingType 1 /BBox [0 0 100 50] /XStep 100 /YStep 50 /Matrix [1 0 0 1 300 200] /Resources {resources} 0 R /Length {DrawPattern.Length} >>\nstream\n{DrawPattern}\nendstream");
        var first = b.Add(PdfByteBuilder.Stream(contents[0]));
        var second = b.Add(PdfByteBuilder.Stream(contents[1]));
        var other = b.Add(PdfByteBuilder.Stream(secondPageContents ?? "q 100 0 0 50 100 200 cm /Im1 Do Q"));
        var annotations = withAnnotation
            ? $" /Annots [{b.Add($"<< /Type /Annot /Subtype /Stamp /Rect [300 200 400 250] /F 4 /AP << /N {form} 0 R >> >>")} 0 R]"
            : string.Empty;
        var page = b.Add($"<< /Type /Page /Parent {pages} 0 R /Contents [{first} 0 R {second} 0 R]{annotations} >>");
        var page2 = b.Add($"<< /Type /Page /Parent {pages} 0 R /Contents [{other} 0 R{(secondPageContents is null ? $" {second} 0 R" : string.Empty)}] >>");
        b.Set(pages, $"<< /Type /Pages /Kids [{page} 0 R {page2} 0 R] /Count 2 /MediaBox [0 0 612 792] /Resources {resources} 0 R >>");
        b.Set(resources, $"<< /Font << /F1 {helv} 0 R >> {(withPattern ? $"/Pattern << /P1 {pattern} 0 R >> " : string.Empty)}/XObject << /Im1 {image} 0 R /Fm1 {form} 0 R >> >>");
        b.Set(catalog, $"<< /Type /Catalog /Pages {pages} 0 R >>");
        return b.Build(catalog);
    }
}
