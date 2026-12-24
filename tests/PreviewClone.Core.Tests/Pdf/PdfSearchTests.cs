using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Pdf;

/// <summary>Search Results sidebar logic: ranking, page order, streaming insertions, stepping, snippets and incremental search.</summary>
public sealed class PdfSearchTests
{
    private static PdfSearchHit Hit(int page, int charIndex = 0, string excerpt = "", PdfSearchHitSource source = PdfSearchHitSource.Text)
        => new(page, charIndex, 3, [new RectD(10, 10, 20, 10)], excerpt) { Source = source };

    [Fact]
    public void SearchRank_PutsPagesWithMoreHitsFirst_TiesInDocumentOrder_HitsInFoundOrder()
    {
        var set = new PdfSearchResultSet("q", PdfSearchSortOrder.SearchRank);
        set.Add([Hit(0, 1), Hit(2, 1), Hit(2, 9), Hit(5, 4), Hit(7, 1), Hit(7, 2), Hit(7, 3)]);

        var pages = set.DisplayOrder.Select(i => (set.Hits[i].PageIndex, set.Hits[i].CharIndex)).ToArray();

        Assert.Equal([(7, 1), (7, 2), (7, 3), (2, 1), (2, 9), (0, 1), (5, 4)], pages);
        Assert.Equal(4, set.PageCount);
        Assert.Equal(3, set.HitCountOnPage(7));
    }

    [Fact]
    public void PageOrder_IsDocumentOrder_AndSwitchingKeepsTheCurrentHit()
    {
        var set = new PdfSearchResultSet("q", PdfSearchSortOrder.SearchRank);
        set.Add([Hit(3), Hit(1), Hit(3, 5), Hit(0)]);
        Assert.True(set.Select(1)); // the hit on page 1
        Assert.Equal(3, set.CurrentDisplayIndex); // rank: page 3 (2 hits), then 0, then 1

        Assert.True(set.SetSortOrder(PdfSearchSortOrder.PageOrder));

        Assert.Equal([0, 1, 3, 3], set.DisplayOrder.Select(i => set.Hits[i].PageIndex));
        Assert.Equal(1, set.CurrentHitIndex);
        Assert.Equal(1, set.CurrentDisplayIndex);
        Assert.False(set.SetSortOrder(PdfSearchSortOrder.PageOrder));
    }

    [Fact]
    public void StreamingInPageOrder_OnlyAppendsRows()
    {
        var set = new PdfSearchResultSet("q", PdfSearchSortOrder.PageOrder);
        var first = set.Add([Hit(0), Hit(1)]);
        var second = set.Add([Hit(4), Hit(4, 7)]);

        Assert.False(first.IsReset);
        Assert.Equal([new PdfSearchInsertion(0, 0), new PdfSearchInsertion(1, 1)], first.Insertions);
        Assert.False(second.IsReset);
        Assert.Equal([new PdfSearchInsertion(2, 2), new PdfSearchInsertion(3, 3)], second.Insertions);
        Assert.Same(PdfSearchResultChange.None, set.Add([]));
    }

    [Fact]
    public void StreamingInSearchRank_InsertsNewPagesAtTheirRank()
    {
        var set = new PdfSearchResultSet("q");
        set.Add([Hit(0), Hit(1), Hit(1, 4)]); // rows: 1,1,0
        var rows = set.DisplayOrder.ToList();

        var change = set.Add([Hit(6), Hit(6, 2), Hit(6, 3), Hit(8)]); // page 6 (3 hits) goes first, page 8 last

        Assert.False(change.IsReset);
        foreach (var insertion in change.Insertions)
        {
            rows.Insert(insertion.DisplayIndex, insertion.HitIndex);
        }

        Assert.Equal(set.DisplayOrder, rows);
        Assert.Equal([6, 6, 6, 1, 1, 0, 8], rows.Select(i => set.Hits[i].PageIndex));
    }

    [Fact]
    public void LateHitsThatReRankAnExistingPage_RequestAReset()
    {
        var set = new PdfSearchResultSet("q");
        set.Add([Hit(0), Hit(0, 2), Hit(3)]);

        // Live Text hits arrive after the native search: page 3 now has 3 hits and moves above page 0.
        var change = set.Add([Hit(3, 8, source: PdfSearchHitSource.LiveText), Hit(3, 9, source: PdfSearchHitSource.LiveText)]);

        Assert.True(change.IsReset);
        Assert.Equal([3, 3, 3, 0, 0], set.DisplayOrder.Select(i => set.Hits[i].PageIndex));
    }

