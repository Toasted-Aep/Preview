using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using static PreviewClone.Core.Tests.TestSupport;

namespace PreviewClone.Core.Tests.Coordinates;

public sealed class PdfCoordinateMapperTests
{
    private static readonly RectD LetterMediaBox = new(0, 0, 612, 792);

    // Effective box x ∈ [100, 400], y ∈ [200, 600] (300 × 400 pt).
    private static readonly RectD CropBox = new(100, 200, 300, 400);

    private static PdfCoordinateMapper IdentityMapper(PdfPageGeometry page)
        => new(page, new RectD(PointD.Zero, page.DisplaySizePoints), new ViewportTransform());

    [Fact]
    public void Geometry_EffectiveBox_IsCropIntersectMedia()
    {
        Assert.Equal(LetterMediaBox, new PdfPageGeometry(LetterMediaBox, null, PageRotation.None).EffectiveBox);
        Assert.Equal(CropBox, new PdfPageGeometry(LetterMediaBox, CropBox, PageRotation.None).EffectiveBox);
        Assert.Equal(new RectD(500, 700, 112, 92), new PdfPageGeometry(LetterMediaBox, new RectD(500, 700, 300, 300), PageRotation.None).EffectiveBox);
    }

    [Fact]
    public void Geometry_DisjointCropBox_FallsBackToMediaBox()
    {
        Assert.Equal(LetterMediaBox, new PdfPageGeometry(LetterMediaBox, new RectD(1000, 1000, 10, 10), PageRotation.None).EffectiveBox);
    }

    [Theory]
    [InlineData(PageRotation.None, 300, 400)]
    [InlineData(PageRotation.Rotate90, 400, 300)]
    [InlineData(PageRotation.Rotate180, 300, 400)]
    [InlineData(PageRotation.Rotate270, 400, 300)]
    public void Geometry_DisplaySize_SwapsFor90And270(PageRotation rotation, double width, double height)
    {
        Assert.Equal(new SizeD(width, height), new PdfPageGeometry(LetterMediaBox, CropBox, rotation).DisplaySizePoints);
    }

    // Corners of the effective box in user space (bottom-left origin): TL = (left, top), TR, BL, BR.
    // Expected screen positions for a 1 DIP/pt slot at the origin with an identity viewport.
    [Theory]
    [InlineData(PageRotation.None, 0, 0, 300, 0, 0, 400, 300, 400)]
    [InlineData(PageRotation.Rotate90, 400, 0, 400, 300, 0, 0, 0, 300)]
    [InlineData(PageRotation.Rotate180, 300, 400, 0, 400, 300, 0, 0, 0)]
    [InlineData(PageRotation.Rotate270, 0, 300, 0, 0, 400, 300, 400, 0)]
    public void CropBoxCorners_MapToKnownScreenPositions(
        PageRotation rotation, double tlx, double tly, double trx, double try_, double blx, double bly, double brx, double bry)
    {
        var mapper = IdentityMapper(new PdfPageGeometry(LetterMediaBox, CropBox, rotation));

        Near(new PointD(tlx, tly), mapper.ToScreen(new PointD(100, 600)));
        Near(new PointD(trx, try_), mapper.ToScreen(new PointD(400, 600)));
        Near(new PointD(blx, bly), mapper.ToScreen(new PointD(100, 200)));
        Near(new PointD(brx, bry), mapper.ToScreen(new PointD(400, 200)));
    }

    [Theory]
    [InlineData(PageRotation.None, 0, 0, 612, 0, 0, 792, 612, 792)]
    [InlineData(PageRotation.Rotate90, 792, 0, 792, 612, 0, 0, 0, 612)]
    [InlineData(PageRotation.Rotate180, 612, 792, 0, 792, 612, 0, 0, 0)]
    [InlineData(PageRotation.Rotate270, 0, 612, 0, 0, 792, 612, 792, 0)]
    public void MediaBoxCorners_WithoutCropBox_MapToKnownScreenPositions(
        PageRotation rotation, double tlx, double tly, double trx, double try_, double blx, double bly, double brx, double bry)
    {
        var mapper = IdentityMapper(new PdfPageGeometry(LetterMediaBox, null, rotation));

        Near(new PointD(tlx, tly), mapper.ToScreen(new PointD(0, 792)));
        Near(new PointD(trx, try_), mapper.ToScreen(new PointD(612, 792)));
        Near(new PointD(blx, bly), mapper.ToScreen(new PointD(0, 0)));
        Near(new PointD(brx, bry), mapper.ToScreen(new PointD(612, 0)));
    }

    [Fact]
    public void MediaBoxWithNonZeroOrigin_IsOffsetCorrectly()
    {
        var mapper = IdentityMapper(new PdfPageGeometry(new RectD(-50, 30, 200, 100), null, PageRotation.None));

        Near(new PointD(0, 0), mapper.ToScreen(new PointD(-50, 130)));
        Near(new PointD(200, 100), mapper.ToScreen(new PointD(150, 30)));
    }

