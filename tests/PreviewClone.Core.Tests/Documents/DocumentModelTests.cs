using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Documents;

public sealed class GpuAdjustmentStackTests
{
    [Fact]
    public void Identity_IsIdentityWithNeutralLevels()
    {
        var identity = GpuAdjustmentStack.Identity;

        Assert.True(identity.IsIdentity);
        Assert.True(new GpuAdjustmentStack().IsIdentity);
        Assert.Equal(1f, identity.LevelsGamma);
        Assert.Equal(1f, identity.LevelsWhite);
        Assert.Equal(0f, identity.LevelsBlack);
        Assert.Equal(0f, identity.Exposure);
    }

    [Fact]
    public void AnyChange_IsNotIdentityAndResettingRestoresIt()
    {
        var adjusted = GpuAdjustmentStack.Identity with { Exposure = 0.5f, Sepia = 0.2f };

        Assert.False(adjusted.IsIdentity);
        Assert.False((GpuAdjustmentStack.Identity with { LevelsGamma = 1.2f }).IsIdentity);
        Assert.True((adjusted with { Exposure = 0f, Sepia = 0f }).IsIdentity);
        Assert.Equal(GpuAdjustmentStack.Identity, adjusted with { Exposure = 0f, Sepia = 0f });
    }
}

public sealed class Scene3DModelTests
{
    [Fact]
    public void Viewport3DSettings_ShadowDistanceOnlyForRaytracerWithoutPhotoreal()
    {
        var settings = Viewport3DSettings.Default;

        Assert.True(settings.IsShadowDistanceEnabled(RendererBackend3D.Raytracer));
        Assert.False(settings.IsShadowDistanceEnabled(RendererBackend3D.Direct3D12Pbr));
        Assert.False(settings.IsShadowDistanceEnabled(RendererBackend3D.OpenUsdStorm));
        Assert.False((settings with { PhotorealRendering = true }).IsShadowDistanceEnabled(RendererBackend3D.Raytracer));
    }

    [Fact]
    public void Viewport3DSettings_PhotorealDisablesRendererSelection()
    {
        Assert.True(Viewport3DSettings.Default.IsRendererSelectable);
        Assert.False((Viewport3DSettings.Default with { PhotorealRendering = true }).IsRendererSelectable);
        Assert.Equal(2.2, Viewport3DSettings.Default.Gamma);
    }

    [Fact]
    public void Scene3DViewState_DefaultsToViewportPerspectiveCamera()
    {
        var view = new Scene3DViewState();

        Assert.Equal("/__ViewportPerspective__", view.ActiveCameraPath);
        Assert.True(view.IsViewportCameraActive);
        Assert.Equal(RendererBackend3D.Direct3D12Pbr, view.ActiveRenderer);
        Assert.Equal(TransformGizmoMode.None, view.GizmoMode);
        Assert.False(view.Animation.HasAnimation);

        view.ActiveCameraPath = "/World/Cam";
        Assert.False(view.IsViewportCameraActive);
        Assert.Throws<ArgumentException>(() => view.ActiveCameraPath = "");
    }

    [Fact]
    public void AnimationPlayback_HasAnimationWhenRangeIsNonEmpty()
    {
        Assert.True(new AnimationPlayback(0, 0, 10, false, false).HasAnimation);
        Assert.False(AnimationPlayback.Stopped.HasAnimation);
    }
}

public sealed class ViewStateTests
{
    [Theory]
    [InlineData(DocumentKind.Pdf, typeof(PdfViewState))]
    [InlineData(DocumentKind.Image, typeof(ImageViewState))]
    [InlineData(DocumentKind.Scene3D, typeof(Scene3DViewState))]
    public void CreateFor_ReturnsMatchingViewState(DocumentKind kind, Type expected)
    {
        var view = DocumentViewState.CreateFor(kind);

        Assert.IsType(expected, view);
        Assert.Equal(kind, view.Kind);
    }

