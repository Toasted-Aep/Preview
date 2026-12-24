using System.Text;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Editing;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.M3TestHelpers;

namespace PreviewClone.Pdf.Tests;

/// <summary>Remove Background on PDF image objects (M3-DESIGN §4) through <see cref="PdfiumImageObjectEditor"/>.</summary>
public sealed class M3ImageObjectTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly PdfiumImageObjectEditor _editor = new();

    [Fact]
    public async Task GetImageObjects_ReportsPlacementPixelsAndMarkedContent()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: true)));

        var image = Assert.Single(await _editor.GetImageObjectsAsync(handle, 0, Ct));

        var (x, y, w, h) = M3Pdfs.ImagePlacement;
        Assert.Equal(new PdfImageObjectRef(0, 0), image.Ref);
        Assert.Equal((40, 20), (image.PixelWidth, image.PixelHeight));
        Assert.True(image.Quad.TopLeft.IsNear(new PointD(x, y + h), 1e-3) && image.Quad.BottomRight.IsNear(new PointD(x + w, y), 1e-3), image.Quad.ToString());
        Assert.Equal(0, image.Mcid);
        Assert.False(image.HasSoftMask);
        Assert.Equal("FlateDecode", image.Filter);
        Assert.Equal(8, image.BitsPerComponent);
    }

    [Fact]
    public async Task ReadImage_ReturnsTheSamplesWithoutMasks()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));

        var pixels = await _editor.ReadImageAsync(handle, new PdfImageObjectRef(0, 0), Ct);

        Assert.Equal((40, 20, PixelFormatKind.Bgra8Straight), (pixels.Width, pixels.Height, pixels.Format));
        Assert.Equal([0, 0, 220, 255], pixels.GetPixel(5, 5).ToArray());   // red (BGRA)
        Assert.Equal([220, 0, 0, 255], pixels.GetPixel(35, 5).ToArray());  // blue
    }

    [Fact]
    public async Task ReplaceImage_WritesAnSoftMask_ThatLetsTheBackgroundShowThrough()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: true, greenBackground: true)));
        var before = Assert.Single(await _editor.GetImageObjectsAsync(handle, 0, Ct));

        await _editor.ReplaceImageAsync(handle, before.Ref, CutOut(), Ct);
        var (reopened, bytes) = await SaveAndReopenAsync(fixture, handle);

        var after = Assert.Single(await _editor.GetImageObjectsAsync(reopened, 0, Ct));
        Assert.True(after.HasSoftMask);
        Assert.Equal(before.Quad, after.Quad); // the placement matrix is kept
        Assert.Equal(0, after.Mcid);           // so is the marked content
        var image = await RenderAsync(reopened);
        Assert.Equal((0, 204, 0), PixelAt(image, 150, 550));   // transparent left half: the green background shows
        Assert.Equal((220, 0, 0), PixelAt(image, 250, 550));   // opaque right half: blue
        var reader = PdfFileReader.Open(bytes);
        var smask = reader.ObjectNumbers.Select(reader.GetObject).OfType<PdfStream>()
            .Single(s => s.Dictionary.GetName("Subtype") == "Image" && s.Dictionary.ContainsKey("SMask")).Dictionary["SMask"];
        Assert.Equal("DeviceGray", reader.ResolveDictionary(smask)!.GetName("ColorSpace"));
    }

    [Fact]
    public async Task ReplaceImage_LeavesThePageContentUntouched_SoTextKeepsItsSpacing()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));
        var before = await RedactionTestHelpers.ReadCharsAsync(handle, 0);

        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 0), CutOut(), Ct);

        var after = await RedactionTestHelpers.ReadCharsAsync(handle, 0);
        Assert.Equal(before.Select(c => c.Text), after.Select(c => c.Text));
        Assert.All(before.Zip(after), pair => Assert.True(pair.First.Origin.IsNear(pair.Second.Origin, 0.01), $"{pair.First.Text} moved"));
    }

    [Fact]
    public async Task RestoreImage_PutsTheOriginalBack()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateImagePdf(tagged: false)));
        var snapshot = await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 0), CutOut(), Ct);

        await _editor.RestoreImageAsync(handle, snapshot, Ct);

        Assert.False(Assert.Single(await _editor.GetImageObjectsAsync(handle, 0, Ct)).HasSoftMask);
        Assert.Equal((0, 0, 220), PixelAt(await RenderAsync(handle), 150, 550)); // red again
    }

    [Fact]
    public async Task ReplaceImage_RefusesInlineImages()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(M3Pdfs.CreateInlineImagePdf()));
        Assert.Single(await _editor.GetImageObjectsAsync(handle, 0, Ct));

        await Assert.ThrowsAsync<NotSupportedException>(() => _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 0), CutOut(), Ct));
    }

    [Fact]
    public async Task ReplaceImage_KeepsTheOriginalBytesAsAPrefix_ForIncrementalSaves()
    {
        var original = M3Pdfs.CreateImagePdf(tagged: false);
        var handle = fixture.Handle(await fixture.OpenAsync(original));

        await _editor.ReplaceImageAsync(handle, new PdfImageObjectRef(0, 0), CutOut(), Ct);
        var path = fixture.NewPath();
        await fixture.Editor.SaveAsync(handle, path, new PdfSaveOptions(Incremental: true), Ct);

        var saved = await File.ReadAllBytesAsync(path, Ct);
        Assert.True(saved.AsSpan(0, original.Length).SequenceEqual(original), "the original bytes must survive an incremental save");
        Assert.Contains("/SMask", Encoding.Latin1.GetString(saved, original.Length, saved.Length - original.Length), StringComparison.Ordinal);
    }

    /// <summary>A 40 x 20 cut-out: left half transparent, right half opaque blue (straight BGRA).</summary>
    internal static ImageFrameBuffer CutOut()
    {
        var pixels = ImageFrameBuffer.Create(40, 20, PixelFormatKind.Bgra8Straight);
        for (var y = 0; y < 20; y++)
        {
            var row = pixels.GetRow(y);
            for (var x = 0; x < 40; x++)
            {
                row[(x * 4) + 0] = 220;
                row[(x * 4) + 3] = (byte)(x < 20 ? 0 : 255);
            }
        }

        return pixels;
    }
}
