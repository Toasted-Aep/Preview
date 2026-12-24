using System.Collections.ObjectModel;
using System.Collections.Specialized;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Pdf;

/// <summary>
/// Rules of the Search Results sidebar that decide when a search runs again and what a re-run keeps (review findings
/// SAFE-1/SPEC-1 reload, SAFE-3/SPEC-2 page edits, SAFE-4 staged redactions).
/// </summary>
public sealed class PdfSearchSessionTests
{
    private static readonly PdfPageGeometry Letter = new(new RectD(0, 0, 612, 792), null, 0);

    private static PdfSearchHit Hit(int page, int charIndex = 0, string excerpt = "", RectD? quad = null, PdfSearchHitSource source = PdfSearchHitSource.Text)
        => new(page, charIndex, 4, [quad ?? new RectD(10, 10, 20, 10)], excerpt) { Source = source };

    private static PdfPageRef Page(int sourceIndex) => new(Guid.NewGuid(), sourceIndex, null, Letter, null);

    /// <summary>Records the change events of a page list as the App's search sees them.</summary>
    private static List<NotifyCollectionChangedEventArgs> Observe(ObservableCollection<PdfPageRef> pages)
    {
        var changes = new List<NotifyCollectionChangedEventArgs>();
        pages.CollectionChanged += (_, e) => changes.Add(e);
        return changes;
    }

    [Fact]
    public void Restart_KeepsADismissedListDismissed_TheOptionsAndTheSortOrder()
    {
        // Before the fix a re-run after a page edit was a new search whose list always showed (it popped back over Thumbnails).
        var search = new PdfSearchSession("invoice", matchCase: true, wholeWord: true, PdfSearchSortOrder.PageOrder) { ShowsResults = false };
        search.Results.Add([Hit(0), Hit(3)]);

        var rerun = search.Restart();

        Assert.False(rerun.ShowsResults);
        Assert.Equal("invoice", rerun.Query);
        Assert.True(rerun.MatchCase);
        Assert.True(rerun.WholeWord);
        Assert.Equal(PdfSearchSortOrder.PageOrder, rerun.Results.SortOrder);
        Assert.True(rerun.IsRunning);
        Assert.Empty(rerun.Results.Hits);
        Assert.True(new PdfSearchSession("q", false, false).ShowsResults); // a new query shows the list
    }

    [Fact]
    public void Restart_SelectsTheCurrentHitAgain_WhenTheRerunFindsItOnItsMovedPage()
    {
        var pages = new ObservableCollection<PdfPageRef>(new[] { Page(0), Page(1), Page(2), Page(3) });
        var search = new PdfSearchSession("lantern", false, false);
        search.Results.Add([Hit(1, 5), Hit(3, 40), Hit(3, 90)]);
        Assert.True(search.Select(1, pages[3].Id)); // "Page 4", second hit

        // The user drags page 4 to the front; the re-run finds the same text on page 1.
        pages.Move(3, 0);
        var rerun = search.Restart();
        rerun.Results.Add([Hit(0, 40), Hit(0, 90)]);
        var restored = rerun.RestoreAnchor(0, i => i < pages.Count ? pages[i].Id : null);

        Assert.Equal(0, restored);
        Assert.Equal(0, rerun.Results.CurrentHitIndex);
        Assert.Null(rerun.PendingAnchor);
        Assert.Equal(PdfSearchHitAnchor.Of(rerun.Results.Hits[0], pages[0].Id), rerun.CurrentAnchor);
    }

    [Fact]
    public void RestoreAnchor_DoesNothing_ForOtherHitsOrAfterTheUserChoseAnotherHit()
    {
        var pages = new ObservableCollection<PdfPageRef>(new[] { Page(0), Page(1) });
        var search = new PdfSearchSession("q", false, false);
        search.Results.Add([Hit(1, 7)]);
        search.Select(0, pages[1].Id);

        var rerun = search.Restart();
        rerun.Results.Add([Hit(0, 7), Hit(1, 8)]); // same characters on another page, other characters on the same page
        Assert.Equal(-1, rerun.RestoreAnchor(0, i => pages[i].Id));
        Assert.NotNull(rerun.PendingAnchor);

        rerun.Select(1, pages[1].Id); // the user picks a row before the hit arrives
        rerun.Results.Add([Hit(1, 7)]);
        Assert.Equal(-1, rerun.RestoreAnchor(2, i => pages[i].Id));
        Assert.Equal(1, rerun.Results.CurrentHitIndex);

        // A re-run of a re-run still looks for the original hit; finishing stops looking.
        var again = search.Restart().Restart();
        Assert.Equal(search.CurrentAnchor, again.PendingAnchor);
        again.Finish();
        Assert.Null(again.PendingAnchor);
        Assert.False(again.IsRunning);
    }

