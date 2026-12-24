using System.Text;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Color;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Export.Tests;

/// <summary>In-memory codec registry: "encodes" a small text header followed by one byte per pixel.</summary>
internal sealed class FakeCodecRegistry : IImageCodecRegistry
{
    public FakeCodecRegistry(params ImageFormatDescriptor[] formats) => Formats = formats;

    public IReadOnlyList<ImageFormatDescriptor> Formats { get; }

    public List<(IReadOnlyList<ImageFrameBuffer> Frames, ImageEncodeOptions Options)> Encodes { get; } = [];

    /// <summary>Runs before every encode (cancellation or failure injection).</summary>
    public Action<ImageEncodeOptions>? BeforeEncode { get; set; }

    public static ImageFormatDescriptor Format(string id, string ext, CodecTier tier = CodecTier.Standard, bool canEncode = true, bool alpha = false, bool multiFrame = false, bool quality = false, int[]? depths = null)
        => new(id, id.ToUpperInvariant(), [ext], tier, true, canEncode, alpha, quality, multiFrame, depths ?? [8], false);

    public static long ExpectedSize(IReadOnlyList<ImageFrameBuffer> frames, string formatId)
        => Encoding.ASCII.GetByteCount($"FAKE:{formatId}:{frames.Count}\n") + frames.Sum(f => (long)f.Width * f.Height);

    public ImageFormatDescriptor? FindByExtension(string extension)
        => Formats.FirstOrDefault(f => f.Extensions.Contains(extension, StringComparer.OrdinalIgnoreCase));

    public ImageFormatDescriptor? Sniff(ReadOnlySpan<byte> header) => null;

    public Task<DecodedImage> DecodeAsync(Stream stream, string? formatHint, CancellationToken ct)
    {
        var format = Formats.First(f => f.Id == formatHint);
        DecodedImage image = new([ImageFrameBuffer.CreateFilled(3, 3, 1, 2, 3, 255)], format, ExifOrientation.Normal, false, false, 1, ColorProfileInfo.Srgb);
        return Task.FromResult(image);
    }

    public async Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        BeforeEncode?.Invoke(options);
        ct.ThrowIfCancellationRequested();
        Encodes.Add((frames, options));
        var header = Encoding.ASCII.GetBytes($"FAKE:{options.FormatId}:{frames.Count}\n");
        await output.WriteAsync(header, ct);
        foreach (var frame in frames)
        {
            await output.WriteAsync(new byte[frame.Width * frame.Height], ct);
        }
    }
}

/// <summary>An engine handle over a fake PDF with letter-size pages.</summary>
internal sealed class FakePdfHandle(int pageCount) : IPdfDocumentHandle
{
    public int PageCount { get; } = pageCount;

    public List<PdfRenderRequest> Renders { get; } = [];

    public Dictionary<int, IReadOnlyList<AnnotationRecord>> Annotations { get; } = [];

    public string? OpenPassword { get; set; }

    public bool IsDisposed { get; private set; }

    /// <summary>Gets or sets a value indicating whether <see cref="RenderAsync"/> fails (to test cleanup on failure).</summary>
    public bool FailRender { get; set; }

    public ValueTask DisposeAsync()
    {
        IsDisposed = true;
        return ValueTask.CompletedTask;
    }

    public Task<PdfPageGeometry> GetPageGeometryAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult(PdfPageGeometry.Letter);

    public Task<string?> GetPageLabelAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult<string?>(null);

    public Task<ImageFrameBuffer> RenderAsync(PdfRenderRequest request, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        if (FailRender)
        {
            throw new IOException("The page could not be rendered (test).");
        }

        Renders.Add(request);
        var (w, h) = request.GetPagePixelSize(new SizeD(612, 792));
        return Task.FromResult(ImageFrameBuffer.CreateFilled(w, h, 255, 255, 255, 255));
    }

    public Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult(string.Empty);

