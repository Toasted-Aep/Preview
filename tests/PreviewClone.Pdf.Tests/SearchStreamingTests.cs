using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

/// <summary>
/// Live search on long documents: hits carry the match position inside their excerpt (bold in the sidebar), the incremental
/// search finds exactly what a one-shot search finds, lets page rendering run between batches, and stops when cancelled.
/// </summary>
public sealed class SearchStreamingTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SearchHits_CarryTheMatchPositionInsideTheExcerpt()
    {
        var document = await fixture.OpenAsync(LargePdfBuilder.Build(40));
        var handle = fixture.Handle(document);

        var hits = await handle.SearchAsync("QUANTUM", PdfSearchOptions.Default, Ct);

        Assert.Equal(Enumerable.Range(0, 40).Sum(LargePdfBuilder.QuantumCount), hits.Count);
        Assert.All(hits, hit =>
        {
            Assert.Equal(PdfSearchHitSource.Text, hit.Source);
            Assert.Equal(7, hit.ExcerptMatchLength);
            Assert.Equal("quantum", hit.Excerpt.Substring(hit.ExcerptMatchStart, hit.ExcerptMatchLength));
            var snippet = PdfSearchSnippet.From(hit, "QUANTUM");
            Assert.Equal("quantum", snippet.Match);
            Assert.False(string.IsNullOrWhiteSpace(snippet.Before + snippet.After));
        });

        var first = await handle.SearchAsync("page-marker-0", PdfSearchOptions.Default, Ct);
        Assert.Equal(0, Assert.Single(first).ExcerptMatchStart); // at the very start of the page: no leading ellipsis
    }

    [Fact]
    public async Task IncrementalSearch_FindsTheSameHitsAsOneShotSearch_InPageOrder()
    {
        const int pages = 300;
        var document = await fixture.OpenAsync(LargePdfBuilder.Build(pages));
        var handle = fixture.Handle(document);

        var oneShot = await handle.SearchAsync("quantum", new PdfSearchOptions(MaxHits: 100_000), Ct);
        var streamed = new List<PdfSearchHit>();
        var steps = 0;
        await foreach (var step in handle.SearchIncrementallyAsync("quantum", new PdfSearchOptions(MaxHits: 100_000), ct: Ct))
        {
            streamed.AddRange(step.Hits);
            steps++;
        }

        Assert.True(steps > 1);
        Assert.Equal(Enumerable.Range(0, pages).Sum(LargePdfBuilder.QuantumCount), streamed.Count);
        Assert.Equal(oneShot.Select(h => (h.PageIndex, h.CharIndex)), streamed.Select(h => (h.PageIndex, h.CharIndex)));
    }

    [Fact]
    public async Task IncrementalSearch_LetsRenderingRunBetweenBatches()
    {
        var document = await fixture.OpenAsync(LargePdfBuilder.Build(400));
        var handle = fixture.Handle(document);
        Task<PreviewClone.Core.Documents.ImageFrameBuffer>? render = null;
        var renderDoneBeforeSecondBatch = false;
        var step = 0;

        await foreach (var progress in handle.SearchIncrementallyAsync("quantum", ct: Ct))
        {
            step++;
            if (step == 1)
            {
                Assert.False(progress.IsComplete);
                render = handle.RenderAsync(PdfRenderRequest.ForDisplay(350, 1.0), Ct);
            }
            else if (step == 2)
            {
                renderDoneBeforeSecondBatch = render!.IsCompleted;
            }
        }

        Assert.True(renderDoneBeforeSecondBatch, "The page render queued after the first batch must not wait for the whole search.");
        Assert.True((await render!).Width > 0);
    }

    [Fact]
    public async Task IncrementalSearch_StopsWhenTheQueryChanges()
    {
        var document = await fixture.OpenAsync(LargePdfBuilder.Build(200));
        var handle = fixture.Handle(document);
        using var cts = new CancellationTokenSource();
        var searched = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var progress in handle.SearchIncrementallyAsync("lorem", initialPagesPerBatch: 1, ct: cts.Token))
            {
                searched = progress.PagesSearched;
                cts.Cancel(); // the user typed another character
            }
        });

        Assert.Equal(1, searched);
    }
}
