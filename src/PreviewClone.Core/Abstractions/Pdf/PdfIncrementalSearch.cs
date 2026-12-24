using System.Diagnostics;
using System.Runtime.CompilerServices;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>One step of an incremental search.</summary>
/// <param name="Hits">The hits found on the pages of this step, in page order.</param>
/// <param name="PagesSearched">How many pages have been searched so far.</param>
/// <param name="PageCount">How many pages the search covers.</param>
/// <param name="ReachedMaxHits">Whether the search stopped early because it found <see cref="PdfSearchOptions.MaxHits"/> hits.</param>
public sealed record PdfSearchProgress(IReadOnlyList<PdfSearchHit> Hits, int PagesSearched, int PageCount, bool ReachedMaxHits)
{
    /// <summary>Gets a value indicating whether this is the last step.</summary>
    public bool IsComplete => ReachedMaxHits || PagesSearched >= PageCount;
}

/// <summary>
/// Streams a full-text search page batch by page batch (live search in the sidebar): every batch is a separate
/// <see cref="IPdfDocumentHandle.SearchAsync"/> call restricted with <see cref="PdfSearchOptions.PageIndices"/>, so an engine
/// that serializes its work (PDFium's single worker thread) interleaves page rendering between batches and a long document
/// stays responsive. Batch sizes adapt so each call takes roughly <see cref="TargetBatchDuration"/>.
/// </summary>
public static class PdfIncrementalSearch
{
    /// <summary>The time one batch should take.</summary>
    public static readonly TimeSpan TargetBatchDuration = TimeSpan.FromMilliseconds(25);

    /// <summary>The largest batch, in pages.</summary>
    public const int MaxPagesPerBatch = 64;

    /// <summary>Searches the document incrementally.</summary>
    /// <param name="handle">The document.</param>
    /// <param name="query">The query.</param>
    /// <param name="options">The options (<see cref="PdfSearchOptions.PageIndices"/> restricts and orders the pages; <see cref="PdfSearchOptions.MaxHits"/> caps the total).</param>
    /// <param name="initialPagesPerBatch">The size of the first batch (1–<see cref="MaxPagesPerBatch"/>).</param>
    /// <param name="ct">Cancels the search between (and inside) batches.</param>
    /// <returns>The steps, the last one with <see cref="PdfSearchProgress.IsComplete"/>.</returns>
    public static async IAsyncEnumerable<PdfSearchProgress> SearchIncrementallyAsync(
        this IPdfDocumentHandle handle,
        string query,
        PdfSearchOptions? options = null,
        int initialPagesPerBatch = 4,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(handle);
        ArgumentNullException.ThrowIfNull(query);
        options ??= PdfSearchOptions.Default;
        var count = handle.PageCount;
        var pages = options.PageIndices is { } subset
            ? subset.Where(p => (uint)p < (uint)count).Distinct().ToArray()
            : Enumerable.Range(0, count).ToArray();
        if (pages.Length == 0 || string.IsNullOrWhiteSpace(query) || options.MaxHits <= 0)
        {
            yield return new PdfSearchProgress([], pages.Length, pages.Length, false);
            yield break;
        }

        var batch = Math.Clamp(initialPagesPerBatch, 1, MaxPagesPerBatch);
        var remaining = options.MaxHits;
        var next = 0;
        while (next < pages.Length)
        {
            ct.ThrowIfCancellationRequested();
            var take = Math.Min(batch, pages.Length - next);
            var slice = new ArraySegment<int>(pages, next, take).ToArray();
            var started = Stopwatch.GetTimestamp();
            var hits = await handle.SearchAsync(query, options with { PageIndices = slice, MaxHits = remaining }, ct).ConfigureAwait(false);
            var elapsed = Stopwatch.GetElapsedTime(started);
            next += take;
            remaining -= hits.Count;
            var full = remaining <= 0;
            yield return new PdfSearchProgress(hits, next, pages.Length, full);
            if (full)
            {
                yield break;
            }

            // Aim at TargetBatchDuration per call: grow quickly on fast pages, shrink on heavy ones.
            if (elapsed < TargetBatchDuration / 2)
            {
                batch = Math.Min(MaxPagesPerBatch, batch * 2);
            }
            else if (elapsed > TargetBatchDuration * 2)
            {
                batch = Math.Max(1, batch / 2);
            }
        }
    }
}
