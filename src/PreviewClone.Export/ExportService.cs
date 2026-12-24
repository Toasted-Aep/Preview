using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Export;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Export.Internal;
using PreviewClone.Export.IO;
using F = PreviewClone.Core.Abstractions.Imaging.WellKnownFormatIds;

namespace PreviewClone.Export;

/// <summary>
/// The Layer 6 export bus (SPEC §8 export dialog). Works only through Core ports resolved from DI: the image codec
/// registry for raster formats, the PDF engine / structure editor / document factory for PDF output and page rendering,
/// and the PDF security service for encryption. Formats are offered only when this machine can actually write them.
/// <para><b>M2 — Export scrubs too (M2-DESIGN §4).</b> A PDF with staged redactions (overlay redaction items and/or
/// <see cref="PdfDocState.StagedRedactions"/>) is never exported as is: PDF → PDF writes the output through
/// <see cref="IPdfRedactionService.RedactToFileAsync"/> (a page subset is extracted from a redacted private copy), and
/// PDF → image renders every page from a redacted private copy opened through the PDF engine, never from the live handle.
/// The open document, its staged boxes and its undo history are not touched (no reload). Exports without staged
/// redactions are unchanged. The scrubber's report is returned in <see cref="ExportResult.RedactionReport"/>.</para>
/// </summary>
public sealed class ExportService : IExportService
{
    /// <summary>The resolution used to render PDF pages when the job does not specify one.</summary>
    public const double DefaultPdfRenderDpi = 150;

    /// <summary>The page resolution used for image → PDF when neither the job nor the image specify one.</summary>
    public const double DefaultImageToPdfDpi = 72;

    private const double PointsPerInch = 72;

    private static readonly string[] StandardOrder = [F.Heic, F.Jpeg, F.Jpeg2000, F.OpenExr, F.Pdf, F.Png, F.Tiff, F.WebP];
    private static readonly string[] ExtendedOrder = [F.Gif, F.Ico, F.Bmp, F.Psd, F.Tga];

    private static readonly Dictionary<string, string> DisplayNames = new(StringComparer.Ordinal)
    {
        [F.Heic] = "HEIC",
        [F.Jpeg] = "JPEG",
        [F.Jpeg2000] = "JPEG-2000",
        [F.OpenExr] = "OpenEXR",
        [F.Pdf] = "PDF",
        [F.Png] = "PNG",
        [F.Tiff] = "TIFF",
        [F.WebP] = "WebP",
        [F.Gif] = "GIF",
        [F.Ico] = "ICO",
        [F.Bmp] = "BMP",
        [F.Psd] = "PSD",
        [F.Tga] = "TGA",
    };

    private readonly IImageCodecRegistry? _codecs;
    private readonly IPdfEngine? _pdfEngine;
    private readonly IPdfStructureEditor? _pdfEditor;
    private readonly IPdfDocumentFactory? _pdfFactory;
    private readonly IPdfSecurityService? _pdfSecurity;
    private readonly IPdfRedactionService? _redaction;
    private readonly ILogger _logger;
    private readonly ImageRenditionBuilder _renditions;
    private readonly ITextLayerProvider? _textLayers;
    private readonly IFileIdentityService? _identity;

    /// <summary>Initializes a new instance of the <see cref="ExportService"/> class. Every port is optional.</summary>
    /// <param name="codecs">The image codec registry (raster formats).</param>
    /// <param name="pdfEngine">The PDF engine (handles of open PDFs; required for PDF sources).</param>
    /// <param name="pdfEditor">The PDF structure editor (PDF → PDF).</param>
    /// <param name="pdfFactory">The PDF document factory (image → PDF).</param>
    /// <param name="pdfSecurity">The PDF security service (encryption).</param>
    /// <param name="logger">The logger.</param>
    /// <param name="rasterizer">The host's markup rasterizer: image markup is burned into exported pixels.</param>
    /// <param name="adjustments">The Adjust Color processor that bakes the stack into exported pixels; the CPU reference implementation is used when none is registered.</param>
    /// <param name="redaction">The permanent redaction engine (required to export a PDF with staged redactions).</param>
    /// <param name="textLayers">The Live Text layers (M3 Export › "Embed recognised text"); the option is ignored with a note when none is registered.</param>
    /// <param name="identity">Recognises a protected 16-bit original under another path (short name, junction, hard link); paths are compared when none is registered.</param>
    public ExportService(
        IImageCodecRegistry? codecs = null,
        IPdfEngine? pdfEngine = null,
        IPdfStructureEditor? pdfEditor = null,
        IPdfDocumentFactory? pdfFactory = null,
        IPdfSecurityService? pdfSecurity = null,
        ILogger<ExportService>? logger = null,
        IOverlayRasterizer? rasterizer = null,
        IImageAdjustmentProcessor? adjustments = null,
        IPdfRedactionService? redaction = null,
        ITextLayerProvider? textLayers = null,
        IFileIdentityService? identity = null)
    {
        _codecs = codecs;
        _identity = identity;
        _textLayers = textLayers;
        _pdfEngine = pdfEngine;
        _pdfEditor = pdfEditor;
        _pdfFactory = pdfFactory;
        _pdfSecurity = pdfSecurity;
        _redaction = redaction;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _renditions = new ImageRenditionBuilder(adjustments ?? new CpuImageAdjustmentProcessor(), rasterizer);
    }

    /// <summary>Gets the PDF filters this milestone can apply (only <see cref="PdfExportFilter.None"/>; the rest arrive in Milestone 2).</summary>
    public static IReadOnlyList<PdfExportFilter> SupportedPdfFilters { get; } = [PdfExportFilter.None];