    [Fact]
    public void Step_FollowsTheListOrderAndWraps()
    {
        var set = new PdfSearchResultSet("q");
        Assert.Equal(-1, set.Step(false));
        set.Add([Hit(0), Hit(2), Hit(2, 5)]); // rows: hit1 (p2), hit2 (p2), hit0 (p0)

        Assert.Equal(1, set.Step(false));
        Assert.Equal(2, set.Step(false));
        Assert.Equal(0, set.Step(false));
        Assert.Equal(1, set.Step(false)); // wrapped
        Assert.Equal(0, set.Step(true)); // wrapped backwards
        Assert.Equal(set.Hits[0], set.CurrentHit);

        var fresh = new PdfSearchResultSet("q");
        fresh.Add([Hit(0), Hit(1)]);
        Assert.Equal(1, fresh.Step(true)); // backwards without a current hit: last row
        Assert.False(fresh.Select(5));
        Assert.True(fresh.Select(-1));
        Assert.Equal(-1, fresh.CurrentDisplayIndex);
    }

    [Fact]
    public void FirstHitAtOrAfterPage_PrefersTheNearestFollowingPage()
    {
        var set = new PdfSearchResultSet("q");
        set.Add([Hit(1), Hit(4), Hit(9), Hit(9, 3)]);

        Assert.Equal(1, set.FirstHitAtOrAfterPage(3));
        Assert.Equal(2, set.FirstHitAtOrAfterPage(9));
        Assert.Equal(set.DisplayOrder[0], set.FirstHitAtOrAfterPage(10)); // nothing after: first row
        Assert.Equal(-1, new PdfSearchResultSet("q").FirstHitAtOrAfterPage(0));
    }

    [Fact]
    public void Snippet_UsesTheEngineOffsets()
    {
        var hit = Hit(0, excerpt: "…before the Quantum leap after…") with { ExcerptMatchStart = 12, ExcerptMatchLength = 7 };

        var snippet = PdfSearchSnippet.From(hit, "ignored");

        Assert.Equal(new PdfSearchSnippet("…before the ", "Quantum", " leap after…"), snippet);
        Assert.Equal("…before the Quantum leap after…", snippet.Text);
    }

    [Fact]
    public void Snippet_FindsTheQueryWhenOffsetsAreMissing_WhitespaceAndCaseInsensitive()
    {
        var hit = Hit(0, excerpt: "scanned text with  Quick\nbrown fox inside");

        var snippet = PdfSearchSnippet.From(hit, "quick brown");

        Assert.Equal("scanned text with  ", snippet.Before);
        Assert.Equal("Quick brown", snippet.Match); // the line break is shown as a space
        Assert.Equal(" fox inside", snippet.After);
        Assert.Equal(new PdfSearchSnippet("scanned text with  Quick brown fox inside", string.Empty, string.Empty), PdfSearchSnippet.From(hit, "QUICK", matchCase: true));
        Assert.Equal(string.Empty, PdfSearchSnippet.From(hit, "absent").Match);
        Assert.Equal(string.Empty, PdfSearchSnippet.From(hit with { ExcerptMatchStart = 90, ExcerptMatchLength = 4 }, null).Match);
    }

    [Fact]
    public void Snippet_TryFind_RequiresWhitespaceBetweenQueryWords()
    {
        Assert.True(PdfSearchSnippet.TryFind("a red  car", "red car", false, out var start, out var length));
        Assert.Equal((2, 8), (start, length));
        Assert.False(PdfSearchSnippet.TryFind("a redcar", "red car", false, out _, out _));
        Assert.False(PdfSearchSnippet.TryFind("text", "   ", false, out _, out _));
        Assert.True(PdfSearchSnippet.TryFind("red red car", "red car", false, out start, out _));
        Assert.Equal(4, start);
    }

    [Fact]
    public void AccessibleName_NamesThePageAndMarksLiveText()
    {
        var snippet = new PdfSearchSnippet("…a ", "match", " here…");

        Assert.Equal("Page 4: …a match here…", PdfSearchSnippet.AccessibleName("4", snippet, PdfSearchHitSource.Text));
        Assert.Equal("Page iv: …a match here… (Live Text)", PdfSearchSnippet.AccessibleName("iv", snippet, PdfSearchHitSource.LiveText));
    }

