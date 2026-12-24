using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Color;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Vision;

namespace PreviewClone.Vision.TextLayers;

/// <summary>
/// Live Text layers (M3-DESIGN §3): native PDF text (words with quads from <see cref="IPdfDocumentHandle.GetTextRectsAsync"/>)
/// for text pages; for scanned pages (little or no native text and large image coverage from
/// <see cref="IPdfDocumentHandle.GetImageRegionsAsync"/>) and image frames, OCR through <see cref="IVisionService"/> on a rendered
/// page / the decoded frame. Native text always wins: OCR words overlapping native words are dropped (<see cref="TextLayerSource.Mixed"/>).
/// Layers are cached per document + page and invalidated by the page id / PDF revision / frame instance; OCR passes run one at a
/// time off the UI thread, are cancellable, and raise <see cref="TextLayerUpdated"/>. When Live Text is turned off in the
/// preferences, layers are empty.
/// </summary>
public sealed class TextLayerProvider : ITextLayerProvider
{
    /// <summary>Pages with fewer non-whitespace native characters count as having no text.</summary>
    public const int MinNativeCharacters = 20;

    /// <summary>The fraction of the page covered by raster images above which a text-less page counts as scanned.</summary>
    public const double ScannedImageCoverage = 0.4;

    /// <summary>The OCR render resolution.</summary>
    public const double OcrDpi = 300;

    private const int MaxNativeWords = 6000;
    private const long MaxOcrPixels = 40_000_000;
    private const int MaxCachedLayers = 512;


    private readonly IVisionService _vision;
    private readonly IPreferencesStore? _preferences;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _ocrGate = new(1, 1);
    private readonly ConcurrentDictionary<(Guid Document, int Page), Entry> _cache = new();
    private readonly Lock _pendingGate = new();
    private readonly Dictionary<(Guid Document, int Page, long Revision, object? Version, long Generation), Pending> _pending = [];
    private string? _ocrLanguage;
    private long _ocrGeneration; // bumped when the preferred OCR language changes: OCR and Mixed layers are then stale

    /// <summary>Creates the provider.</summary>
    /// <param name="vision">The Vision Service used for OCR.</param>
    /// <param name="preferences">The preferences (Live Text switch, preferred OCR language), optional.</param>
    /// <param name="logger">The logger.</param>
    public TextLayerProvider(IVisionService vision, IPreferencesStore? preferences = null, ILogger<TextLayerProvider>? logger = null)
    {
        _vision = vision ?? throw new ArgumentNullException(nameof(vision));
        _preferences = preferences;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        if (preferences is not null)
        {
            _ocrLanguage = preferences.Current.PreferredOcrLanguage;
            preferences.Changed += OnPreferencesChanged;
        }
    }

    /// <inheritdoc />
    public event EventHandler<TextLayerUpdatedEventArgs>? TextLayerUpdated;

    /// <inheritdoc />
    public async Task<TextLayer> GetTextLayerAsync(PreviewDocument document, int pageIndex, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentOutOfRangeException.ThrowIfNegative(pageIndex);
        ct.ThrowIfCancellationRequested();
        var space = document.Kind == DocumentKind.Pdf ? CoordinateSpaceKind.PdfPagePoints : CoordinateSpaceKind.ImagePixels;
        if (_preferences?.Current.LiveTextEnabled == false || document.IsDisposed || document.Kind is not (DocumentKind.Pdf or DocumentKind.Image))
        {
            return TextLayer.Empty(pageIndex, space);
        }

        var (revision, frame) = CurrentVersion(document, pageIndex);
        var generation = Interlocked.Read(ref _ocrGeneration);
        if (_cache.TryGetValue((document.Id, pageIndex), out var cached) && cached.Matches(revision, frame) && IsCurrent(cached, generation))
        {
            return cached.Layer;
        }

        // Concurrent requests for the same page version share one pass; the pass is cancelled when every waiter cancelled.
        var key = (document.Id, pageIndex, revision, frame, generation);
        Pending pending;
        lock (_pendingGate)
        {
            if (!_pending.TryGetValue(key, out pending!))
            {
                pending = new Pending();
                pending.Task = Task.Run(() => BuildAsync(document, pageIndex, revision, frame, generation, pending.Cancellation.Token), CancellationToken.None);
                _ = pending.Task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default); // the document may close after everybody stopped waiting
                _pending[key] = pending;
            }

            pending.Waiters++;
        }