    [Fact]
    public void StaleSearch_NeverMatchesItsQuery_SoRetypingItSearchesAgain()
    {
        // Before the fix, retyping the query after a reload changed nothing because the old search still "matched".
        var search = new PdfSearchSession("SSN", false, false);
        Assert.True(search.Matches("SSN", false, false));
        Assert.False(search.Matches("SSN", true, false));
        Assert.False(search.Matches("ssn", false, false));

        search.MarkStale();

        Assert.True(search.IsStale);
        Assert.False(search.Matches("SSN", false, false));
        Assert.False(search.Restart().IsStale);
    }

    [Fact]
    public void RotatingOrCroppingAPage_DoesNotInvalidateHits_InsertDeleteMoveAndSwapDo()
    {
        var pages = new ObservableCollection<PdfPageRef>(new[] { Page(0), Page(1), Page(2) });
        var changes = Observe(pages);

        pages[1] = pages[1] with { Geometry = pages[1].Geometry.RotatedBy(1) }; // Rotate (PdfRotatePagesCommand)
        pages[2] = pages[2] with { Geometry = pages[2].Geometry.WithCropBox(new RectD(50, 50, 300, 300)) }; // Crop
        pages[0] = pages[0] with { Label = "i" };
        Assert.All(changes, c => Assert.False(PdfSearchSession.InvalidatesHits(c)));
        changes.Clear();

        pages.Move(2, 0);
        pages.RemoveAt(1);
        pages.Insert(0, Page(9));
        pages[0] = Page(4); // another page in the same slot
        pages[1] = pages[1] with { SourcePageIndex = 7 };
        pages.Clear();
        Assert.Equal(6, changes.Count);
        Assert.All(changes, c => Assert.True(PdfSearchSession.InvalidatesHits(c)));
    }

    [Fact]
    public void Redaction_DropsHitsUnderStagedBoxes_AndHidesTheContextOfOtherHitsOnThosePages()
    {
        var box = new RectD(100, 400, 120, 14);
        IReadOnlyList<RectD> Boxes(int page) => page == 2 ? [box] : [];
        var under = Hit(2, 10, "…Account 0042-7781 closed…", new RectD(150, 402, 30, 10)) with { ExcerptMatchStart = 9, ExcerptMatchLength = 4 };
        var elsewhere = Hit(2, 80, "…for 0042 see Account 0042-7781…", new RectD(100, 600, 30, 10)) with { ExcerptMatchStart = 5, ExcerptMatchLength = 4 };
        var otherPage = Hit(0, 3, "…order 0042 shipped…", new RectD(150, 402, 30, 10)) with { ExcerptMatchStart = 7, ExcerptMatchLength = 4 };

        var shown = PdfSearchRedaction.Apply([otherPage, under, elsewhere], Boxes, "0042");

        Assert.Equal(2, shown.Count);
        Assert.Same(otherPage, shown[0]);
        Assert.Equal("…0042…", shown[1].Excerpt);
        Assert.Equal(new PdfSearchSnippet("…", "0042", "…"), PdfSearchSnippet.From(shown[1], "0042"));
        Assert.DoesNotContain(shown, h => h.Excerpt.Contains("7781", StringComparison.Ordinal));
        Assert.Equal(elsewhere.Quads, shown[1].Quads);
    }

    [Fact]
    public void Redaction_WithoutBoxes_ReturnsTheSameList_AndAnUnlocatedMatchShowsNoText()
    {
        IReadOnlyList<PdfSearchHit> hits = [Hit(0, 1, "a b c"), Hit(1, 2, "d e f")];
        Assert.Same(hits, PdfSearchRedaction.Apply(hits, _ => [], "b"));

        var hidden = PdfSearchRedaction.WithoutContext(Hit(0, 1, "no match here"), "zz");
        Assert.Equal("…", hidden.Excerpt);
        Assert.False(PdfSearchRedaction.IsUnderBox(Hit(0, quad: new RectD(0, 0, 10, 10)), [new RectD(10, 0, 5, 5)])); // touching only
        Assert.True(PdfSearchRedaction.IsUnderBox(Hit(0, quad: new RectD(0, 0, 10, 10)), [new RectD(9, -1, 5, 5)]));
    }
}
