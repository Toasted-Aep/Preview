using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Ai;

/// <summary>
/// Search over recognised text (M3-DESIGN §3: "Search includes OCR text"): finds a query in OCR text layers and returns hits in
/// the same shape as native PDF search (<see cref="PdfSearchHit"/> with one rectangle per line in document space), so the
/// canvas tints them like native hits and the sidebar follows the page.
/// </summary>
internal static class OcrSearch
{
    /// <summary>PDFs up to this many pages wait for text layers that are not cached yet; longer ones use the cached layers.</summary>
    public const int MaxPagesToAwait = 40;

    /// <summary>
    /// Adds the OCR hits of a document to the native hits: images search the shown frame (hits on page 0); PDFs search every
    /// page whose layer contains recognised text, skipping words a native hit already covers. Never throws for OCR failures.
    /// </summary>
    /// <param name="provider">The text-layer provider.</param>
    /// <param name="document">The document.</param>
    /// <param name="frameIndex">The shown image frame (images only).</param>
    /// <param name="query">The query.</param>
    /// <param name="matchCase">Whether case must match.</param>
    /// <param name="wholeWord">Whether only whole words match.</param>
    /// <param name="nativeHits">The native hits (PDF), possibly empty.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="ct">The cancellation token.</param>
    /// <returns>All hits in page order.</returns>
    public static async Task<IReadOnlyList<PdfSearchHit>> AppendAsync(
        ITextLayerProvider provider,
        PreviewDocument document,
        int frameIndex,
        string query,
        bool matchCase,
        bool wholeWord,
        IReadOnlyList<PdfSearchHit> nativeHits,
        ILogger logger,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(nativeHits);
        if (string.IsNullOrWhiteSpace(query) || document.IsDisposed)
        {
            return nativeHits;
        }

        var results = new List<PdfSearchHit>(nativeHits);
        try
        {
            if (document.Kind == DocumentKind.Image)
            {
                var layer = provider.TryGetCached(document, frameIndex) ?? await provider.GetTextLayerAsync(document, frameIndex, ct).ConfigureAwait(true);
                results.AddRange(Find(layer, 0, query, matchCase, wholeWord));
                return results;
            }

            if (document.Payload is not PdfDocState pdf)
            {
                return nativeHits;
            }

            var await_ = pdf.PageCount <= MaxPagesToAwait;
            for (var page = 0; page < pdf.PageCount; page++)
            {
                ct.ThrowIfCancellationRequested();
                var layer = provider.TryGetCached(document, page);
                if (layer is null && await_)
                {
                    layer = await provider.GetTextLayerAsync(document, page, ct).ConfigureAwait(true);
                }

                if (layer is not null)
                {
                    layer = RedactionTextFilter.Apply(document, layer); // no OCR hits under staged redaction boxes
                }

                if (layer is null || layer.Source == TextLayerSource.Native || layer.IsEmpty)
                {
                    continue;
                }

                var native = nativeHits.Where(h => h.PageIndex == page).SelectMany(h => h.Quads).ToArray();
                results.AddRange(Find(layer, page, query, matchCase, wholeWord).Where(h => !h.Quads.Any(q => native.Any(n => Overlaps(q, n)))));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            logger.LogInformation(ex, "Searching recognised text failed.");
        }

        return results.OrderBy(h => h.PageIndex).ToArray(); // Stable: native hits keep their order, OCR hits follow per page.
    }

    /// <summary>Finds every occurrence of <paramref name="query"/> in a text layer (words joined by spaces in reading order).</summary>
    /// <param name="layer">The text layer.</param>
    /// <param name="hitPageIndex">The page index the hits report.</param>
    /// <param name="query">The query.</param>
    /// <param name="matchCase">Whether case must match.</param>
    /// <param name="wholeWord">Whether only whole words match.</param>
    /// <returns>The hits: one rectangle per line the match touches (document space).</returns>
    public static IReadOnlyList<PdfSearchHit> Find(TextLayer layer, int hitPageIndex, string query, bool matchCase, bool wholeWord)
    {
        ArgumentNullException.ThrowIfNull(layer);
        query = query?.Trim() ?? string.Empty;
        if (query.Length == 0 || layer.IsEmpty)
        {
            return [];
        }

        var text = new StringBuilder();
        var spans = new List<(int Start, int End, int Line, int Word)>();
        for (var l = 0; l < layer.Lines.Count; l++)
        {
            var words = layer.Lines[l].Words;
            for (var w = 0; w < words.Count; w++)
            {
                if (text.Length > 0)
                {
                    text.Append(' ');
                }

                spans.Add((text.Length, text.Length + words[w].Text.Length, l, w));
                text.Append(words[w].Text);
            }
        }

        var source = text.ToString();
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        var options = matchCase ? CompareOptions.None : CompareOptions.IgnoreCase;
        var hits = new List<PdfSearchHit>();
        var start = 0;
        while (start < source.Length)
        {
            var index = compare.IndexOf(source.AsSpan(start), query.AsSpan(), options, out var length);
            if (index < 0 || length <= 0)
            {
                break;
            }

            var matchStart = start + index;
            var matchEnd = matchStart + length;
            start = matchEnd;
            if (wholeWord && (IsWordChar(source, matchStart - 1) || IsWordChar(source, matchEnd)))
            {
                continue;
            }

            var rects = new List<RectD>();
            foreach (var line in spans.Where(s => s.Start < matchEnd && s.End > matchStart).GroupBy(s => s.Line))
            {
                RectD? union = null;
                foreach (var span in line)
                {
                    var bounds = layer.Lines[span.Line].Words[span.Word].Quad.Bounds.Normalize();
                    union = union is { } u ? Union(u, bounds) : bounds;
                }

                if (union is { } r)
                {
                    rects.Add(r);
                }
            }

            if (rects.Count > 0)
            {
                // Same excerpt shape as native hits (ellipses where cut, exact match position for the bold sidebar snippet).
                var from = Math.Max(0, matchStart - 30);
                var to = Math.Min(source.Length, matchEnd + 30);
                var lead = from > 0 ? "…" : string.Empty;
                hits.Add(new PdfSearchHit(hitPageIndex, matchStart, length, rects, lead + source[from..to] + (to < source.Length ? "…" : string.Empty))
                {
                    ExcerptMatchStart = lead.Length + matchStart - from,
                    ExcerptMatchLength = length,
                    Source = PdfSearchHitSource.LiveText,
                });
            }
        }

        return hits;
    }

    private static bool IsWordChar(string text, int index)
        => index >= 0 && index < text.Length && char.IsLetterOrDigit(text[index]);

    private static RectD Union(RectD a, RectD b)
    {
        var left = Math.Min(a.Left, b.Left);
        var top = Math.Min(a.Top, b.Top);
        var right = Math.Max(a.Right, b.Right);
        var bottom = Math.Max(a.Bottom, b.Bottom);
        return new RectD(left, top, right - left, bottom - top);
    }

    private static bool Overlaps(RectD a, RectD b)
        => a.Left < b.Right && b.Left < a.Right && a.Top < b.Bottom && b.Top < a.Bottom;
}