    public Task<IReadOnlyList<PdfSearchHit>> SearchAsync(string query, PdfSearchOptions options, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PdfSearchHit>>([]);

    public Task<IReadOnlyList<PdfOutlineNode>> GetOutlineAsync(CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PdfOutlineNode>>([]);

    public Task<IReadOnlyList<PdfLinkInfo>> GetLinksAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PdfLinkInfo>>([]);

    public Task<IReadOnlyList<PdfFormFieldInfo>> GetFormFieldsAsync(int pageIndex, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<PdfFormFieldInfo>>([]);

    public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(int pageIndex, CancellationToken ct = default)
        => Task.FromResult(Annotations.TryGetValue(pageIndex, out var list) ? list : []);

    public Task<PdfSecurityInfo> GetSecurityAsync(CancellationToken ct = default) => Task.FromResult(PdfSecurityInfo.Unencrypted);

    public Task<int> GetTextCharIndexAtAsync(int pageIndex, PointD point, CancellationToken ct = default) => Task.FromResult(-1);

    public Task<IReadOnlyList<RectD>> GetTextRectsAsync(int pageIndex, int start, int count, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<RectD>>([]);
}

/// <summary>A PDF engine whose files contain "FAKEPDF:&lt;pageCount&gt;".</summary>
internal sealed class FakePdfEngine : IPdfEngine
{
    public DocumentKind Kind => DocumentKind.Pdf;

    public IReadOnlyCollection<string> SupportedExtensions { get; } = [".pdf"];

    public bool CanOpen(string extension, ReadOnlySpan<byte> header) => extension == ".pdf";

    public List<string?> OpenPasswords { get; } = [];

    /// <summary>Gets the documents this engine opened (for example redacted export copies), in order.</summary>
    public List<PreviewDocument> Opened { get; } = [];

    /// <summary>Gets the engine handles of <see cref="Opened"/> (a disposed document no longer exposes its handle).</summary>
    public List<FakePdfHandle> OpenedHandles { get; } = [];

    /// <summary>Gets or sets a hook that configures the handle of every opened document.</summary>
    public Action<FakePdfHandle>? OnOpened { get; set; }

    public IPdfDocumentHandle GetHandle(PreviewDocument doc) => (FakePdfHandle)doc.EngineHandle!;

    public async Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
    {
        var path = ((FileDocumentSource)source).Path;
        OpenPasswords.Add(options.Password);
        var text = await File.ReadAllTextAsync(path, ct);
        var pages = int.Parse(text.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);
        var doc = TestDocs.Pdf(pages, path);
        doc.PersistenceMode = options.PersistenceOverride ?? PersistenceMode.ExplicitSave;
        var handle = (FakePdfHandle)doc.EngineHandle!;
        Opened.Add(doc);
        OpenedHandles.Add(handle);
        OnOpened?.Invoke(handle);
        return doc;
    }
}

/// <summary>A structure editor that writes small text files describing what was saved.</summary>
internal sealed class FakePdfEditor : IPdfStructureEditor
{
    public List<string> Calls { get; } = [];

    public Task ReorderPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> newOrder, CancellationToken ct = default) => throw new NotSupportedException();

    public Task DeletePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, CancellationToken ct = default) => throw new NotSupportedException();

    public Task InsertBlankPageAsync(IPdfDocumentHandle handle, int index, SizeD sizePoints, CancellationToken ct = default) => throw new NotSupportedException();

    public Task<int> InsertPagesFromFileAsync(IPdfDocumentHandle handle, int index, string path, IReadOnlyList<int>? pages, string? password, CancellationToken ct = default) => throw new NotSupportedException();

    public Task RotatePagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, int quarterTurnsClockwise, CancellationToken ct = default) => throw new NotSupportedException();

    public Task SetCropBoxAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, RectD? cropBoxPoints, CancellationToken ct = default) => throw new NotSupportedException();