        try
        {
            return await pending.Task.WaitAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            lock (_pendingGate)
            {
                pending.Waiters--;
                if (pending.Task.IsCompleted || pending.Waiters == 0)
                {
                    if (!pending.Task.IsCompleted)
                    {
                        pending.Cancellation.Cancel();
                    }

                    if (_pending.TryGetValue(key, out var current) && ReferenceEquals(current, pending))
                    {
                        _pending.Remove(key);
                    }
                }
            }
        }
    }

    /// <inheritdoc />
    public TextLayer? TryGetCached(PreviewDocument document, int pageIndex)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (!_cache.TryGetValue((document.Id, pageIndex), out var entry))
        {
            return null;
        }

        var (revision, frame) = CurrentVersion(document, pageIndex);
        return entry.Matches(revision, frame) && IsCurrent(entry, Interlocked.Read(ref _ocrGeneration)) ? entry.Layer : null;
    }

    /// <inheritdoc />
    public void Invalidate(PreviewDocument document, int? pageIndex = null)
    {
        ArgumentNullException.ThrowIfNull(document);
        foreach (var key in _cache.Keys)
        {
            if (key.Document == document.Id && (pageIndex is null || key.Page == pageIndex))
            {
                _cache.TryRemove(key, out _);
            }
        }
    }

    /// <summary>Decides whether a page is scanned: little or no native text and large raster-image coverage.</summary>
    /// <param name="nativeCharacters">The number of non-whitespace native characters.</param>
    /// <param name="imageCoverage">The fraction of the page covered by raster images.</param>
    /// <returns>Whether the page should be recognised with OCR.</returns>
    public static bool IsScannedPage(int nativeCharacters, double imageCoverage)
        => nativeCharacters < MinNativeCharacters && imageCoverage >= ScannedImageCoverage;

    /// <summary>Returns the fraction of the page box covered by raster image regions (vector fills excluded, overlaps capped).</summary>
    /// <param name="regions">The image regions (page points).</param>
    /// <param name="page">The page geometry.</param>
    /// <returns>The coverage in [0, 1].</returns>
    public static double ImageCoverage(IReadOnlyList<PdfImageRegion> regions, PdfPageGeometry page)
    {
        ArgumentNullException.ThrowIfNull(regions);
        ArgumentNullException.ThrowIfNull(page);
        var box = page.EffectiveBox.Normalize();
        var area = box.Width * box.Height;
        if (area <= 0)
        {
            return 0;
        }

        double covered = 0;
        foreach (var r in regions.Where(r => r.Class != ImageContentClass.ChromaticFill))
        {
            var b = r.Bounds.Normalize();
            if (b.IntersectsWith(box))
            {
                var i = b.Intersect(box);
                covered += i.Width * i.Height;
            }
        }

        return Math.Clamp(covered / area, 0, 1);
    }

    /// <summary>Builds native text lines (PDF user-space quads, visual top-left first) from the page text and per-word rectangles.</summary>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="pageIndex">The page.</param>
    /// <param name="text">The page text (string index = PDFium character index).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The lines.</returns>
    internal static async Task<IReadOnlyList<OcrLine>> BuildNativeLinesAsync(IPdfDocumentHandle handle, int pageIndex, string text, CancellationToken ct)
    {
        var lines = new List<OcrLine>();
        var words = new List<OcrWord>();
        var total = 0;
        var i = 0;
        while (i < text.Length && total < MaxNativeWords)
        {
            var c = text[i];
            if (c is '\r' or '\n')
            {
                Flush();
                i++;
                continue;
            }

            if (char.IsWhiteSpace(c) || char.IsControl(c))
            {
                i++;
                continue;
            }

            var start = i;
            while (i < text.Length && !char.IsWhiteSpace(text[i]) && !char.IsControl(text[i]))
            {
                i++;
            }

            ct.ThrowIfCancellationRequested();
            var rects = await handle.GetTextRectsAsync(pageIndex, start, i - start, ct).ConfigureAwait(false);
            if (rects.Count == 0)
            {
                continue;
            }

            var b = rects.Skip(1).Aggregate(rects[0].Normalize(), (acc, r) => acc.Union(r.Normalize()));
            var quad = new QuadD(new PointD(b.X, b.Bottom), new PointD(b.Right, b.Bottom), new PointD(b.Right, b.Y), new PointD(b.X, b.Y));
            words.Add(new OcrWord(text[start..i], quad, 1));
            total++;
        }

        Flush();
        return lines;

        void Flush()
        {
            if (words.Count > 0)
            {
                lines.Add(OcrLine.FromWords([.. words]));
                words.Clear();
            }
        }
    }

    /// <summary>Merges OCR lines into native lines: OCR words overlapping a native word are dropped (native text wins).</summary>
    /// <param name="native">The native lines.</param>
    /// <param name="ocr">The OCR lines (same space).</param>
    /// <returns>The merged lines.</returns>
    internal static IReadOnlyList<OcrLine> Merge(IReadOnlyList<OcrLine> native, IReadOnlyList<OcrLine> ocr)
    {
        var nativeBoxes = native.SelectMany(l => l.Words).Select(w => w.Quad.Bounds.Normalize()).ToArray();
        var merged = new List<OcrLine>(native);
        foreach (var line in ocr)
        {
            var kept = line.Words.Where(w =>
            {
                var b = w.Quad.Bounds.Normalize();
                return !nativeBoxes.Any(n => n.IntersectsWith(b) && n.Intersect(b) is var i && i.Width * i.Height >= 0.3 * b.Width * b.Height);
            }).ToArray();
            if (kept.Length == line.Words.Count)
            {
                merged.Add(line);
            }
            else if (kept.Length > 0)
            {
                merged.Add(OcrLine.FromWords(kept, line.Angle));
            }
        }

        return merged;
    }

    private static bool IsCurrent(Entry entry, long generation) => entry.Layer.Source == TextLayerSource.Native || entry.Generation == generation;

    // A new preferred OCR language makes recognised layers stale: drop them and tell listeners (Live Text restarts its pass).
    private void OnPreferencesChanged(object? sender, PreviewPreferences e)
    {
        if (string.Equals(e.PreferredOcrLanguage, _ocrLanguage, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _ocrLanguage = e.PreferredOcrLanguage;
        Interlocked.Increment(ref _ocrGeneration);
        var dropped = 0;
        foreach (var (key, entry) in _cache)
        {
            if (entry.Layer.Source != TextLayerSource.Native && _cache.TryRemove(key, out _))
            {
                dropped++;
            }
        }

        _logger.LogInformation("Preferred OCR language changed: {Count} recognised text layer(s) will be recognised again.", dropped);
    }

    private async Task<TextLayer> BuildAsync(PreviewDocument document, int pageIndex, long revision, object? frame, long generation, CancellationToken ct)
    {
        TextLayer layer;
        var raise = false;
        if (document.Kind == DocumentKind.Image)
        {
            if (frame is not ImageFrameBuffer buffer)
            {
                return TextLayer.Empty(pageIndex, CoordinateSpaceKind.ImagePixels);
            }

            var result = await RecognizeAsync(buffer, ct).ConfigureAwait(false);
            layer = result is null
                ? TextLayer.Empty(pageIndex, CoordinateSpaceKind.ImagePixels)
                : OcrGeometry.ToImageTextLayer(result, pageIndex, buffer.Width, buffer.Height, buffer.Width, buffer.Height) with { Revision = revision };
            raise = result is not null;
        }
        else
        {
            (layer, raise) = await BuildPdfLayerAsync(document, pageIndex, revision, ct).ConfigureAwait(false);
        }

        Store(document, pageIndex, layer, revision, frame, generation);
        if (raise && !layer.IsEmpty)
        {
            TextLayerUpdated?.Invoke(this, new TextLayerUpdatedEventArgs(document, layer));
        }

        return layer;
    }

    private async Task<(TextLayer Layer, bool FromOcr)> BuildPdfLayerAsync(PreviewDocument document, int pageIndex, long revision, CancellationToken ct)
    {
        if (document.EngineHandle is not IPdfDocumentHandle handle || pageIndex >= handle.PageCount)
        {
            return (TextLayer.Empty(pageIndex, CoordinateSpaceKind.PdfPagePoints), false);
        }

        Guid? pageId = document.Payload is PdfDocState pdf && pageIndex < pdf.PageOrder.Count ? pdf.PageOrder[pageIndex].Id : null;
        var text = await handle.GetPageTextAsync(pageIndex, ct).ConfigureAwait(false) ?? string.Empty;
        var native = await BuildNativeLinesAsync(handle, pageIndex, text, ct).ConfigureAwait(false);
        var nativeChars = text.Count(c => !char.IsWhiteSpace(c) && !char.IsControl(c));
        var layer = new TextLayer(pageIndex, CoordinateSpaceKind.PdfPagePoints, native, TextLayerSource.Native, null, VisionTier.Unavailable)
        {
            PageId = pageId,
            Revision = revision,
        };
        if (nativeChars >= MinNativeCharacters)
        {
            return (layer, false);
        }

        var geometry = await handle.GetPageGeometryAsync(pageIndex, ct).ConfigureAwait(false);
        var regions = await handle.GetImageRegionsAsync(pageIndex, ct).ConfigureAwait(false);
        if (!IsScannedPage(nativeChars, ImageCoverage(regions, geometry)))
        {
            return (layer, false);
        }

        var size = geometry.DisplaySizePoints;
        var scale = OcrDpi / 72.0;
        var pixels = size.Width * scale * size.Height * scale;
        if (pixels > MaxOcrPixels)
        {
            scale *= Math.Sqrt(MaxOcrPixels / pixels);
        }

        var render = await handle.RenderAsync(new PdfRenderRequest(pageIndex, scale, null, PdfRenderFlags.None, PdfRenderPurpose.Export), ct).ConfigureAwait(false);
        var result = await RecognizeAsync(render, ct).ConfigureAwait(false);
        if (result is null)
        {
            return (layer, false);
        }

        var ocr = OcrGeometry.ToPdfTextLayer(result, pageIndex, geometry, render.Width, render.Height);
        var lines = native.Count == 0 ? ocr.Lines : Merge(native, ocr.Lines);
        return (ocr with
        {
            Lines = lines,
            Source = native.Count == 0 ? TextLayerSource.Ocr : TextLayerSource.Mixed,
            PageId = pageId,
            Revision = revision,
        }, true);
    }

    private async Task<OcrResult?> RecognizeAsync(ImageFrameBuffer image, CancellationToken ct)
    {
        var readiness = await _vision.GetReadinessAsync(VisionCapability.TextRecognition, ct).ConfigureAwait(false);
        if (!readiness.IsReady)
        {
            return null;
        }

        await _ocrGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var options = new OcrOptions(_preferences?.Current.PreferredOcrLanguage);
            return await Task.Run(() => _vision.RecognizeTextAsync(image, options, ct), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException)
        {
            _logger.LogInformation(ex, "Live Text OCR is unavailable.");
            return null;
        }
        finally
        {
            _ocrGate.Release();
        }
    }

    private static (long Revision, object? Frame) CurrentVersion(PreviewDocument document, int pageIndex)
    {
        if (document.Kind == DocumentKind.Image)
        {
            var frames = document.Payload is ImageDocState image ? image.Frames : null;
            return (0, frames is not null && pageIndex < frames.Count ? frames[pageIndex] : null);
        }

        if (document.EngineHandle is not { } handle)
        {
            return (0, null);
        }

        var revision = handle is IPdfDocumentHandle pdfHandle ? pdfHandle.Revision : 0;
        Guid? pageId = document.Payload is PdfDocState pdf && pageIndex < pdf.PageOrder.Count ? pdf.PageOrder[pageIndex].Id : null;
        return (revision, pageId);
    }

    private void Store(PreviewDocument document, int pageIndex, TextLayer layer, long revision, object? frame, long generation)
    {
        // Nobody asks for the text of a closed document again.
        foreach (var stale in _cache.Where(kv => !kv.Value.Document.TryGetTarget(out var d) || d.IsDisposed).Select(kv => kv.Key).ToArray())
        {
            _cache.TryRemove(stale, out _);
        }

        if (_cache.Count >= MaxCachedLayers)
        {
            _cache.Clear();
        }

        // Image frames are referenced weakly (an edit replaces the frame and must not keep the old pixels alive); page ids are
        // values and are kept as is.
        _cache[(document.Id, pageIndex)] = frame is ImageFrameBuffer
            ? new Entry(layer, revision, null, new WeakReference<object>(frame), new WeakReference<PreviewDocument>(document), generation)
            : new Entry(layer, revision, frame, null, new WeakReference<PreviewDocument>(document), generation);
    }

    private sealed class Pending
    {
        public CancellationTokenSource Cancellation { get; } = new();

        public Task<TextLayer> Task { get; set; } = null!;

        public int Waiters { get; set; }
    }

    private sealed record Entry(TextLayer Layer, long Revision, object? Version, WeakReference<object>? Frame, WeakReference<PreviewDocument> Document, long Generation)
    {
        public bool Matches(long revision, object? version)
        {
            if (revision != Revision)
            {
                return false;
            }

            if (Frame is not null)
            {
                return version is not null && Frame.TryGetTarget(out var f) && ReferenceEquals(f, version);
            }

            return Equals(Version, version);
        }
    }
}
