using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Redaction;
using PreviewClone.Pdf.Tests.TestSupport;

namespace PreviewClone.Pdf.Tests;

public sealed class RedactionGeometryTests(PdfFixture fixture)
{
    [Fact]
    public void SubtractFromFill_KeepsExactlyTheAreaOutsideTheHole()
    {
        var square = new Polyline([new(0, 0), new(100, 0), new(100, 100), new(0, 100)], true);
        var hole = new RectD(40, -10, 20, 50); // crosses the bottom edge

        var pieces = RedactionGeometry.SubtractFromFill([square], [hole]);

        var area = pieces.Sum(p => Math.Abs(RedactionGeometry.SignedArea(p)));
        Assert.Equal((100 * 100) - (20 * 40), area, 6);
        Assert.All(pieces, p => Assert.False(RedactionGeometry.Overlaps(hole, RectD.BoundingBox(p))));
    }

    [Fact]
    public void SubtractFromFill_PreservesHolesOfEvenOddShapes()
    {
        // A frame: outer square with an inner square subpath (even-odd hole), cut by a vertical strip.
        var outer = new Polyline([new(0, 0), new(100, 0), new(100, 100), new(0, 100)], true);
        var inner = new Polyline([new(25, 25), new(75, 25), new(75, 75), new(25, 75)], true);

        var pieces = RedactionGeometry.SubtractFromFill([outer, inner], [new RectD(45, -5, 10, 110)]);

        // Signed areas: outer pieces minus inner pieces (same orientation → even-odd difference).
        var outerArea = pieces.Where(p => RectD.BoundingBox(p).Width > 50 || RectD.BoundingBox(p).Left < 25 || RectD.BoundingBox(p).Right > 75).Sum(p => Math.Abs(RedactionGeometry.SignedArea(p)));
        var total = pieces.Sum(p => Math.Abs(RedactionGeometry.SignedArea(p)));
        Assert.Equal((100 * 100) - (10 * 100) + ((50 * 50) - (10 * 50)), total, 6);
        Assert.True(outerArea > 0);
    }

    [Fact]
    public void SubtractFromStroke_CutsTheLineAroundTheHole_AndKeepsUntouchedSubpathsClosed()
    {
        var line = new Polyline([new(0, 50), new(100, 50)], false);
        var ring = new Polyline([new(200, 0), new(210, 0), new(210, 10)], true);

        var pieces = RedactionGeometry.SubtractFromStroke([line, ring], [new RectD(40, 40, 20, 20)]);

        Assert.Equal(3, pieces.Count);
        Assert.Equal(new PointD(40, 50), pieces[0].Points[^1]);
        Assert.Equal(new PointD(60, 50), pieces[1].Points[0]);
        Assert.True(pieces[2].Closed);
    }

    [Fact]
    public void PixelIntersects_UsesThePixelFootprint()
    {
        // A redaction covering the right half of a 4x4 image's unit square.
        PointD[] polygon = [new(0.5, 0), new(1, 0), new(1, 1), new(0.5, 1)];

        Assert.False(RedactionGeometry.PixelIntersects(polygon, 1, 0, 4, 4));
        Assert.True(RedactionGeometry.PixelIntersects(polygon, 2, 0, 4, 4));
        Assert.True(RedactionGeometry.PixelIntersects(polygon, 3, 3, 4, 4));
    }

    [Fact]
    public void EveryM2PdfiumExport_IsBoundAndExistsInTheShippedLibrary()
    {
        fixture.RequirePdfium();
        string[] m2 =
        [
            "FPDFPage_GetObject", "FPDFPage_RemoveObject", "FPDFPage_InsertObjectAtIndex", "FPDFPageObj_GetType", "FPDFPageObj_GetMatrix",
            "FPDFPageObj_SetMatrix", "FPDFPageObj_GetBounds", "FPDFPageObj_GetRotatedBounds", "FPDFPageObj_HasTransparency", "FPDFPageObj_GetClipPath",
            "FPDFClipPath_CountPaths", "FPDFClipPath_CountPathSegments", "FPDFClipPath_GetPathSegment", "FPDFPath_CountSegments", "FPDFPath_GetPathSegment",
            "FPDFPathSegment_GetPoint", "FPDFPathSegment_GetType", "FPDFPathSegment_GetClose", "FPDFPath_MoveTo", "FPDFPath_BezierTo", "FPDFPath_GetDrawMode",
            "FPDFPageObj_GetStrokeWidth", "FPDFPageObj_GetLineJoin", "FPDFPageObj_SetLineJoin", "FPDFPageObj_GetLineCap", "FPDFPageObj_SetLineCap",
            "FPDFPageObj_GetDashCount", "FPDFPageObj_GetDashArray", "FPDFPageObj_GetDashPhase", "FPDFPageObj_SetDashArray",
            "FPDFImageObj_GetBitmap", "FPDFImageObj_GetRenderedBitmap", "FPDFImageObj_GetImagePixelSize", "FPDFBitmap_GetWidth", "FPDFBitmap_GetHeight",
            "FPDFBitmap_GetFormat", "FPDFPageObj_CreateTextObj", "FPDFTextObj_GetFont", "FPDFTextObj_GetFontSize", "FPDFTextObj_GetTextRenderMode",
            "FPDFTextObj_SetTextRenderMode", "FPDFText_SetCharcodes", "FPDFTextObj_GetText", "FPDFFont_GetIsEmbedded", "FPDFFormObj_CountObjects",
            "FPDFFormObj_GetObject", "FPDFFormObj_RemoveObject", "FPDFText_GetTextObject", "FPDFText_IsGenerated", "FPDFText_GetCharBox",
            "FPDFText_GetLooseCharBox", "FPDFText_GetCharOrigin", "FPDFText_GetMatrix",
        ];
        var bound = PdfiumNative.FunctionNames.ToHashSet(StringComparer.Ordinal);
        Assert.True(NativeLibrary.TryLoad(PdfiumNative.LibraryName, typeof(PdfiumNative).Assembly, null, out var module));

        Assert.DoesNotContain(m2, name => !bound.Contains(name));
        Assert.DoesNotContain(m2, name => !NativeLibrary.TryGetExport(module, name, out _));
    }

    [Fact]
    public void AddPreviewClonePdf_RegistersTheRedactionService()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IOverlaySceneGraphFactory>(new FakeOverlayFactory());
        services.AddPreviewClonePdf();
        using var provider = services.BuildServiceProvider();

        Assert.IsType<PdfiumRedactionService>(provider.GetRequiredService<IPdfRedactionService>());
    }
}