    /// <summary>Gets the handles pages were extracted from, in order.</summary>
    public List<IPdfDocumentHandle> ExtractedFrom { get; } = [];

    public Task ExtractPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, string outputPath, CancellationToken ct = default)
    {
        ExtractedFrom.Add(handle);
        Calls.Add($"extract:{string.Join(',', pages)}");
        return File.WriteAllTextAsync(outputPath, $"FAKEPDF:{pages.Count}", ct);
    }

    public Task WriteAnnotationsAsync(IPdfDocumentHandle handle, int page, IReadOnlyList<AnnotationRecord> annotations, CancellationToken ct = default)
    {
        Calls.Add($"annotations:{page}:{annotations.Count}");
        ((FakePdfHandle)handle).Annotations[page] = annotations;
        return Task.CompletedTask;
    }

    public List<PdfSaveOptions> SaveOptions { get; } = [];

    /// <summary>Gets or sets what happens while a file is being written (an edit, for example).</summary>
    public Action? WhileSaving { get; set; }

    public Task SaveAsync(IPdfDocumentHandle handle, string outputPath, PdfSaveOptions options, CancellationToken ct = default)
    {
        WhileSaving?.Invoke();
        SaveOptions.Add(options);
        Calls.Add(options.Sanitize ? "save:sanitized" : "save");
        return File.WriteAllTextAsync(outputPath, $"FAKEPDF:{handle.PageCount}", ct);
    }
}

internal sealed class FakePdfFactory : IPdfDocumentFactory
{
    public List<(int Pages, double Dpi)> Calls { get; } = [];

    public Task CreateFromImagesAsync(IReadOnlyList<ImageFrameBuffer> pages, string outputPath, double dpi, CancellationToken ct)
    {
        Calls.Add((pages.Count, dpi));
        return File.WriteAllTextAsync(outputPath, $"FAKEPDF:{pages.Count}", ct);
    }

    public Task CreateBlankAsync(string outputPath, SizeD pageSizePoints, int pageCount, CancellationToken ct)
        => File.WriteAllTextAsync(outputPath, $"FAKEPDF:{pageCount}", ct);
}

internal sealed class FakePdfSecurity(bool available) : IPdfSecurityService
{
    public bool IsAvailable { get; } = available;

    public string? UnavailableReason => IsAvailable ? null : "QPDF is not installed (test).";

    public List<PdfEncryptionOptions> Encryptions { get; } = [];

    public List<string?> CurrentPasswords { get; } = [];

    public async Task EncryptAsync(string inputPath, string outputPath, PdfEncryptionOptions options, string? currentPassword = null, CancellationToken ct = default)
    {
        Encryptions.Add(options);
        CurrentPasswords.Add(currentPassword);
        await File.WriteAllTextAsync(outputPath, await File.ReadAllTextAsync(inputPath, ct) + ":ENCRYPTED", ct);
    }

    public Task DecryptAsync(string inputPath, string outputPath, string password, CancellationToken ct = default) => throw new NotSupportedException();

    public Task LinearizeAsync(string inputPath, string outputPath, string? password = null, CancellationToken ct = default) => throw new NotSupportedException();
}

/// <summary>An image engine that "opens" any file as a 2x2 opaque PNG.</summary>
internal sealed class FakeImageEngine : IDocumentEngine
{
    public DocumentKind Kind => DocumentKind.Image;

    public IReadOnlyCollection<string> SupportedExtensions { get; } = [".png", ".jpg"];

    public bool CanOpen(string extension, ReadOnlySpan<byte> header) => true;

    public Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
        => Task.FromResult(TestDocs.Image(((FileDocumentSource)source).Path, ImageFrameBuffer.CreateFilled(2, 2, 9, 9, 9, 255), "png"));
}

internal static class TestDocs
{
    public static ImageFormatDescriptor Jpeg { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Jpeg, ".jpg", quality: true) with { Extensions = [".jpg", ".jpeg"] };

