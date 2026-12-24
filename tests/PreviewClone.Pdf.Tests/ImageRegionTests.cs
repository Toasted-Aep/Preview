using PreviewClone.Core.Color;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

public sealed class ImageRegionTests(PdfFixture fixture)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task GetImageRegions_FindsTopLevelNestedAndRotatedImages_WithPageSpaceQuads()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.ImagesPage()));

        var regions = await handle.GetImageRegionsAsync(0, Ct);

        Assert.Equal(3, regions.Count);
        Assert.All(regions, r => Assert.Equal(0, r.PageIndex));
        AssertQuad(regions[0].Quad, (50, 500), (250, 500), (250, 650), (50, 650));
        AssertQuad(regions[1].Quad, (310, 120), (430, 120), (430, 280), (310, 280)); // form (300,100) ∘ image cm (10,20)
        AssertQuad(regions[2].Quad, (400, 400), (486.6025, 450), (456.6025, 501.9615), (370, 451.9615));
        Assert.True(regions[2].Bounds.IsNear(RectD.FromLTRB(370, 400, 486.6025, 501.9615), 0.01), regions[2].Bounds.ToString());
    }

    [Fact]
    public async Task GetImageRegions_ClassifiesPhotoAsContinuousTone_AndScanAsBilevel()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.ImagesPage()));

        var regions = await handle.GetImageRegionsAsync(0, Ct);

        Assert.Equal(ImageContentClass.ContinuousTone, regions[0].Class);
        Assert.True(regions[0].IsPhoto);
        Assert.Equal(ImageContentClass.Bilevel, regions[1].Class);
        Assert.Equal(ImageContentClass.ContinuousTone, regions[2].Class);
    }

    [Fact]
    public async Task GetImageRegions_IsCachedPerRevision_AndRecomputedAfterAnEdit()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.ImagesPage()));

        var first = await handle.GetImageRegionsAsync(0, Ct);
        var second = await handle.GetImageRegionsAsync(0, Ct);
        await RedactionTestHelpers.RedactAsync(handle, (0, new RectD(40, 490, 220, 170))); // removes the top-level photo
        var third = await handle.GetImageRegionsAsync(0, Ct);

        Assert.Same(first, second);
        Assert.NotSame(first, third);
        Assert.Equal(2, third.Count);
    }

    [Fact]
    public async Task GetImageRegions_PageWithoutImages_IsEmpty()
    {
        var handle = fixture.Handle(await fixture.OpenAsync(RedactionPdfs.TextPage()));

        Assert.Empty(await handle.GetImageRegionsAsync(0, Ct));
    }

    private static void AssertQuad(IReadOnlyList<PointD> quad, params (double X, double Y)[] expected)
    {
        Assert.Equal(4, quad.Count);
        for (var i = 0; i < 4; i++)
        {
            Assert.True(Math.Abs(quad[i].X - expected[i].X) < 0.01 && Math.Abs(quad[i].Y - expected[i].Y) < 0.01, $"Corner {i} is {quad[i]}, expected {expected[i]}.");
        }
    }
}
