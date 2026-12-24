using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Coordinates;

public sealed class PdfPageLayoutEngineTests
{
    private static readonly PdfPageLayoutOptions Options = new() { Margin = 10, PageSpacing = 20, SpreadGap = 8 };

    private static readonly SizeD[] Pages = [new(600, 800), new(800, 600), new(600, 800), new(400, 400), new(600, 800)];

    [Fact]
    public void Continuous_StacksPagesCentredWithSpacing()
    {
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.ContinuousScroll, viewportWidth: 1000);

        Assert.Equal(new RectD(200, 10, 600, 800), layout.Slots[0]);
        Assert.Equal(new RectD(100, 830, 800, 600), layout.Slots[1]);
        Assert.Equal(new RectD(200, 1450, 600, 800), layout.Slots[2]);
        Assert.Equal(new RectD(300, 2270, 400, 400), layout.Slots[3]);
        Assert.Equal(new RectD(200, 2690, 600, 800), layout.Slots[4]);
        Assert.Equal(new SizeD(1000, 3500), layout.ContentSize);
        Assert.Equal([0, 1, 2, 3, 4], layout.VisiblePageIndices);
    }

    [Fact]
    public void Continuous_ContentIsAtLeastWidestPagePlusMargins()
    {
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.ContinuousScroll, viewportWidth: 300);

        Assert.Equal(820, layout.ContentSize.Width);
        Assert.Equal(10, layout.Slots[1].X);
    }

    [Fact]
    public void Continuous_HitTestAndVisibleRange()
    {
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.ContinuousScroll, 1000);

        Assert.Equal(1, layout.HitTest(new PointD(500, 900)));
        Assert.Null(layout.HitTest(new PointD(500, 820)));
        Assert.Null(layout.HitTest(new PointD(50, 100)));
        Assert.Equal([1, 2], layout.GetPagesInViewRect(new RectD(0, 1000, 1000, 600)));
        Assert.Equal(820, layout.GetScrollOffsetForPage(1));
        Assert.Equal(0, layout.GetScrollOffsetForPage(0));
        Assert.Equal(2, layout.GetPageAtVerticalOffset(1440));
        Assert.Equal(4, layout.GetPageAtVerticalOffset(99999));
    }

    [Fact]
    public void SinglePage_ShowsOnlyCurrentPage()
    {
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.SinglePage, 1000, currentPageIndex: 1);

        Assert.Equal([1], layout.VisiblePageIndices);
        Assert.Equal(new RectD(100, 10, 800, 600), layout.Slots[1]);
        Assert.Equal(new SizeD(1000, 620), layout.ContentSize);
        Assert.Equal(1, layout.HitTest(new PointD(500, 300)));
        Assert.Null(layout.HitTest(new PointD(250, 700)));
        Assert.Equal(0, layout.GetScrollOffsetForPage(3));
        Assert.Equal(5, layout.SpreadCount);
    }

    [Fact]
    public void TwoPages_PairsPagesAroundCentreLine()
    {
        // The spread (600 + 8 + 600 + margins = 1228 wide at most) fits a 2000-DIP viewport, so the centre line is the
        // viewport centre (x = 1000): the left page ends 4 DIPs before it and the right page starts 4 DIPs after it.
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.TwoPages, 2000, currentPageIndex: 3);

        Assert.Equal(3, layout.SpreadCount);
        Assert.Equal([2, 3], layout.VisiblePageIndices);
        Assert.Equal(1, layout.CurrentSpreadIndex);
        Assert.Equal(new RectD(1000 - 4 - 600, 10, 600, 800), layout.Slots[2]);
        Assert.Equal(new RectD(1004, 10 + 200, 400, 400), layout.Slots[3]);
        Assert.Equal(new SizeD(2000, 820), layout.ContentSize);
        Assert.Equal([0, 1], layout.GetSpreadPages(0));
        Assert.Equal([4], layout.GetSpreadPages(2));
        Assert.Equal(2, layout.GetSpreadIndexOfPage(4));
        Assert.Equal(0, layout.GetSpreadIndexOfPage(1));
    }

    [Fact]
    public void TwoPages_SpreadWiderThanViewportGrowsContentAndKeepsPagesInside()
    {
        // Half-spread width = max(600, 400) + 4 = 604, so the content is 2 * 604 + 2 * 10 = 1228 wide and the centre line
        // moves to 614: no page may start left of the margin (it would be unreachable by scrolling).
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.TwoPages, 1000, currentPageIndex: 3);

        Assert.Equal(new SizeD(1228, 820), layout.ContentSize);
        Assert.Equal(new RectD(614 - 4 - 600, 10, 600, 800), layout.Slots[2]);
        Assert.Equal(new RectD(618, 210, 400, 400), layout.Slots[3]);
        Assert.Equal(10, layout.Slots[2].X);
    }

    [Fact]
    public void TwoPages_LastOddPageSitsLeftOfCentreAndHitTestsOnlyCurrentSpread()
    {
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.TwoPages, 2000, currentPageIndex: 4);

        Assert.Equal(2, layout.CurrentSpreadIndex);
        Assert.Equal([4], layout.VisiblePageIndices);
        Assert.Equal(new RectD(396, 10, 600, 800), layout.Slots[4]);
        Assert.Equal(4, layout.HitTest(new PointD(500, 400)));
        Assert.Null(layout.HitTest(new PointD(1100, 400)));
        Assert.Equal(4, layout.GetPageAtVerticalOffset(0));
    }

    [Fact]
    public void TwoPages_CoverAloneStartsOnTheRight()
    {
        var options = Options with { TwoPagesCoverAlone = true };
        var layout = new PdfPageLayoutEngine(options).Compute(Pages, PdfLayoutMode.TwoPages, 2000, currentPageIndex: 0);

        Assert.Equal([0], layout.GetSpreadPages(0));
        Assert.Equal([1, 2], layout.GetSpreadPages(1));
        Assert.Equal([3, 4], layout.GetSpreadPages(2));
        Assert.Equal(1004, layout.Slots[0].X);
    }

    [Fact]
    public void DipsPerPoint_ScalesPageSizes()
    {
        var layout = new PdfPageLayoutEngine(new PdfPageLayoutOptions { Margin = 0, DipsPerPoint = 96.0 / 72.0 })
            .Compute([new SizeD(72, 144)], PdfLayoutMode.ContinuousScroll, 0);

        Assert.Equal(new SizeD(96, 192), layout.Slots[0].Size);
    }

    [Fact]
    public void EmptyDocument_ProducesEmptyLayout()
    {
        var layout = new PdfPageLayoutEngine().Compute([], PdfLayoutMode.TwoPages, 500);

        Assert.Empty(layout.Slots);
        Assert.Empty(layout.VisiblePageIndices);
        Assert.Equal(-1, layout.GetPageAtVerticalOffset(0));
    }

    [Fact]
    public void CurrentPageIsClamped()
    {
        var layout = new PdfPageLayoutEngine(Options).Compute(Pages, PdfLayoutMode.SinglePage, 1000, currentPageIndex: 99);

        Assert.Equal([4], layout.VisiblePageIndices);
    }

    [Fact]
    public void InvalidOptions_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfPageLayoutEngine(new PdfPageLayoutOptions { Margin = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PdfPageLayoutEngine(new PdfPageLayoutOptions { DipsPerPoint = 0 }));
    }
}
