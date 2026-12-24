using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Codecs;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Engine;
using PreviewClone.Imaging.Transforms;
using PreviewClone.Overlay;
using PreviewClone.Versioning;

namespace PreviewClone.Export.Tests;

/// <summary>
/// Saving 16-bit pictures that are too large to be opened with 16 bits (review finding F2): the document holds 8 bits per
/// channel, and none of the ways to write a file may replace the 16-bit original with them. The limit is lowered with
/// <see cref="ImageBufferLimit.Use"/>, so a 40 × 30 picture is "too large".
/// </summary>
public sealed class ReducedDepthSaveTests : IDisposable
{
    private const int Width = 40;
    private const int Height = 30;
    private const int TooSmallForSixteenBits = (Width * Height * 8) - 1;

    private readonly string _folder = TestDocs.NewFolder();
    private readonly ImageCodecRegistry _codecs = new();
    private readonly ImageTransformService _transforms = new();
    private readonly NtfsFileIdentityService _identity = new();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _codecs.Dispose();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Theory]
    [InlineData("scan.png")]
    [InlineData("scan.tif")]
    [InlineData("scan.psd")]
    public async Task Save_NeverReplacesTheOriginal(string name)
    {
        var path = await WriteAsync(name);
        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveDocumentAsync(document, Ct));

        Assert.Contains("16 bits", error.Message, StringComparison.Ordinal);
        Assert.Contains(name, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(document.IsDirty);
        Assert.Equal([name], Directory.GetFiles(_folder).Select(Path.GetFileName));
    }

    /// <summary>Save As over the original is the same loss, whichever way the path is written.</summary>
    [Theory]
    [InlineData("same")]
    [InlineData("upper case")]
    [InlineData("extended")]
    [InlineData("hard link")]
    public async Task SaveAs_OverTheOriginal_IsRefused(string way)
    {
        var path = await WriteAsync("scan.png");
        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        var target = way switch
        {
            "upper case" => path.ToUpperInvariant(),
            "extended" => @"\\?\" + path,
            "hard link" => Path.Combine(_folder, "link.png"),
            _ => path,
        };
        if (way == "hard link" && !CreateHardLink(target, path, 0))
        {
            Assert.Skip("The temporary folder does not support hard links.");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveDocumentAsAsync(document, target, Ct));

        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.Equal(path, document.FilePath);
        Assert.True(document.IsDirty);
    }

    /// <summary>Without an edit there is nothing to write: Save and Save As over the file itself change no byte.</summary>
    [Fact]
    public async Task Unedited_SavingOverItself_WritesNothing()
    {
        var path = await WriteAsync("scan.png");
        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);

        Assert.False((await Service().SaveDocumentAsync(document, Ct)).Written);
        Assert.False((await Service().SaveDocumentAsAsync(document, path, Ct)).Written);

        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(document.GetPayload<ImageDocState>().IsDepthReduced);
    }

    /// <summary>An unedited Save As is a copy of the file, so the copy has 16 bits and is protected like the original.</summary>
    [Fact]
    public async Task Unedited_SaveAsElsewhere_CopiesTheSixteenBits()
    {
        var path = await WriteAsync("scan.png");
        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        var copy = Path.Combine(_folder, "copy.png");

        await Service().SaveDocumentAsAsync(document, copy, Ct);

        Assert.Equal(before, await File.ReadAllBytesAsync(copy, Ct));
        await RotateAsync(document);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Service().SaveDocumentAsync(document, Ct));
        Assert.Equal(before, await File.ReadAllBytesAsync(copy, Ct));
    }

    [Fact]
    public async Task SaveAsElsewhere_WritesEightBits_SaysSo_AndThenSavesNormally()
    {
        var path = await WriteAsync("scan.png");
        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        document.PersistenceMode = PersistenceMode.CopyOnEditForked;
        var target = Path.Combine(_folder, "edited.png");

        var result = await Service().SaveDocumentAsAsync(document, target, Ct);

        Assert.True(result.Written);
        Assert.Contains("8 bits", result.Note, StringComparison.Ordinal);
        Assert.Contains("scan.png", result.Note, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.Equal(8, (await File.ReadAllBytesAsync(target, Ct))[24]);
        Assert.False(document.GetPayload<ImageDocState>().IsDepthReduced);
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);

        await RotateAsync(document);
        Assert.True((await Service().SaveDocumentAsync(document, Ct)).Written);
        Assert.False(document.IsDirty);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
    }

    /// <summary>The original was moved away: nothing is lost by writing a file in its place.</summary>
    [Fact]
    public async Task Save_WhenTheOriginalIsGone_Writes()
    {
        var path = await WriteAsync("scan.png");
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        File.Move(path, Path.Combine(_folder, "moved.png"));

        Assert.True((await Service().SaveDocumentAsync(document, Ct)).Written);
        Assert.False(document.GetPayload<ImageDocState>().IsDepthReduced);
    }

    /// <summary>A normal document gets a 16-bit version back that is too large: from then on its file is protected.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreVersion_OfALargeSixteenBitPicture_ProtectsIt(bool withEngine)
    {
        var path = await WriteAsync("scan.png");
        var original = await File.ReadAllBytesAsync(path, Ct);
        await using var store = new SqliteVersionStore(new VersionStoreOptions { RootDirectory = Path.Combine(_folder, "versions") });
        var version = await store.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.Opened), Ct);
        await WriteAsync("scan.png", bits: 8);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        Assert.False(document.GetPayload<ImageDocState>().IsDepthReduced);
        await RotateAsync(document);
        var service = Service(withEngine);
        await service.SaveDocumentAsync(document, Ct);

        await new VersionRestoreService(store, persistence: service).RestoreAsync(document, version!.Id, Ct);

        Assert.Equal(original, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(document.GetPayload<ImageDocState>().IsDepthReduced);
        await RotateAsync(document);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.SaveDocumentAsync(document, Ct));
        Assert.Equal(original, await File.ReadAllBytesAsync(path, Ct));
    }

    /// <summary>The other way round: an edited copy goes back to a version that fits and is an ordinary document again.</summary>
    [Fact]
    public async Task RestoreVersion_ThatFits_EndsTheCopy()
    {
        var path = await WriteAsync("scan.png", bits: 8);
        await using var store = new SqliteVersionStore(new VersionStoreOptions { RootDirectory = Path.Combine(_folder, "versions") });
        var version = await store.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.Opened), Ct);
        await WriteAsync("scan.png");
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        document.PersistenceMode = PersistenceMode.CopyOnEditForked;
        var service = Service();

        await new VersionRestoreService(store, persistence: service).RestoreAsync(document, version!.Id, Ct);

        Assert.False(document.GetPayload<ImageDocState>().IsDepthReduced);
        Assert.Equal(PersistenceMode.ExplicitSave, document.PersistenceMode);
        await RotateAsync(document);
        Assert.True((await service.SaveDocumentAsync(document, Ct)).Written);
    }

    [Fact]
    public async Task Export_OverTheOriginal_IsRefused_AndElsewhereWorks()
    {
        var path = await WriteAsync("scan.png");
        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        var export = new ExportService(_codecs, identity: _identity);

        var over = await export.ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Png, path.ToUpperInvariant()) { BitDepth = 16 }, null, Ct);
        var other = await export.ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Png, Path.Combine(_folder, "other.png")) { BitDepth = 16 }, null, Ct);

        Assert.False(over.Succeeded);
        Assert.Contains("16 bits", over.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(other.Succeeded, other.Message);
    }

    /// <summary>
    /// A gray 16-bit picture opens with a quarter of the memory of a colour one, so coloured markup can take it over the limit
    /// at the very end, when the file is written. The save fails with the reason and changes nothing; JPEG and 8-bit PNG work.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Gray_ThatDoesNotFitInColour_KeepsFileAndEdit_AndExportsWithEightBits(bool markup)
    {
        var path = Path.Combine(_folder, "gray.png");
        await using (var file = File.Create(path))
        {
            var gray = ImageFrameBuffer.Create(Width, Height, PixelFormatKind.Gray16);
            MemoryMarshal.Cast<byte, ushort>(gray.Pixels.AsSpan()).Fill(30000);
            await _codecs.EncodeAsync([gray], file, new ImageEncodeOptions(WellKnownFormatIds.Png, 1, false, 16), Ct);
        }

        var before = await File.ReadAllBytesAsync(path, Ct);
        using var limit = ImageBufferLimit.Use(TooSmallForSixteenBits);
        await using var document = await OpenAsync(path);
        var image = document.GetPayload<ImageDocState>();
        Assert.Equal(PixelFormatKind.Gray16, image.Frames[0].Format);
        await TestDocs.MakeDirtyAsync(document);
        var rasterizer = markup ? new SolidRectRasterizer(4, 4, 10, 10, new ColorRgba(255, 0, 0, 255)) : null;
        if (!markup)
        {
            image.Adjustments = GpuAdjustmentStack.Identity with { Saturation = 1.5f, Temperature = 0.4f };
        }

        var service = new DocumentPersistenceService(_codecs, rasterizer: rasterizer);
        var error = await Assert.ThrowsAsync<ImageTooLargeException>(() => service.SaveDocumentAsync(document, Ct));
        Assert.Contains("16 bits per channel", error.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(document.IsDirty);
        Assert.Single(Directory.GetFiles(_folder));

        var export = new ExportService(_codecs, rasterizer: rasterizer);
        var jpeg = await export.ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Jpeg, Path.Combine(_folder, "gray.jpg")), null, Ct);
        var eight = await export.ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Png, Path.Combine(_folder, "gray8.png")) { BitDepth = 8 }, null, Ct);
        var sixteen = await export.ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Png, Path.Combine(_folder, "gray16.png")) { BitDepth = 16 }, null, Ct);
        Assert.True(jpeg.Succeeded, jpeg.Message);
        Assert.True(eight.Succeeded, eight.Message);
        Assert.False(sixteen.Succeeded);
        Assert.Contains("16 bits per channel", sixteen.Message, StringComparison.Ordinal);
        await service.SaveDocumentAsAsync(document, Path.Combine(_folder, "saved.jpg"), Ct);
        Assert.False(document.IsDirty);
    }

    /// <summary>The encoder runs out of memory: the App ends on an OutOfMemoryException, so save and export report it instead.</summary>
    [Fact]
    public async Task OutOfMemory_WhileWriting_IsReported()
    {
        var path = await WriteAsync("scan.png");
        var before = await File.ReadAllBytesAsync(path, Ct);
        await using var document = await OpenAsync(path);
        await RotateAsync(document);
        var hungry = new HungryRasterizer();

        var error = await Assert.ThrowsAsync<ImageTooLargeException>(() => new DocumentPersistenceService(_codecs, rasterizer: hungry).SaveDocumentAsync(document, Ct));
        var exported = await new ExportService(_codecs, rasterizer: hungry).ExportAsync(new ExportJobSpec(document, WellKnownFormatIds.Png, Path.Combine(_folder, "out.png")), null, Ct);

        Assert.True(error.IsOutOfMemory);
        Assert.False(exported.Succeeded);
        Assert.Contains("memory", exported.Message, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(path, Ct));
        Assert.True(document.IsDirty);
        Assert.Single(Directory.GetFiles(_folder));
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string newFile, string existingFile, nint securityAttributes);

    private DocumentPersistenceService Service(bool withEngine = true)
        => new(_codecs, engines: withEngine ? [Engine()] : null, identity: _identity);

    private ImageEngine Engine() => new(_codecs, new OverlaySceneGraphFactory());

    private Task<PreviewDocument> OpenAsync(string path) => Engine().OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);

    private Task RotateAsync(PreviewDocument document)
        => document.UndoStack.ExecuteAsync(new RotateImageCommand(document.GetPayload<ImageDocState>(), 1, _transforms), Ct);

    private async Task<string> WriteAsync(string name, int bits = 16)
    {
        var frame = ImageFrameBuffer.Create(Width, Height, PixelFormatKind.Rgba16Straight);
        var values = MemoryMarshal.Cast<byte, ushort>(frame.Pixels.AsSpan());
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = i % 4 == 3 ? ushort.MaxValue : (ushort)(i * 13);
        }

        var path = Path.Combine(_folder, name);
        await using var file = File.Create(path);
        await _codecs.EncodeAsync([frame], file, new ImageEncodeOptions(_codecs.FindByExtension(Path.GetExtension(name))!.Id, 1, false, bits), Ct);
        return path;
    }

    private sealed class HungryRasterizer : Core.Abstractions.Overlay.IOverlayRasterizer
    {
        public bool HasMarkup(PreviewDocument document, int frameIndex) => true;

        public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct) => throw new OutOfMemoryException();
    }
}