    /// <summary>Gets a value indicating whether exported PDFs can be encrypted on this machine.</summary>
    public bool CanEncryptPdf => _pdfSecurity is { IsAvailable: true };

    /// <summary>Gets the reason PDF encryption is unavailable, or <see langword="null"/> when it is available.</summary>
    public string? PdfEncryptionUnavailableReason => CanEncryptPdf
        ? null
        : _pdfSecurity?.UnavailableReason ?? "PDF encryption needs the QPDF security service, which is not installed.";

    /// <summary>
    /// Returns how exporting <paramref name="document"/> as <paramref name="formatId"/> keeps its HDR content, for the Export
    /// sheet's "HDR preserved / HDR will be lost" hint (rules in <see cref="HdrExportPolicy"/>).
    /// </summary>
    /// <param name="document">The document being exported.</param>
    /// <param name="formatId">The target <see cref="ExportFormatInfo.Id"/>.</param>
    /// <param name="bitDepth">The bits per channel picked in the sheet, or <see langword="null"/> for the deepest the format supports.</param>
    /// <returns>
    /// <see cref="ExportHdrSupport.NotApplicable"/> for PDF sources, SDR images and unknown formats;
    /// <see cref="ExportHdrSupport.SdrOnly"/> for an HDR image exported as PDF.
    /// </returns>
    public ExportHdrSupport GetHdrSupport(PreviewDocument document, string formatId, int? bitDepth = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentException.ThrowIfNullOrEmpty(formatId);
        if (document.Payload is not ImageDocState image)
        {
            return ExportHdrSupport.NotApplicable;
        }

        if (formatId == F.Pdf)
        {
            return HdrExportPolicy.HasHdrContent(image) ? ExportHdrSupport.SdrOnly : ExportHdrSupport.NotApplicable;
        }

        var descriptor = _codecs?.Formats.FirstOrDefault(f => f.CanEncode && string.Equals(f.Id, formatId, StringComparison.Ordinal));
        return descriptor is null ? ExportHdrSupport.NotApplicable : HdrExportPolicy.Resolve(image, descriptor, bitDepth);
    }

    /// <summary>Returns whether <paramref name="formatId"/> can store HDR content at all (a gain map or float samples).</summary>
    /// <param name="formatId">The target format identifier.</param>
    /// <returns><see langword="true"/> for JPEG (Ultra HDR gain map) and the HDR-capable float formats.</returns>
    public bool CanFormatStoreHdr(string formatId)
    {
        ArgumentException.ThrowIfNullOrEmpty(formatId);
        var descriptor = _codecs?.Formats.FirstOrDefault(f => f.CanEncode && string.Equals(f.Id, formatId, StringComparison.Ordinal));
        return descriptor is not null
            && (descriptor.Id == F.Jpeg || HdrExportPolicy.CanStoreFloat(descriptor, descriptor.BitDepths.Count == 0 ? 8 : descriptor.BitDepths.Max()));
    }

