using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;
using static PreviewClone.Imaging.Tests.TestSupport.ContainerFiles;

namespace PreviewClone.Export.Tests;

/// <summary>
/// Saving a picture whose file holds more than the document: a PSD with layers was saved in place as one flat layer without a
/// word, also by Auto-Save. The first edit makes such a document a copy, and no way to write a file may replace the original.
/// </summary>
public sealed class FileOnlySaveTests : IDisposable
{
    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _codecs.Dispose();
        Directory.Delete(_folder, recursive: true);
    }

    [Theory]
    [InlineData("layers.psd", "its layers")]
    [InlineData("selection.psd", "its extra channels")]
    [InlineData("layers.tif", "its layers")]
    [InlineData("map.tif", "its position on the map")]
    [InlineData("motion.jpg", "its video")]
    [InlineData("stereo.jpg", "its further pictures")]
    [InlineData("animated.png", "its animation")]
    [InlineData("passes.exr", "its extra channels")]
    [InlineData("cube.dds", "its further pictures")]
    public async Task EditedPicture_NeverReplacesItsFile(string name, string what)
    {
        var path = await WriteAsync(name);
        var before = await File.ReadAllBytesAsync(path, Ct);
        await using var document = await OpenAsync(path);
        Assert.False(ProtectedFilePolicy.SaveRequiresSaveAs(document)); // unedited: nothing special
        Assert.Null(ProtectedFilePolicy.OpenNotice(document));
        Assert.Equal(AutoSaveBlockReason.ForkedCopy, AutoSaveEligibility.Evaluate(document));
        await RotateAsync(document);
        Assert.True(ProtectedFilePolicy.SaveRequiresSaveAs(document));
        Assert.Equal(PersistenceMode.CopyOnEditForked, ProtectedFilePolicy.Resolve(document, PersistenceMode.AutoSaveWithLocalSnapshots));
        Assert.Contains(what, ProtectedFilePolicy.ForkNotice(document), StringComparison.Ordinal);

        var save = await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveDocumentAsync(document, Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveDocumentAsAsync(document, path.ToUpperInvariant(), Ct));
        var export = await new ExportService(_codecs).ExportAsync(new ExportJobSpec(document, document.GetPayload<ImageDocState>().SourceFormatId!, path), null, Ct);

        Assert.Contains(what, save.Message, StringComparison.Ordinal);
        Assert.False(export.Succeeded);
        Assert.Contains(what, export.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(document.IsDirty);
        Assert.Single(Directory.GetFiles(_folder));

        // The copy is an ordinary document from then on.
        var copy = Path.Combine(_folder, Path.GetFileNameWithoutExtension(name) + ProtectedFilePolicy.CopyNameSuffix(document) + Path.GetExtension(name));
        document.PersistenceMode = PersistenceMode.CopyOnEditForked;
        var result = await Service().SaveDocumentAsAsync(document, copy, Ct);
        Assert.Contains(what, result.Note, StringComparison.Ordinal);
        Assert.Contains(name, result.Note, StringComparison.Ordinal);
        Assert.Equal(FileOnlyContent.None, document.GetPayload<ImageDocState>().FileOnlyContent);
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);
        await RotateAsync(document);
        Assert.True((await Service().SaveDocumentAsync(document, Ct)).Written);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        await using var again = await OpenAsync(copy);
        Assert.Equal(FileOnlyContent.None, again.GetPayload<ImageDocState>().FileOnlyContent);
    }

    /// <summary>The names proposed for the copies, and a file without anything special.</summary>
    [Theory]
    [InlineData("layers.psd", " (flat copy)")]
    [InlineData("motion.jpg", " (copy)")]
    [InlineData("plain.psd", "")]
    public async Task ProposedName(string name, string suffix)
    {
        await using var document = await OpenAsync(await WriteAsync(name));
        await RotateAsync(document);
        Assert.Equal(suffix, ProtectedFilePolicy.CopyNameSuffix(document));
    }

    [Fact]
    public async Task UneditedSaveAs_CopiesTheLayers()
    {
        var path = await WriteAsync("layers.psd");
        await using var document = await OpenAsync(path);
        var copy = Path.Combine(_folder, "copy.psd");
        await Service().SaveDocumentAsAsync(document, copy, Ct);
        Assert.Equal(await File.ReadAllBytesAsync(path, Ct), await File.ReadAllBytesAsync(copy, Ct));
        Assert.Equal(FileOnlyContent.Layers, document.GetPayload<ImageDocState>().FileOnlyContent);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Revert_FindsTheLayersAgain(bool withEngine)
    {
        var path = await WriteAsync("plain.psd");
        await using var document = await OpenAsync(path);
        await File.WriteAllBytesAsync(path, Psd([new("One"), new("Two")]), Ct);
        await Service(withEngine).RevertAsync(document, Ct);
        Assert.Equal(FileOnlyContent.Layers, document.GetPayload<ImageDocState>().FileOnlyContent);
    }

    /// <summary>Textures with mip levels opened as one frame per level, and saving them was refused.</summary>
    [Fact]
    public async Task DdsWithMipLevels_IsSavedInPlace_AndGetsNewOnes()
    {
        var path = Path.Combine(_folder, "texture.dds");
        await File.WriteAllBytesAsync(path, Dds(mips: 5), Ct);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        Assert.True((await Service().SaveDocumentAsync(document, Ct)).Written);
        var written = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(5, BitConverter.ToInt32(written, 28)); // dwMipMapCount
    }

    /// <summary>
    /// The TIFF encoder of Windows has no floating-point samples: an HDR picture was clipped at white and saved as 16-bit
    /// integers, in its own file.
    /// </summary>
    [Theory]
    [InlineData(PixelFormatKind.Rgba16Float)]
    [InlineData(PixelFormatKind.Rgba32Float)]
    public async Task FloatTiff_KeepsItsHighlightsAndItsDepth(PixelFormatKind format)
    {
        var path = Path.Combine(_folder, "float.tif");
        static float Expected(int i) => i % 4 == 3 ? 1f : i * 0.0021f; // up to 17 times white
        var hdr = ImageFrameBuffer.Create(64, 32, format);
        for (var i = 0; i < 64 * 32 * 4; i++)
        {
            if (format == PixelFormatKind.Rgba16Float)
            {
                MemoryMarshal.Cast<byte, Half>(hdr.Pixels.AsSpan())[i] = (Half)Expected(i);
            }
            else
            {
                MemoryMarshal.Cast<byte, float>(hdr.Pixels.AsSpan())[i] = Expected(i);
            }
        }

        await using (var file = File.Create(path))
        {
            await _codecs.EncodeAsync([hdr, hdr], file, new ImageEncodeOptions(WellKnownFormatIds.Tiff, 1, BitDepth: 32) { KeepFrameDepth = true }, Ct);
        }

        await using var document = await OpenAsync(path);
        Assert.Equal(2, document.GetPayload<ImageDocState>().Frames.Count);
        var before = document.GetPayload<ImageDocState>().Frames[0];
        Assert.Equal(PixelFormatKind.Rgba32Float, before.Format); // Other Windows programs misread TIFF files with 16-bit floats.
        for (var i = 0; i < 4; i++)
        {
            await RotateAsync(document);
        }

        await Service().SaveDocumentAsync(document, Ct);
        await using var again = await OpenAsync(path);
        var after = again.GetPayload<ImageDocState>().Frames[0];
        Assert.Equal(PixelFormatKind.Rgba32Float, after.Format);
        Assert.Equal(FileOnlyContent.None, again.GetPayload<ImageDocState>().FileOnlyContent);
        for (var i = 0; i < 64 * 32 * 4; i++)
        {
            var saved = MemoryMarshal.Cast<byte, float>(after.Pixels.AsSpan())[i];
            Assert.True(Math.Abs(saved - Expected(i)) <= Expected(i) * (format == PixelFormatKind.Rgba16Float ? 1e-3f : 1e-6f), $"{i}: {Expected(i)} became {saved}");
        }
    }

    private DocumentPersistenceService Service(bool withEngine = true) => new(_codecs, engines: withEngine ? [Engine()] : null);

    private ImageEngine Engine() => new(_codecs, new OverlaySceneGraphFactory());

    private Task<PreviewDocument> OpenAsync(string path) => Engine().OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);

    private static Task RotateAsync(PreviewDocument document)
        => document.UndoStack.ExecuteAsync(new RotateImageCommand(document.GetPayload<ImageDocState>(), 1, new ImageTransformService()), Ct);

    private async Task<string> WriteAsync(string name)
    {
        var path = Path.Combine(_folder, name);
        await File.WriteAllBytesAsync(path, name switch
        {
            "layers.psd" => Psd([new("One"), new("Two", Mask: true)]),
            "selection.psd" => Psd(extraChannels: 1, resources: [PsdChannelNames("Alpha 1")]),
            "plain.psd" => Psd(),
            "layers.tif" => Tiff(true, 3, 2, Blob(37724, TiffPhotoshopLayers())),
            "map.tif" => Tiff(false, 3, 2, Shorts(34735, false, 1, 1, 0, 0)),
            "motion.jpg" => [.. await EncodeAsync(WellKnownFormatIds.Jpeg), .. Mp4()],
            "stereo.jpg" => MultiPicture(await EncodeAsync(WellKnownFormatIds.Jpeg), await EncodeAsync(WellKnownFormatIds.Jpeg), 0x020002),
            "animated.png" => AnimatedPng(await EncodeAsync(WellKnownFormatIds.Png)),
            "passes.exr" => Exr(("R", 1), ("G", 1), ("B", 1), ("Z", 1)),
            "cube.dds" => Dds(cube: true),
            _ => throw new ArgumentOutOfRangeException(nameof(name)),
        }, Ct);
        return path;
    }

    private async Task<byte[]> EncodeAsync(string format)
    {
        var file = new MemoryStream();
        await _codecs.EncodeAsync([ImageFrameBuffer.CreateFilled(Width, Height, 10, 120, 200, 255)], file, new ImageEncodeOptions(format), Ct);
        return file.ToArray();
    }
}