    [Theory]
    [InlineData(PdfRenderPurpose.Display, true)]
    [InlineData(PdfRenderPurpose.Thumbnail, true)]
    [InlineData(PdfRenderPurpose.Print, false)]
    [InlineData(PdfRenderPurpose.Export, false)]
    [InlineData(PdfRenderPurpose.Clipboard, false)]
    public void PdfDarkAppearance_IsForcedOffForPrintExportAndClipboard(PdfRenderPurpose purpose, bool applies)
    {
        var view = new PdfViewState { UseDarkAppearance = true };

        Assert.Equal(applies, view.ShouldApplyDarkAppearance(purpose));
        Assert.Equal(applies, purpose.AllowsDarkAppearance());
        Assert.False(new PdfViewState().ShouldApplyDarkAppearance(purpose));
    }

    [Fact]
    public void PdfViewState_Defaults()
    {
        var view = new PdfViewState();

        Assert.Equal(PdfLayoutMode.ContinuousScroll, view.LayoutMode);
        Assert.True(view.UseLogicalPageNumbers);
        Assert.False(view.UseDarkAppearance);
        Assert.Null(view.SearchQuery);
        Assert.Equal(1.0, view.Viewport.Zoom);
    }

    [Fact]
    public void ActiveIndex_RejectsNegativeValues()
    {
        var view = new ImageViewState();

        Assert.Throws<ArgumentOutOfRangeException>(() => view.ActiveIndex = -1);
    }

    [Fact]
    public void SetSelectedPages_ReplacesWithDistinctIds()
    {
        var view = new PdfViewState();
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        view.SelectedPageIds.Add(Guid.NewGuid());

        view.SetSelectedPages([a, b, a]);

        Assert.Equal([a, b], view.SelectedPageIds);
    }

    [Fact]
    public void ImageViewState_HeadroomMustBeAtLeastOne()
    {
        var view = new ImageViewState { ActiveHdrHeadroom = 3 };

        Assert.Equal(3, view.ActiveHdrHeadroom);
        Assert.Throws<ArgumentOutOfRangeException>(() => view.ActiveHdrHeadroom = 0.9);
    }
}

public sealed class PayloadTests
{
    [Fact]
    public void PdfDocState_GetPageIndicesReturnsPageOrder()
    {
        var pages = Enumerable.Range(0, 4).Select(i => PdfPageRef.Create(i, PdfPageGeometry.Letter, label: $"p{i}")).ToArray();
        var state = new PdfDocState(pages);

        Assert.Equal([1, 3], state.GetPageIndices([pages[3].Id, pages[1].Id, Guid.NewGuid()]));
        Assert.Equal(2, state.IndexOfPage(pages[2].Id));
        Assert.Equal(-1, state.IndexOfPage(Guid.NewGuid()));
        Assert.Same(pages[0], state.FindPage(pages[0].Id));
        Assert.Null(state.FindPage(Guid.NewGuid()));
        Assert.Equal(4, state.PageCount);
    }

    [Fact]
    public void PdfDocState_EffectiveGeometryAppliesStagedCropBox()
    {
        var page = PdfPageRef.Create(0, PdfPageGeometry.Letter);
        var state = new PdfDocState([page]);
        Assert.Equal(new SizeD(612, 792), state.GetEffectiveGeometry(page).DisplaySizePoints);

        state.CropBoxes[page.Id] = new RectD(100, 100, 200, 300);

        Assert.Equal(new SizeD(200, 300), state.GetEffectiveGeometry(page).DisplaySizePoints);
    }

    [Fact]
    public void PdfDocState_DefaultsToUnencrypted()
    {
        var state = new PdfDocState();

        Assert.Same(PdfSecurityInfo.Unencrypted, state.Security);
        Assert.True(state.Security.Allows(PdfPermissions.Print | PdfPermissions.Copy));
        Assert.False(state.Security.IsEditLocked);
        Assert.Throws<ArgumentNullException>(() => state.Security = null!);
    }