    /// <inheritdoc/>
    public IReadOnlyList<ExportFormatInfo> GetFormats(DocumentKind source, bool includeExtended)
    {
        if (source is not (DocumentKind.Image or DocumentKind.Pdf))
        {
            return [];
        }

        return BuildCatalog()
            .Where(f => (includeExtended || f.Tier == CodecTier.Standard) && f.SourceKinds.Contains(source))
            .Select(f => f.IsPdf && source == DocumentKind.Pdf ? f with { SupportsDpi = false } : f)
            .ToArray();
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Staged redactions do not run for an estimate (the scrubber is far too slow to re-run on every settings change): a
    /// PDF's estimate is measured on the live document and the measured bytes are discarded, never written as an export.
    /// </remarks>
    /// <exception cref="NotSupportedException">The format or option combination cannot be exported.</exception>
    /// <exception cref="ImageTooLargeException">The picture does not fit into memory with these settings.</exception>
    public async Task<long> EstimateSizeAsync(ExportJobSpec spec, CancellationToken ct)
    {
        try
        {
            return await EstimateCoreAsync(spec, ct).ConfigureAwait(false);
        }
        catch (OutOfMemoryException ex)
        {
            throw ImageTooLargeException.NotEnoughMemory(ex);
        }
    }

    private async Task<long> EstimateCoreAsync(ExportJobSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var format = Validate(spec);
        ct.ThrowIfCancellationRequested();
        var document = spec.Document;
        switch (document.Payload)
        {
            case ImageDocState image when !format.IsPdf:
            {
                var descriptor = RequireDescriptor(format.Id);
                var options = BuildEncodeOptions(spec, descriptor, image.DpiX, image.DpiY, image.SourceProfile);
                var rendition = await _renditions.BuildAsync(document, image, SelectFrames(document, image, descriptor), descriptor, options.BitDepth, ct).ConfigureAwait(true);
                return await EncodeToCountingStreamAsync(rendition.Frames, options with { GainMap = rendition.GainMap }, ct).ConfigureAwait(false);
            }

            case ImageDocState image:
            {
                var dpi = ValidDpi(spec.Dpi) ?? ValidDpi(image.DpiX) ?? DefaultImageToPdfDpi;
                var rendition = await _renditions.BuildAsync(document, image, image.Frames.ToArray(), format: null, bitDepth: null, ct).ConfigureAwait(true);
                return await MeasureTempFileAsync(".pdf", p => _pdfFactory!.CreateFromImagesAsync(rendition.Frames, p, dpi, ct), ct).ConfigureAwait(false);
            }

            case PdfDocState when format.IsPdf:
            {
                var handle = _pdfEngine!.GetHandle(document);
                var pages = ResolvePages(spec.PageIndices, handle.PageCount);
                return await MeasureTempFileAsync(".pdf", p => WritePdfPagesAsync(handle, pages, p, [], ct), ct).ConfigureAwait(false);
            }

            case PdfDocState:
            {
                var handle = _pdfEngine!.GetHandle(document);
                var pages = ResolvePages(spec.PageIndices, handle.PageCount);
                var descriptor = RequireDescriptor(format.Id);
                var dpi = ValidDpi(spec.Dpi) ?? DefaultPdfRenderDpi;
                var first = await RenderPageAsync(handle, pages[0], dpi, ct).ConfigureAwait(false);
                var one = await EncodeToCountingStreamAsync([first], BuildEncodeOptions(spec, descriptor, dpi, dpi, ColorProfileInfo.Srgb), ct).ConfigureAwait(false);
                return one * pages.Count;
            }

            default:
                throw new NotSupportedException($"{document.Kind} documents cannot be exported in this milestone.");
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Never throws for export failures: they are reported through <see cref="ExportResult.Status"/>. A PDF with staged
    /// redactions is exported redacted (see the class remarks) and the scrubber's report is returned in
    /// <see cref="ExportResult.RedactionReport"/>; the open document is not modified. Cancelling reports
    /// <see cref="ExportStatus.Cancelled"/> and leaves no file behind.
    /// </remarks>
    public async Task<ExportResult> ExportAsync(ExportJobSpec spec, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        var output = spec.OutputPath;
        try
        {
            ct.ThrowIfCancellationRequested();
            var format = Validate(spec);
            ArgumentException.ThrowIfNullOrWhiteSpace(output, nameof(spec));
            output = Path.GetFullPath(output);
            ProtectedOriginal.ThrowIfTarget(spec.Document, output, _identity);
            var reporter = new MonotonicProgress(progress);
            reporter.Report(0);
            var result = await ExportCoreAsync(spec with { OutputPath = output }, format, reporter, ct).ConfigureAwait(false);
            reporter.Report(1);
            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return Cancelled(output);
        }
        catch (NotSupportedException ex)
        {
            return ExportResult.NotSupported(output, ex.Message);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Export of {Document} as {Format} failed", spec.Document.DisplayName, spec.FormatId);
            return ExportResult.Failure(output, ex is OutOfMemoryException memory ? ImageTooLargeException.NotEnoughMemory(memory) : ex);
        }
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Each document is written to <c>OutputFolder/&lt;name&gt;&lt;ext&gt;</c> with the template's settings (all pages).
    /// Name collisions follow <see cref="BatchExportSpec.Conflict"/>; two documents of this batch never overwrite each
    /// other. Cancellation marks the current and remaining items <see cref="ExportStatus.Cancelled"/>. Each PDF with staged
    /// redactions is exported redacted (M2-DESIGN §4: the same rule applies to every PDF of the batch) and its item carries
    /// the scrubber's report in <see cref="ExportResult.RedactionReport"/>. No open document is modified.
    /// </remarks>
    public async Task<BatchExportResult> ExportBatchAsync(BatchExportSpec spec, IProgress<double>? progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        ArgumentNullException.ThrowIfNull(spec.Documents);
        ArgumentNullException.ThrowIfNull(spec.Template);
        ArgumentException.ThrowIfNullOrWhiteSpace(spec.OutputFolder);

        var count = spec.Documents.Count;
        var results = new ExportResult[count];
        var overall = new MonotonicProgress(progress);
        overall.Report(0);
        var folder = Path.GetFullPath(spec.OutputFolder);
        var format = FindFormat(spec.FormatId);
        Exception? folderError = null;
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            folderError = ex;
        }

        var produced = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < count; i++)
        {
            var document = spec.Documents[i];
            if (ct.IsCancellationRequested)
            {
                results[i] = Cancelled(null);
                continue;
            }

            if (folderError is not null)
            {
                results[i] = ExportResult.Failure(folder, folderError);
                continue;
            }

            if (format is null)
            {
                results[i] = ExportResult.NotSupported(null, UnknownFormatMessage(spec.FormatId));
                continue;
            }

            var target = Path.Combine(folder, BaseNameOf(document) + format.Extension);
            var resolved = ExportFiles.ResolveConflict(target, spec.Conflict, produced);
            if (resolved is null)
            {
                results[i] = ExportResult.Skipped(target, $"\"{Path.GetFileName(target)}\" already exists.");
                overall.Report((i + 1) / (double)count);
                continue;
            }

            var job = spec.Template with { Document = document, FormatId = spec.FormatId, OutputPath = resolved, PageIndices = null };
            var result = await ExportAsync(job, overall.Slice(i / (double)count, (i + 1) / (double)count), ct).ConfigureAwait(false);
            if (result.Succeeded)
            {
                produced.Add(resolved);
            }

            results[i] = result;
            overall.Report((i + 1) / (double)count);
        }

        return new BatchExportResult(results);
    }

    private static ExportResult Cancelled(string? output) => new(ExportStatus.Cancelled, output, 0, "The export was cancelled.");

    private static string UnknownFormatMessage(string formatId) => $"\"{formatId}\" is not an export format this PC can write.";

    private static double? ValidDpi(double? dpi) => dpi is { } d && double.IsFinite(d) && d > 0 ? d : null;

    private static string BaseNameOf(PreviewDocument document)
    {
        var name = document.FilePath is { } path ? Path.GetFileNameWithoutExtension(path) : Path.GetFileNameWithoutExtension(document.DisplayName);
        return ExportFiles.SanitizeFileName(name);
    }

    private static string NormalizeExtension(string extension, string id)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return "." + id;
        }

        return extension.StartsWith('.') ? extension.ToLowerInvariant() : "." + extension.ToLowerInvariant();
    }