    public static ImageFormatDescriptor Png { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Png, ".png", alpha: true, depths: [8, 16]);

    public static ImageFormatDescriptor Tiff { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Tiff, ".tif", alpha: true, multiFrame: true, depths: [8, 16]);

    public static ImageFormatDescriptor Heic { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Heic, ".heic", canEncode: false);

    public static ImageFormatDescriptor Gif { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Gif, ".gif", CodecTier.Extended, alpha: true, multiFrame: true);

    public static ImageFormatDescriptor Bmp { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Bmp, ".bmp", CodecTier.Extended);

    public static ImageFormatDescriptor Dds { get; } = FakeCodecRegistry.Format(WellKnownFormatIds.Dds, ".dds", CodecTier.Extended, alpha: true);

    public static FakeCodecRegistry Codecs() => new(Jpeg, Png, Tiff, Heic, Gif, Bmp, Dds);

    public static PreviewDocument Image(string? path, ImageFrameBuffer? frame = null, string formatId = WellKnownFormatIds.Jpeg)
        => new(new ImageDocState([frame ?? ImageFrameBuffer.CreateFilled(8, 4, 10, 20, 30, 255)]) { SourceFormatId = formatId, DpiX = 300, DpiY = 300 }, path);

    public static PreviewDocument Pdf(int pages, string? path = null)
    {
        var payload = new PdfDocState(Enumerable.Range(0, pages).Select(i => PdfPageRef.Create(i, PdfPageGeometry.Letter)));
        return new PreviewDocument(payload, path) { EngineHandle = new FakePdfHandle(pages) };
    }

    public static AnnotationRecord Note(int page)
        => new(Guid.NewGuid(), AnnotationKind.Square, page, new RectD(10, 10, 50, 50), ColorRgba.Black, null, 1, null, null, null, null, null, null, false);

    public static Task MakeDirtyAsync(PreviewDocument document)
        => document.UndoStack.ExecuteAsync(new DelegateCommand("Edit", CommandCategory.Raster, () => { }, () => { }));