    [Fact]
    public void PdfSecurityInfo_EditLockedWhenEncryptedWithoutModifyRights()
    {
        var locked = new PdfSecurityInfo(true, false, true, PdfPermissions.Print, "AES-256");

        Assert.True(locked.IsEditLocked);
        Assert.False(locked.Allows(PdfPermissions.Modify));
    }

    [Fact]
    public void ImageDocState_TakesResolutionFromFirstFrame()
    {
        var frame = ImageFrameBuffer.Create(40, 30, PixelFormatKind.Bgra8Premultiplied, 300, 150);
        var state = new ImageDocState([frame, ImageFrameBuffer.Create(40, 30, PixelFormatKind.Bgra8Premultiplied)]);

        Assert.Equal((300.0, 150.0), (state.DpiX, state.DpiY));
        Assert.Equal((40, 30), (state.PixelWidth, state.PixelHeight));
        Assert.True(state.IsMultiFrame);
        Assert.True(state.Adjustments.IsIdentity);
        Assert.Equal(ColorProfileInfo.Srgb, state.SourceProfile);
    }

    [Fact]
    public void ImageDocState_ValidatesValues()
    {
        var state = new ImageDocState();

        Assert.Equal(0, state.PixelWidth);
        Assert.Throws<ArgumentOutOfRangeException>(() => state.DpiX = 0);
        Assert.Throws<ArgumentOutOfRangeException>(() => state.PeakHeadroom = 0.5);
        Assert.Throws<ArgumentNullException>(() => state.Adjustments = null!);
        Assert.Throws<ArgumentException>(() => new ImageDocState([null!]));
    }

    [Fact]
    public void Scene3DState_IsScene3DPayload()
    {
        var state = new Scene3DState();

        Assert.Equal(DocumentKind.Scene3D, state.Kind);
        Assert.Empty(state.UserCameras);
    }
}

public sealed class SelectionMaskTests
{
    [Fact]
    public void RectSelection_NormalizesAndContains()
    {
        var mask = new RectSelection(new RectD(10, 10, -5, -5));

        Assert.Equal(SelectionKind.Rectangle, mask.Kind);
        Assert.Equal(new RectD(5, 5, 5, 5), mask.Bounds);
        Assert.True(mask.Contains(new PointD(7, 7)));
        Assert.False(mask.Contains(new PointD(11, 7)));
    }

    [Fact]
    public void EllipseSelection_ContainsCentreButNotCorners()
    {
        var mask = new EllipseSelection(new RectD(0, 0, 100, 50));

        Assert.True(mask.Contains(new PointD(50, 25)));
        Assert.True(mask.Contains(new PointD(95, 25)));
        Assert.False(mask.Contains(new PointD(2, 2)));
        Assert.Equal(SelectionKind.Ellipse, mask.Kind);
    }

    [Fact]
    public void PathSelection_UsesEvenOddPolygonTest()
    {
        var mask = new PathSelection([new(0, 0), new(100, 0), new(0, 100)]);

        Assert.True(mask.Contains(new PointD(10, 10)));
        Assert.False(mask.Contains(new PointD(80, 80)));
        Assert.Equal(new RectD(0, 0, 100, 100), mask.Bounds);
        Assert.Equal(SelectionKind.Lasso, mask.Kind);
        Assert.Equal(SelectionKind.SmartLasso, new PathSelection([new(0, 0)], SelectionKind.SmartLasso).Kind);
        Assert.False(new PathSelection([new(0, 0), new(1, 1)]).Contains(new PointD(0.5, 0.5)));
    }

    [Fact]
    public void BitmapSelection_UsesHalfCoverageThreshold()
    {
        var mask = new BitmapSelection(2, 2, [0, 127, 128, 255]);

        Assert.False(mask.ContainsPixel(0, 0));
        Assert.False(mask.ContainsPixel(1, 0));
        Assert.True(mask.ContainsPixel(0, 1));
        Assert.True(mask.ContainsPixel(1, 1));
        Assert.Equal(0, mask.CoverageAt(5, 5));
        Assert.Throws<ArgumentException>(() => new BitmapSelection(2, 2, new byte[3]));
    }
}