    private static int Rank(ExportFormatInfo f)
    {
        var standard = Array.IndexOf(StandardOrder, f.Id);
        if (standard >= 0)
        {
            return standard;
        }

        var extended = Array.IndexOf(ExtendedOrder, f.Id);
        return extended >= 0 ? 100 + extended : 200;
    }

    private static IReadOnlyList<int> ResolvePages(IReadOnlyList<int>? requested, int pageCount)
    {
        if (pageCount <= 0)
        {
            throw new InvalidOperationException("The PDF has no pages to export.");
        }

        if (requested is null || requested.Count == 0)
        {
            return Enumerable.Range(0, pageCount).ToArray();
        }

        var seen = new HashSet<int>();
        var pages = new List<int>(requested.Count);
        foreach (var page in requested)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(page, nameof(requested));
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(page, pageCount, nameof(requested));
            if (seen.Add(page))
            {
                pages.Add(page);
            }
        }

        return pages;
    }

    private static bool IsWholeDocumentInOrder(IReadOnlyList<int> pages, int pageCount)
    {
        if (pages.Count != pageCount)
        {
            return false;
        }

        for (var i = 0; i < pages.Count; i++)
        {
            if (pages[i] != i)
            {
                return false;
            }
        }

        return true;
    }

    private static string NumberedPath(string path, int pageNumber, int digits)
    {
        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var number = pageNumber.ToString(CultureInfo.InvariantCulture).PadLeft(digits, '0');
        return Path.Combine(directory, $"{name}-{number}{Path.GetExtension(path)}");
    }

    private static ImageEncodeOptions BuildEncodeOptions(ExportJobSpec spec, ImageFormatDescriptor descriptor, double dpiX, double dpiY, ColorProfileInfo profile)
    {
        var dpi = ValidDpi(spec.Dpi);
        return new ImageEncodeOptions(
            descriptor.Id,
            spec.Quality,
            spec.IncludeAlpha && descriptor.SupportsAlpha,
            ImagePixels.ResolveBitDepth(descriptor.BitDepths, spec.BitDepth),
            dpi ?? ValidDpi(dpiX),
            dpi ?? ValidDpi(dpiY),
            profile);
    }

    private static IReadOnlyList<ImageFrameBuffer> SelectFrames(PreviewDocument document, ImageDocState image, ImageFormatDescriptor descriptor)
        => image.Frames.Count > 1 && ImagePixels.HoldsEveryFrame(descriptor, image.Frames) ? image.Frames.ToArray() : [ImagePixels.SelectFrame(document, image)];

    private static Task<ImageFrameBuffer> RenderPageAsync(IPdfDocumentHandle handle, int page, double dpi, CancellationToken ct)
        => handle.RenderAsync(
            new PdfRenderRequest(page, dpi / PointsPerInch, null, PdfRenderFlags.Annotations | PdfRenderFlags.FormFields, PdfRenderPurpose.Export),
            ct);

    private static async Task<long> MeasureTempFileAsync(string extension, Func<string, Task> produce, CancellationToken ct)
    {
        var temp = ExportFiles.CreatePrivateTempPath("ExportEstimates", extension);
        try
        {
            await produce(temp).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return ExportFiles.SizeOf(temp);
        }
        finally
        {
            ExportFiles.TryDelete(temp);
        }
    }

    private IEnumerable<ExportFormatInfo> BuildCatalog()
    {
        var formats = new List<ExportFormatInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (_codecs is not null)
        {
            DocumentKind[] rasterSources = _pdfEngine is null ? [DocumentKind.Image] : [DocumentKind.Image, DocumentKind.Pdf];
            foreach (var d in _codecs.Formats)
            {
                if (d is null || !d.CanEncode || d.Id == F.Pdf || !seen.Add(d.Id))
                {
                    continue;
                }

                formats.Add(new ExportFormatInfo(
                    d.Id,
                    DisplayNames.GetValueOrDefault(d.Id, d.DisplayName),
                    NormalizeExtension(d.DefaultExtension, d.Id),
                    Array.IndexOf(StandardOrder, d.Id) >= 0 ? CodecTier.Standard : CodecTier.Extended,
                    rasterSources,
                    d.SupportsQuality,
                    d.SupportsAlpha,
                    d.BitDepths.Count == 0 ? [8] : d.BitDepths.Distinct().Order().ToArray(),
                    SupportsDpi: true,
                    IsPdf: false));
            }
        }

        var pdfSources = new List<DocumentKind>(2);
        if (_pdfFactory is not null)
        {
            pdfSources.Add(DocumentKind.Image);
        }

        if (_pdfEditor is not null && _pdfEngine is not null)
        {
            pdfSources.Add(DocumentKind.Pdf);
        }

        if (pdfSources.Count > 0)
        {
            formats.Add(new ExportFormatInfo(F.Pdf, "PDF", ".pdf", CodecTier.Standard, pdfSources.ToArray(), false, false, [8], true, true));
        }

        return formats.OrderBy(Rank).ThenBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase);
    }

    private ExportFormatInfo? FindFormat(string? formatId)
        => formatId is null ? null : BuildCatalog().FirstOrDefault(f => string.Equals(f.Id, formatId, StringComparison.Ordinal));

    private ImageFormatDescriptor RequireDescriptor(string formatId)
        => _codecs?.Formats.FirstOrDefault(f => f.CanEncode && string.Equals(f.Id, formatId, StringComparison.Ordinal))
            ?? throw new NotSupportedException(UnknownFormatMessage(formatId));

    private ExportFormatInfo Validate(ExportJobSpec spec)
    {
        ArgumentNullException.ThrowIfNull(spec.Document);
        ObjectDisposedException.ThrowIf(spec.Document.IsDisposed, spec.Document);
        var format = FindFormat(spec.FormatId) ?? throw new NotSupportedException(UnknownFormatMessage(spec.FormatId));
        if (!format.SourceKinds.Contains(spec.Document.Kind))
        {
            throw new NotSupportedException($"{spec.Document.Kind} documents cannot be exported as {format.DisplayName} on this PC.");
        }

        if (spec.PdfFilter != PdfExportFilter.None)
        {
            throw new NotSupportedException($"The \"{spec.PdfFilter}\" filter arrives in Milestone 2; export without a filter.");
        }

        if (spec.Encryption is { HasAnyPassword: true })
        {
            if (!format.IsPdf)
            {
                throw new NotSupportedException($"{format.DisplayName} files cannot be encrypted; only PDF exports can carry a password.");
            }

            if (!CanEncryptPdf)
            {
                throw new NotSupportedException(PdfEncryptionUnavailableReason);
            }
        }

        return format;
    }

    private async Task<ExportResult> ExportCoreAsync(ExportJobSpec spec, ExportFormatInfo format, MonotonicProgress progress, CancellationToken ct)
        => spec.Document.Payload switch
        {
            ImageDocState image when format.IsPdf => await ImageToPdfAsync(spec, image, progress, ct).ConfigureAwait(false),
            ImageDocState image => await ImageToImageAsync(spec, image, format, progress, ct).ConfigureAwait(false),
            PdfDocState pdf when format.IsPdf => await PdfToPdfAsync(spec, pdf, progress, ct).ConfigureAwait(false),
            PdfDocState pdf => await PdfToImageAsync(spec, pdf, format, progress, ct).ConfigureAwait(false),
            _ => throw new NotSupportedException($"{spec.Document.Kind} documents cannot be exported in this milestone."),
        };

    private async Task<ExportResult> ImageToImageAsync(ExportJobSpec spec, ImageDocState image, ExportFormatInfo format, MonotonicProgress progress, CancellationToken ct)
    {
        var descriptor = RequireDescriptor(format.Id);
        var baseOptions = BuildEncodeOptions(spec, descriptor, image.DpiX, image.DpiY, image.SourceProfile);
        var rendition = await _renditions.BuildAsync(spec.Document, image, SelectFrames(spec.Document, image, descriptor), descriptor, baseOptions.BitDepth, ct).ConfigureAwait(true);
        var frames = rendition.Frames;
        var options = baseOptions with { GainMap = rendition.GainMap, LoopCount = image.LoopCount };
        if (ValidDpi(spec.Dpi) is null && ImageResolution.ForFrames(image, frames) is (null, null))
        {
            // Pages that carry resolutions of their own (a multi-page TIFF) keep them.
            options = options with { DpiX = null, DpiY = null };
        }

        progress.Report(0.1);
        var bytes = await ExportFiles.WriteAtomicAsync(spec.OutputPath, temp => EncodeToFileAsync(frames, temp, options, ct), ct).ConfigureAwait(false);
        return ExportResult.Success(spec.OutputPath, bytes);
    }

    private async Task<ExportResult> ImageToPdfAsync(ExportJobSpec spec, ImageDocState image, MonotonicProgress progress, CancellationToken ct)
    {
        if (image.Frames.Count == 0)
        {
            throw new InvalidOperationException($"\"{spec.Document.DisplayName}\" has no pixels to export.");
        }

        var factory = _pdfFactory ?? throw new NotSupportedException("Exporting images as PDF requires the PDF engine.");
        var dpi = ValidDpi(spec.Dpi) ?? ValidDpi(image.DpiX) ?? DefaultImageToPdfDpi;
        var frames = (await _renditions.BuildAsync(spec.Document, image, image.Frames.ToArray(), format: null, bitDepth: null, ct).ConfigureAwait(true)).Frames;
        progress.Report(0.1);
        var bytes = await ExportFiles.WriteAtomicAsync(
            spec.OutputPath,
            temp => ProducePdfAsync(temp, spec.Encryption, currentPassword: null, plain => factory.CreateFromImagesAsync(frames, plain, dpi, ct), progress, ct),
            ct).ConfigureAwait(false);
        return WithNote(
            ExportResult.Success(spec.OutputPath, bytes),
            image.Frames.Any(f => f.Format.IsInteger16()) ? "The PDF holds the 16-bit image with 8 bits per channel." : null);
    }

    private async Task<ExportResult> PdfToPdfAsync(ExportJobSpec spec, PdfDocState pdf, MonotonicProgress progress, CancellationToken ct)
    {
        var editor = _pdfEditor ?? throw new NotSupportedException("Exporting PDFs requires the PDF engine.");
        var engine = _pdfEngine ?? throw new NotSupportedException("Exporting PDFs requires the PDF engine.");
        var handle = engine.GetHandle(spec.Document);
        var pages = ResolvePages(spec.PageIndices, handle.PageCount);

        // Read the document model before the first await (it belongs to the UI thread).
        var redactions = StagedRedactionCollector.Collect(spec.Document, pdf, _logger);
        if (redactions.Count == 0)
        {
            // Collected on the caller's context: the overlay below is read from the document model too.
            var recognized = spec.EmbedRecognizedText
                ? await CollectRecognizedTextAsync(spec.Document, pages, ct).ConfigureAwait(true)
                : RecognizedText.None;
            await PdfOverlayWriter.WriteAsync(spec.Document, editor, handle, ct).ConfigureAwait(false);
            progress.Report(0.2);
            var plainBytes = await ExportFiles.WriteAtomicAsync(
                spec.OutputPath,
                temp => ProducePdfAsync(temp, spec.Encryption, handle.OpenPassword, plain => WritePdfPagesAsync(handle, pages, plain, recognized.Layers, ct), progress, ct),
                ct).ConfigureAwait(false);
            return WithNote(ExportResult.Success(spec.OutputPath, plainBytes), recognized.Note);
        }

        var redactor = RequireRedactor(spec.Document, redactions.Count);
        var options = RedactionOptionsFor(pdf);
        using var guard = new PageOrderGuard(spec.Document, pdf);
        var wholeDocument = IsWholeDocumentInOrder(pages, handle.PageCount);

        // The staged boxes are applied permanently below; they must not also be written as /Redact annotations.
        await PdfOverlayWriter.WriteAsync(spec.Document, editor, handle, includeStagedRedactions: false, ct).ConfigureAwait(false);
        progress.Report(0.2);
        var report = RedactionReport.Empty;
        var bytes = await ExportFiles.WriteAtomicAsync(
            spec.OutputPath,
            temp => ProducePdfAsync(
                temp,
                spec.Encryption,
                handle.OpenPassword,
                async plain =>
                {
                    if (wholeDocument)
                    {
                        // The scrubber redacts a private copy of the live document and writes it sanitized: the export target.
                        report = await redactor.RedactToFileAsync(handle, redactions, options, plain, ct).ConfigureAwait(false);
                        await guard.ThrowIfChangedAsync(ct).ConfigureAwait(false);
                        return;
                    }

                    // A page subset is extracted from the redacted (sanitized) copy, never from the live handle.
                    var copy = await RedactedPdfCopy.CreateAsync(redactor, engine, handle, redactions, options, ct).ConfigureAwait(false);
                    await using (copy.ConfigureAwait(false))
                    {
                        await guard.ThrowIfChangedAsync(ct).ConfigureAwait(false);
                        report = copy.Report;
                        progress.Report(0.5);
                        await editor.ExtractPagesAsync(copy.Handle, pages, plain, ct).ConfigureAwait(false);
                    }
                },
                progress,
                ct),
            ct).ConfigureAwait(false);
        var redacted = Redacted(spec.Document, ExportResult.Success(spec.OutputPath, bytes), report, redactions.Count);

        // OCR of the unredacted pages would put redacted words back into the file: never embedded with redactions.
        return spec.EmbedRecognizedText
            ? WithNote(redacted, "Recognised text was not embedded because the export applies redactions.")
            : redacted;
    }

    private async Task<ExportResult> PdfToImageAsync(ExportJobSpec spec, PdfDocState pdf, ExportFormatInfo format, MonotonicProgress progress, CancellationToken ct)
    {
        var engine = _pdfEngine ?? throw new NotSupportedException("Exporting PDF pages requires the PDF engine.");
        var handle = engine.GetHandle(spec.Document);
        var descriptor = RequireDescriptor(format.Id);
        var pages = ResolvePages(spec.PageIndices, handle.PageCount);
        var dpi = ValidDpi(spec.Dpi) ?? DefaultPdfRenderDpi;
        var options = BuildEncodeOptions(spec, descriptor, dpi, dpi, ColorProfileInfo.Srgb);

        // Read the document model before the first await (it belongs to the UI thread).
        var redactions = StagedRedactionCollector.Collect(spec.Document, pdf, _logger);
        if (redactions.Count == 0)
        {
            if (_pdfEditor is not null)
            {
                // Unsaved markup lives in the overlay; push it into the handle so the rendered pages show it.
                await PdfOverlayWriter.WriteAsync(spec.Document, _pdfEditor, handle, ct).ConfigureAwait(false);
            }

            progress.Report(0.05);
            return await RenderPagesAsync(spec, format, descriptor, handle, pages, dpi, options, progress, ct).ConfigureAwait(false);
        }

        var redactor = RequireRedactor(spec.Document, redactions.Count);
        var redactionOptions = RedactionOptionsFor(pdf);
        using var guard = new PageOrderGuard(spec.Document, pdf);
        if (_pdfEditor is not null)
        {
            // Unsaved markup reaches the copy through the handle; the staged boxes are applied, not written as annotations.
            await PdfOverlayWriter.WriteAsync(spec.Document, _pdfEditor, handle, includeStagedRedactions: false, ct).ConfigureAwait(false);
        }

        // Pages are rendered only from a redacted private copy; the live handle never renders an exported page.
        var copy = await RedactedPdfCopy.CreateAsync(redactor, engine, handle, redactions, redactionOptions, ct).ConfigureAwait(false);
        await using (copy.ConfigureAwait(false))
        {
            await guard.ThrowIfChangedAsync(ct).ConfigureAwait(false);
            progress.Report(0.05);
            var result = await RenderPagesAsync(spec, format, descriptor, copy.Handle, pages, dpi, options, progress, ct).ConfigureAwait(false);
            return Redacted(spec.Document, result, copy.Report, redactions.Count);
        }
    }

    /// <summary>Renders <paramref name="pages"/> of <paramref name="source"/> and encodes them (one multi-frame file or numbered files).</summary>
    private async Task<ExportResult> RenderPagesAsync(
        ExportJobSpec spec,
        ExportFormatInfo format,
        ImageFormatDescriptor descriptor,
        IPdfDocumentHandle source,
        IReadOnlyList<int> pages,
        double dpi,
        ImageEncodeOptions options,
        MonotonicProgress progress,
        CancellationToken ct)
    {
        var span = 0.9 / pages.Count;
        if (pages.Count == 1 || ImagePixels.HoldsPages(descriptor))
        {
            var frames = new List<ImageFrameBuffer>(pages.Count);
            for (var i = 0; i < pages.Count; i++)
            {
                frames.Add(await RenderPageAsync(source, pages[i], dpi, ct).ConfigureAwait(false));
                progress.Report(0.05 + ((i + 1) * span * 0.8));
            }

            var bytes = await ExportFiles.WriteAtomicAsync(spec.OutputPath, temp => EncodeToFileAsync(frames, temp, options, ct), ct).ConfigureAwait(false);
            return ExportResult.Success(spec.OutputPath, bytes);
        }

        var digits = (pages.Max() + 1).ToString(CultureInfo.InvariantCulture).Length;
        var written = new List<string>(pages.Count);
        long total = 0;
        try
        {
            for (var i = 0; i < pages.Count; i++)
            {
                var path = NumberedPath(spec.OutputPath, pages[i] + 1, digits);
                var frame = await RenderPageAsync(source, pages[i], dpi, ct).ConfigureAwait(false);
                total += await ExportFiles.WriteAtomicAsync(path, temp => EncodeToFileAsync([frame], temp, options, ct), ct).ConfigureAwait(false);
                written.Add(path);
                progress.Report(0.05 + ((i + 1) * span));
            }
        }
        catch
        {
            // All or nothing: do not leave a partial set of numbered pages behind.
            foreach (var path in written)
            {
                ExportFiles.TryDelete(path);
            }

            throw;
        }

        return new ExportResult(
            ExportStatus.Succeeded,
            written[0],
            total,
            string.Create(CultureInfo.InvariantCulture, $"Exported {written.Count} pages as separate {format.DisplayName} files ({Path.GetFileName(written[0])} … {Path.GetFileName(written[^1])})."));
    }

    /// <summary>Returns the redaction engine, or refuses the export: staged redactions are never exported unscrubbed.</summary>
    private IPdfRedactionService RequireRedactor(PreviewDocument document, int count)
        => _redaction ?? throw new NotSupportedException(string.Create(
            CultureInfo.InvariantCulture,
            $"\"{document.DisplayName}\" has {count} staged redaction(s), but the permanent redaction engine is not installed. Nothing was exported."));

    private static RedactionOptions RedactionOptionsFor(PdfDocState pdf)
        => RedactionOptions.Default with { PageOrder = pdf.PageOrder.Select(p => p.Id).ToArray() };

    /// <summary>Logs the redaction report and attaches it (plus a one-line note in the message) to a successful export.</summary>
    private ExportResult Redacted(PreviewDocument document, ExportResult result, RedactionReport report, int count)
    {
        foreach (var warning in report.Warnings)
        {
            _logger.LogWarning("Redaction of the exported copy of {Document}: {Warning}", document.DisplayName, warning);
        }

        if (!report.Verified)
        {
            _logger.LogWarning("Redaction of the exported copy of {Document} could not be verified", document.DisplayName);
        }

        var note = string.Create(
            CultureInfo.InvariantCulture,
            $"{(count == 1 ? "1 staged redaction was" : $"{count} staged redactions were")} applied permanently to the export{(report.HasWarnings ? $" with {report.Warnings.Count} warning(s)" : string.Empty)}; the open document keeps its staged boxes.");
        var message = string.IsNullOrEmpty(result.Message) ? note : result.Message + " " + note;
        return result with { Message = message, RedactionReport = report };
    }

    private async Task WritePdfPagesAsync(IPdfDocumentHandle handle, IReadOnlyList<int> pages, string path, IReadOnlyList<TextLayer> invisibleText, CancellationToken ct)
    {
        var editor = _pdfEditor ?? throw new NotSupportedException("Exporting PDFs requires the PDF engine.");
        if (IsWholeDocumentInOrder(pages, handle.PageCount))
        {
            var options = invisibleText.Count > 0 ? PdfSaveOptions.Default with { InvisibleText = invisibleText } : PdfSaveOptions.Default;
            await editor.SaveAsync(handle, path, options, ct).ConfigureAwait(false);
            return;
        }

        if (invisibleText.Count == 0)
        {
            await editor.ExtractPagesAsync(handle, pages, path, ct).ConfigureAwait(false);
            return;
        }

        // A page subset with recognised text: extract the pages into a private copy, then write the copy with the layers
        // renumbered to the copy's page order (the live document is never given the invisible text).
        var engine = _pdfEngine ?? throw new NotSupportedException("Exporting PDFs requires the PDF engine.");
        var copyPath = ExportFiles.CreatePrivateTempPath("RecognizedTextExports", ".pdf");
        PreviewDocument? copy = null;
        try
        {
            await editor.ExtractPagesAsync(handle, pages, copyPath, ct).ConfigureAwait(false);
            copy = await engine.OpenAsync(new FileDocumentSource(copyPath), new DocumentOpenOptions(handle.OpenPassword, PersistenceMode.ReadOnly), ct).ConfigureAwait(false);
            var copyHandle = engine.GetHandle(copy);
            var renumbered = RecognizedTextPlanner.Renumber(invisibleText, pages);
            await editor.SaveAsync(copyHandle, path, PdfSaveOptions.Default with { InvisibleText = renumbered }, ct).ConfigureAwait(false);
        }
        finally
        {
            if (copy is not null)
            {
                await copy.DisposeAsync().ConfigureAwait(false);
            }

            ExportFiles.TryDelete(copyPath);
        }
    }

    /// <summary>
    /// Resolves the recognised-text layers of the exported pages (M3 Export › "Embed recognised text"): only pages whose
    /// text came from OCR are embedded (native text is already searchable). A page whose recognition fails is skipped
    /// and logged; the export itself goes on.
    /// </summary>
    private async Task<RecognizedText> CollectRecognizedTextAsync(PreviewDocument document, IReadOnlyList<int> pages, CancellationToken ct)
    {
        if (_textLayers is null)
        {
            return new RecognizedText([], "Recognised text could not be embedded: text recognition is not available.");
        }

        var layers = new List<TextLayer>();
        var mixed = 0;
        foreach (var page in pages.Distinct())
        {
            ct.ThrowIfCancellationRequested();
            TextLayer? layer;
            try
            {
                layer = _textLayers.TryGetCached(document, page)
                    ?? await _textLayers.GetTextLayerAsync(document, page, ct).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Text recognition of page {Page} of {Document} failed; its text is not embedded", page + 1, document.DisplayName);
                continue;
            }

            if (layer?.Source == TextLayerSource.Mixed)
            {
                mixed++;
            }

            if (RecognizedTextPlanner.IsEmbeddable(layer))
            {
                layers.Add(layer!);
            }
        }

        string? note = layers.Count switch
        {
            0 => null,
            1 => "Recognised text of 1 page was embedded as invisible text.",
            _ => string.Create(CultureInfo.InvariantCulture, $"Recognised text of {layers.Count} pages was embedded as invisible text."),
        };
        if (mixed > 0)
        {
            _logger.LogInformation("{Count} page(s) of {Document} mix native and recognised text; they are left as they are", mixed, document.DisplayName);
        }

        return new RecognizedText(layers, note);
    }

    /// <summary>Appends a one-line note to a successful result's message.</summary>
    private static ExportResult WithNote(ExportResult result, string? note)
        => string.IsNullOrEmpty(note)
            ? result
            : result with { Message = string.IsNullOrEmpty(result.Message) ? note : result.Message + " " + note };

    /// <summary>The recognised-text layers to embed and the note for the result message.</summary>
    private sealed record RecognizedText(IReadOnlyList<TextLayer> Layers, string? Note)
    {
        public static RecognizedText None { get; } = new([], null);
    }

    /// <summary>Produces the PDF and, when export encryption is requested, encrypts it through the security service.</summary>
    /// <param name="temp">The file to produce.</param>
    /// <param name="encryption">The export encryption, or <see langword="null"/>.</param>
    /// <param name="currentPassword">The open password of the produced plain file when it keeps the source's encryption.</param>
    /// <param name="producePlain">Writes the PDF before export encryption is applied.</param>
    /// <param name="progress">The progress sink.</param>
    /// <param name="ct">The cancellation token.</param>
    private async Task ProducePdfAsync(string temp, PdfEncryptionOptions? encryption, string? currentPassword, Func<string, Task> producePlain, MonotonicProgress progress, CancellationToken ct)
    {
        if (encryption is not { HasAnyPassword: true })
        {
            await producePlain(temp).ConfigureAwait(false);
            return;
        }

        var security = _pdfSecurity is { IsAvailable: true } s ? s : throw new NotSupportedException(PdfEncryptionUnavailableReason);
        var plain = ExportFiles.CreateTempPath(temp);
        try
        {
            await producePlain(plain).ConfigureAwait(false);
            progress.Report(0.7);
            await security.EncryptAsync(plain, temp, encryption, currentPassword, ct).ConfigureAwait(false);
        }
        finally
        {
            ExportFiles.TryDelete(plain);
        }
    }

    private async Task EncodeToFileAsync(IReadOnlyList<ImageFrameBuffer> frames, string path, ImageEncodeOptions options, CancellationToken ct)
    {
        var codecs = _codecs ?? throw new NotSupportedException("Exporting images requires the image engine.");
        var stream = ExportFiles.CreateOutputStream(path);
        await using (stream.ConfigureAwait(false))
        {
            await codecs.EncodeAsync(frames, stream, options, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private async Task<long> EncodeToCountingStreamAsync(IReadOnlyList<ImageFrameBuffer> frames, ImageEncodeOptions options, CancellationToken ct)
    {
        var codecs = _codecs ?? throw new NotSupportedException("Exporting images requires the image engine.");
        try
        {
            using var counter = new CountingStream();
            await codecs.EncodeAsync(frames, counter, options, ct).ConfigureAwait(false);
            return counter.Length;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or NotSupportedException or OutOfMemoryException))
        {
            // Some encoders read back what they wrote (the counting stream discards data): measure in memory instead.
            using var buffer = new MemoryStream();
            await codecs.EncodeAsync(frames, buffer, options, ct).ConfigureAwait(false);
            return buffer.Length;
        }
    }
}