    [Fact]
    public async Task IncrementalSearch_StreamsBatchesInPageOrder_AndHonoursMaxHits()
    {
        var handle = new FakeSearchHandle(pageCount: 40, hitsPerPage: page => page % 3 == 0 ? 2 : 0);

        var steps = new List<PdfSearchProgress>();
        await foreach (var step in handle.SearchIncrementallyAsync("q", new PdfSearchOptions(MaxHits: 1000), initialPagesPerBatch: 3, ct: TestContext.Current.CancellationToken))
        {
            steps.Add(step);
        }

        Assert.True(steps.Count > 1);
        Assert.True(steps[^1].IsComplete);
        Assert.Equal(40, steps[^1].PagesSearched);
        var hits = steps.SelectMany(s => s.Hits).ToList();
        Assert.Equal(Enumerable.Range(0, 40).Where(p => p % 3 == 0).SelectMany(p => new[] { p, p }), hits.Select(h => h.PageIndex));
        Assert.All(handle.Calls, c => Assert.True(c.Count is >= 1 and <= PdfIncrementalSearch.MaxPagesPerBatch));
        Assert.Equal(Enumerable.Range(0, 40), handle.Calls.SelectMany(c => c));

        var capped = new List<PdfSearchHit>();
        var last = default(PdfSearchProgress);
        await foreach (var step in handle.SearchIncrementallyAsync("q", new PdfSearchOptions(MaxHits: 5), ct: TestContext.Current.CancellationToken))
        {
            capped.AddRange(step.Hits);
            last = step;
        }

        Assert.Equal(5, capped.Count);
        Assert.True(last!.ReachedMaxHits);
        Assert.True(last.IsComplete);
    }

    [Fact]
    public async Task IncrementalSearch_StopsWhenCancelled_AndHandlesEmptyQueries()
    {
        var handle = new FakeSearchHandle(pageCount: 30, hitsPerPage: _ => 1);
        using var cts = new CancellationTokenSource();
        var seen = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var step in handle.SearchIncrementallyAsync("q", null, initialPagesPerBatch: 1, ct: cts.Token))
            {
                seen += step.Hits.Count;
                cts.Cancel();
            }
        });

        Assert.Equal(1, seen);
        var empty = new List<PdfSearchProgress>();
        await foreach (var step in handle.SearchIncrementallyAsync("  ", ct: TestContext.Current.CancellationToken))
        {
            empty.Add(step);
        }

        var only = Assert.Single(empty);
        Assert.True(only.IsComplete);
        Assert.Empty(only.Hits);
    }

    [Fact]
    public void PdfSearchHit_DefaultsAreUnknownOffsetsAndText()
    {
        var hit = new PdfSearchHit(1, 2, 3, [], "x");

        Assert.Equal(-1, hit.ExcerptMatchStart);
        Assert.Equal(0, hit.ExcerptMatchLength);
        Assert.Equal(PdfSearchHitSource.Text, hit.Source);
    }

    private sealed class FakeSearchHandle(int pageCount, Func<int, int> hitsPerPage) : IPdfDocumentHandle
    {
        public List<IReadOnlyList<int>> Calls { get; } = [];

        public int PageCount => pageCount;

        public Task<IReadOnlyList<PdfSearchHit>> SearchAsync(string query, PdfSearchOptions options, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            var pages = options.PageIndices ?? Enumerable.Range(0, pageCount).ToArray();
            Calls.Add(pages);
            var hits = pages.SelectMany(p => Enumerable.Range(0, hitsPerPage(p)).Select(k => Hit(p, k))).Take(options.MaxHits).ToList();
            return Task.FromResult<IReadOnlyList<PdfSearchHit>>(hits);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PdfPageGeometry> GetPageGeometryAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string?> GetPageLabelAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<ImageFrameBuffer> RenderAsync(PdfRenderRequest request, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfOutlineNode>> GetOutlineAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfLinkInfo>> GetLinksAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<PdfFormFieldInfo>> GetFormFieldsAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(int pageIndex, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<PdfSecurityInfo> GetSecurityAsync(CancellationToken ct = default) => throw new NotSupportedException();

        public Task<int> GetTextCharIndexAtAsync(int pageIndex, PointD point, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<RectD>> GetTextRectsAsync(int pageIndex, int start, int count, CancellationToken ct = default) => throw new NotSupportedException();
    }
}