    public static string NewFolder()
    {
        var path = Path.Combine(Path.GetTempPath(), "PreviewClone.Export.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}

/// <summary>Collects reported progress values synchronously (Progress&lt;T&gt; would post to the thread pool).</summary>
internal sealed class RecordingProgress(Action<double>? onReport = null) : IProgress<double>
{
    public List<double> Values { get; } = [];

    public void Report(double value)
    {
        Values.Add(value);
        onReport?.Invoke(value);
    }
}

/// <summary>Pretends every frame carries markup and returns a recognisable replacement frame.</summary>
internal sealed class MarkingRasterizer : IOverlayRasterizer
{
    public ImageFrameBuffer Output { get; } = ImageFrameBuffer.CreateFilled(4, 4, 255, 0, 0, 255);

    public List<int> FrameIndices { get; } = [];

    public bool HasMarkup(PreviewDocument document, int frameIndex) => true;

    public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
    {
        FrameIndices.Add(frameIndex);
        return Task.FromResult(Output);
    }
}

/// <summary>Records redaction calls into a shared call log (to check ordering against the editor's calls).</summary>
internal sealed class FakeRedactionService(List<string> calls) : IPdfRedactionService
{
    public List<(IReadOnlyList<RedactionRect> Rects, RedactionOptions Options)> Applied { get; } = [];

    /// <summary>Gets the handles <see cref="ApplyAsync"/> was called on directly (scrubbing an open document in place).</summary>
    public List<IPdfDocumentHandle> AppliedInPlace { get; } = [];

    /// <summary>Gets the <see cref="RedactToFileAsync"/> calls: the source handle and the written file.</summary>
    public List<(IPdfDocumentHandle Handle, string OutputPath)> WrittenCopies { get; } = [];

    /// <summary>Gets or sets the warnings every report carries.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>Gets or sets a source that is cancelled while <see cref="RedactToFileAsync"/> runs (after the copy is written).</summary>
    public CancellationTokenSource? CancelAfterWrite { get; init; }

    public Task<RedactionReport> ApplyAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, CancellationToken ct)
    {
        AppliedInPlace.Add(handle);
        return Task.FromResult(Record(redactions, options));
    }

    public bool FailWrite { get; init; }

    public async Task<RedactionReport> RedactToFileAsync(IPdfDocumentHandle handle, IReadOnlyList<RedactionRect> redactions, RedactionOptions options, string outputPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var report = Record(redactions, options);
        if (FailWrite)
        {
            throw new IOException("The target is locked by another app.");
        }

        calls.Add("save:sanitized");
        WrittenCopies.Add((handle, outputPath));
        await File.WriteAllTextAsync(outputPath, $"FAKEPDF:{handle.PageCount}", ct);
        if (CancelAfterWrite is { } cts)
        {
            await cts.CancelAsync();
            ct.ThrowIfCancellationRequested();
        }

        return report;
    }

    private RedactionReport Record(IReadOnlyList<RedactionRect> redactions, RedactionOptions options)
    {
        calls.Add($"redact:{redactions.Count}");
        Applied.Add((redactions, options));
        return new RedactionReport(redactions.Count, 0, 0, 0, 0, Warnings, Warnings.Count == 0);
    }
}

/// <summary>Records adjustment calls and returns a recognisable frame (or the CPU reference result when asked).</summary>
internal sealed class FakeAdjustmentProcessor : IImageAdjustmentProcessor
{
    public List<(ImageFrameBuffer Source, GpuAdjustmentStack Stack, GainMapImage? GainMap, double Headroom)> Calls { get; } = [];

    public ImageFrameBuffer? Output { get; set; }

    public Task<ImageFrameBuffer> ApplyAsync(ImageFrameBuffer source, GpuAdjustmentStack adjustments, GainMapImage? gainMap, double headroom, CancellationToken ct)
    {
        Calls.Add((source, adjustments, gainMap, headroom));
        return Task.FromResult(Output ?? (gainMap is null && !source.Format.IsFloatingPoint()
            ? ImageFrameBuffer.CreateFilled(source.Width, source.Height, 9, 9, 9, 255)
            : ImageFrameBuffer.Create(source.Width, source.Height, PixelFormatKind.Rgba16Float)));
    }

    public Task<ImageHistogram> ComputeHistogramAsync(ImageFrameBuffer source, CancellationToken ct) => Task.FromResult(ImageHistogram.Compute(source, ct));

    public LevelsSuggestion AutoLevels(ImageHistogram histogram) => histogram.SuggestLevels();
}

/// <summary>Draws one solid sRGB rectangle onto whatever layer it is given (premultiplied BGRA8 layers only).</summary>
internal sealed class SolidRectRasterizer(int x, int y, int width, int height, ColorRgba color) : IOverlayRasterizer
{
    public List<PixelFormatKind> SeenFormats { get; } = [];

    public bool HasMarkup(PreviewDocument document, int frameIndex) => true;

    public Task<ImageFrameBuffer> RasterizeAsync(PreviewDocument document, int frameIndex, ImageFrameBuffer frame, CancellationToken ct)
    {
        SeenFormats.Add(frame.Format);
        var output = frame.Clone();
        if (frame.Format != PixelFormatKind.Bgra8Premultiplied)
        {
            return Task.FromResult(output);
        }

        for (var row = y; row < y + height; row++)
        {
            for (var col = x; col < x + width; col++)
            {
                var px = output.GetPixel(col, row);
                px[0] = (byte)Math.Round(color.B * color.A / 255.0);
                px[1] = (byte)Math.Round(color.G * color.A / 255.0);
                px[2] = (byte)Math.Round(color.R * color.A / 255.0);
                px[3] = color.A;
            }
        }

        return Task.FromResult(output);
    }
}