    [Fact]
    public void ViewportZoomPanAndRasterizationScale_AreAppliedAfterTheSlot()
    {
        var viewport = new ViewportTransform { Zoom = 2, Pan = new PointD(10, 20), RasterizationScale = 1.5 };
        var page = new PdfPageGeometry(LetterMediaBox, null, PageRotation.None);
        var mapper = new PdfCoordinateMapper(page, new RectD(16, 16, 612, 792), viewport);

        // User (0, 792) → view (16, 16) → ×2 (32, 32) → +pan (42, 52) → ×1.5 (63, 78).
        Near(new PointD(63, 78), mapper.ToScreen(new PointD(0, 792)));
        Near(new PointD((((16 + 612) * 2) + 10) * 1.5, (((16 + 792) * 2) + 20) * 1.5), mapper.ToScreen(new PointD(612, 0)));
        Near(3.0, mapper.ScreenPixelsPerPoint);
    }

    [Fact]
    public void SlotScaling_MapsDisplaySizeIntoSlot()
    {
        var page = new PdfPageGeometry(LetterMediaBox, CropBox, PageRotation.Rotate90);
        var mapper = new PdfCoordinateMapper(page, new RectD(10, 20, 800, 600), new ViewportTransform());

        Near(new PointD(810, 20), mapper.ToScreen(new PointD(100, 600)));
        Near(new RectD(10, 20, 800, 600), mapper.ToScreen(CropBox));
        Near(2.0, mapper.ScreenPixelsPerPoint);
    }

    [Theory]
    [InlineData(PageRotation.None, false)]
    [InlineData(PageRotation.Rotate90, false)]
    [InlineData(PageRotation.Rotate180, true)]
    [InlineData(PageRotation.Rotate270, true)]
    public void ScreenToDocumentToScreen_RoundTrips(PageRotation rotation, bool withCrop)
    {
        var viewport = new ViewportTransform
        {
            Zoom = 1.75,
            Pan = new PointD(-33, 41),
            RasterizationScale = 1.25,
            CanvasRotationDegrees = 30,
            RotationCenter = new PointD(300, 400),
        };
        var page = new PdfPageGeometry(LetterMediaBox, withCrop ? CropBox : null, rotation);
        var mapper = new PdfCoordinateMapper(page, new RectD(new PointD(16, 16), page.DisplaySizePoints), viewport);

        foreach (var screen in new[] { new PointD(0, 0), new PointD(123.5, 456.25), new PointD(-80, 900), new PointD(1000, 3) })
        {
            Near(screen, mapper.ToScreen(mapper.ToDocument(screen)), 1e-9);
        }

        foreach (var doc in new[] { new PointD(100, 200), new PointD(399, 599), new PointD(250.5, 333.3) })
        {
            Near(doc, mapper.ToDocument(mapper.ToScreen(doc)), 1e-9);
        }
    }

    [Fact]
    public void ToDocument_ReturnsUserSpaceForScreenCorner()
    {
        var mapper = IdentityMapper(new PdfPageGeometry(LetterMediaBox, CropBox, PageRotation.Rotate90));

        Near(new PointD(100, 200), mapper.ToDocument(new PointD(0, 0)));
        Near(new PointD(400, 600), mapper.ToDocument(new PointD(400, 300)));
        Near(CropBox, mapper.ToDocument(new RectD(0, 0, 400, 300)));
    }

    [Fact]
    public void MapperReflectsLiveViewportChanges()
    {
        var viewport = new ViewportTransform();
        var mapper = IdentityMapper(new PdfPageGeometry(LetterMediaBox, null, PageRotation.None)) is var m
            ? new PdfCoordinateMapper(m.Page, m.PageSlotInView, viewport)
            : null!;

        Near(new PointD(0, 0), mapper.ToScreen(new PointD(0, 792)));
        viewport.Pan = new PointD(5, 7);
        Near(new PointD(5, 7), mapper.ToScreen(new PointD(0, 792)));
    }

    [Fact]
    public void HitTest_DetectsPointsOnTheVisiblePage()
    {
        var mapper = IdentityMapper(new PdfPageGeometry(LetterMediaBox, CropBox, PageRotation.None));

        Assert.True(mapper.HitTest(new PointD(150, 200)));
        Assert.False(mapper.HitTest(new PointD(301, 10)));
        Assert.Equal(CoordinateSpaceKind.PdfPagePoints, mapper.Space);
    }

    [Fact]
    public void Constructor_RejectsEmptySlot()
    {
        var page = PdfPageGeometry.Letter;
        Assert.Throws<ArgumentException>(() => new PdfCoordinateMapper(page, new RectD(0, 0, 0, 10), new ViewportTransform()));
    }

    [Fact]
    public void Geometry_RotatedByAndWithCropBox()
    {
        var page = PdfPageGeometry.Letter.RotatedBy(-1).WithCropBox(CropBox);

        Assert.Equal(PageRotation.Rotate270, page.Rotation);
        Assert.Equal(CropBox, page.EffectiveBox);
        Assert.Null(page.WithCropBox(null).CropBox);
        Near(new PointD(100, 600), page.DisplayToPage.Transform(page.PageToDisplay.Transform(new PointD(100, 600))));
    }
}
