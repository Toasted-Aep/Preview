using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

public sealed class DxgiOutputLocatorTests
{
    // A secondary 1920x1080 monitor left of a 2560x1440 primary (negative desktop coordinates), and one above-right.
    private static readonly PixelRect Left = new(-1920, 0, 1920, 1080);
    private static readonly PixelRect Primary = new(0, 0, 2560, 1440);
    private static readonly PixelRect Upper = new(2560, -1200, 1920, 1200);

    [Theory]
    [InlineData(-1500, 100, 1200, 800, 0)] // Entirely on the left (negative coordinates) monitor.
    [InlineData(-200, 100, 1200, 800, 1)] // Mostly on the primary.
    [InlineData(2400, -900, 1000, 700, 2)] // Mostly on the upper-right monitor.
    public void SelectBestOutputIndex_PicksTheMaximumIntersection(int x, int y, int width, int height, int expected)
    {
        var index = DxgiOutputLocator.SelectBestOutputIndex([Left, Primary, Upper], new PixelRect(x, y, width, height));

        Assert.Equal(expected, index);
    }

    [Fact]
    public void IntersectionArea_HandlesNegativeCoordinatesAndDisjointRects()
    {
        Assert.Equal(300L * 800, DxgiOutputLocator.IntersectionArea(Left, new PixelRect(-300, 100, 1200, 800)));
        Assert.Equal(900L * 800, DxgiOutputLocator.IntersectionArea(Primary, new PixelRect(-300, 100, 1200, 800)));
        Assert.Equal(0, DxgiOutputLocator.IntersectionArea(Left, Primary)); // Touching edges share no area.
        Assert.Equal(0, DxgiOutputLocator.IntersectionArea(Primary, new PixelRect(10, 10, 0, 50)));
    }

    [Fact]
    public void SelectBestOutputIndex_FallsBackToTheNearestOutputWithoutOverlap()
    {
        // Entirely off-screen below the left monitor: no intersection, the nearest output (by centre distance) wins.
        Assert.Equal(0, DxgiOutputLocator.SelectBestOutputIndex([Left, Primary, Upper], new PixelRect(-1700, 1600, 400, 300)));
        Assert.Equal(2, DxgiOutputLocator.SelectBestOutputIndex([Left, Primary, Upper], new PixelRect(5000, -1000, 200, 200)));
        Assert.Equal(-1, DxgiOutputLocator.SelectBestOutputIndex([], new PixelRect(0, 0, 10, 10)));
    }

    [Fact]
    public void SelectBestOutputIndex_BreaksEqualAreaTiesByTheWindowCentre()
    {
        // Two stacked monitors; a window split exactly in half, centre on the boundary row (which belongs to the lower one).
        var top = new PixelRect(0, 0, 1000, 1000);
        var bottom = new PixelRect(0, 1000, 1000, 1000);

        Assert.Equal(1, DxgiOutputLocator.SelectBestOutputIndex([top, bottom], new PixelRect(100, 900, 400, 200)));
    }

    [Fact]
    public void EnumerateOutputs_ReturnsDesktopOutputsWithoutThrowing()
    {
        var outputs = new DxgiOutputLocator().EnumerateOutputs();

        // Headless CI machines have no outputs; when present they must be well-formed.
        Assert.All(outputs, static o =>
        {
            Assert.True(o.DesktopBounds.Width > 0 && o.DesktopBounds.Height > 0);
            Assert.True(o.MaxHeadroom >= 1f);
        });
    }
}
