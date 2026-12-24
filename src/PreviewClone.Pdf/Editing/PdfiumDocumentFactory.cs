using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Creates new PDF files with PDFium (<see cref="IPdfDocumentFactory"/>): one page per image (Export as PDF, image → PDF)
/// and blank documents. Output is written atomically.
/// </summary>
public sealed class PdfiumDocumentFactory : IPdfDocumentFactory
{
    private readonly PdfiumWorker _worker;
    private readonly ILogger _logger;

    /// <summary>Initializes the factory.</summary>
    /// <param name="worker">The PDFium worker.</param>
    /// <param name="logger">The logger.</param>
    public PdfiumDocumentFactory(PdfiumWorker worker, ILogger<PdfiumDocumentFactory>? logger = null)
    {
        _worker = worker ?? throw new ArgumentNullException(nameof(worker));
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    /// <remarks>
    /// Each page is exactly the size of its image at <paramref name="dpi"/> (a non-positive or non-finite value uses each
    /// image's own DPI). Pages larger than the 14 400 pt PDF limit are scaled down proportionally. Premultiplied and
    /// floating-point (linear scRGB) frames are converted to straight 8-bit sRGB; opaque images are stored without alpha,
    /// images with transparency get an /SMask. Conversion runs off the PDFium thread, one page at a time.
    /// </remarks>
    public async Task CreateFromImagesAsync(IReadOnlyList<ImageFrameBuffer> pages, string outputPath, double dpi, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        if (pages.Count == 0)
        {
            throw new ArgumentException("At least one image is required.", nameof(pages));
        }

        for (var i = 0; i < pages.Count; i++)
        {
            ArgumentNullException.ThrowIfNull(pages[i], $"{nameof(pages)}[{i}]");
        }

        await AtomicFile.WriteAsync(
            outputPath,
            async temp =>
            {
                var document = await _worker.InvokeAsync(NativeDocument.CreateNew, ct).ConfigureAwait(false);
                try
                {
                    foreach (var frame in pages)
                    {
                        ct.ThrowIfCancellationRequested();
                        var bitmap = await Task.Run(() => ImageBitmapConverter.Convert(frame), ct).ConfigureAwait(false);
                        var size = ComputePageSize(frame, dpi);
                        await _worker.InvokeAsync(() => document.AppendImagePage(bitmap, size), ct).ConfigureAwait(false);
                    }

                    await _worker.InvokeAsync(() => PdfiumStructureEditor.WriteToFile(document, temp, PdfiumConstants.SaveNoIncremental), ct).ConfigureAwait(false);
                }
                finally
                {
                    await ReleaseAsync(document).ConfigureAwait(false);
                }
            }).ConfigureAwait(false);
        _logger.LogDebug("Created {Path} from {Count} image(s).", outputPath, pages.Count);
    }

    /// <inheritdoc />
    public Task CreateBlankAsync(string outputPath, SizeD pageSizePoints, int pageCount, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageCount, 1);
        return AtomicFile.WriteAsync(
            outputPath,
            temp => _worker.InvokeAsync(
                () =>
                {
                    var document = NativeDocument.CreateNew();
                    try
                    {
                        document.AppendBlankPages(pageSizePoints, pageCount);
                        PdfiumStructureEditor.WriteToFile(document, temp, PdfiumConstants.SaveNoIncremental);
                    }
                    finally
                    {
                        document.ReleaseOnWorker();
                    }
                },
                ct));
    }

    /// <summary>Returns the page size of an image in points.</summary>
    /// <param name="frame">The image.</param>
    /// <param name="dpi">The requested resolution, or a non-positive value for the image's own.</param>
    /// <returns>The size, clamped to 1 … 14 400 pt with the aspect ratio kept.</returns>
    internal static SizeD ComputePageSize(ImageFrameBuffer frame, double dpi)
    {
        var useOwn = !double.IsFinite(dpi) || dpi <= 0;
        var dpiX = useOwn ? Sanitize(frame.DpiX) : dpi;
        var dpiY = useOwn ? Sanitize(frame.DpiY) : dpi;
        var width = frame.Width * UnitConverter.PointsPerInch / dpiX;
        var height = frame.Height * UnitConverter.PointsPerInch / dpiY;
        var shrink = Math.Min(1, NativeDocument.MaxPageSidePoints / Math.Max(width, height));
        return new SizeD(Math.Max(1, width * shrink), Math.Max(1, height * shrink));

        static double Sanitize(double value) => double.IsFinite(value) && value > 0 ? value : ImageFrameBuffer.DefaultDpi;
    }

    private async Task ReleaseAsync(NativeDocument document)
    {
        try
        {
            await _worker.InvokeAsync(document.ReleaseOnWorker).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The worker is shutting down; it releases every tracked document itself.
        }
    }
}
