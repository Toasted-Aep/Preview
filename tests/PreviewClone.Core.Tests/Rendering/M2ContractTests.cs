using System.ComponentModel;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests.Rendering;

public sealed class M2ContractTests
{
    [Fact]
    public void HdrDisplayInfo_MaxHeadroomFollowsHdrState()
    {
        Assert.Equal(5.0, new HdrDisplayInfo(true, 200, 1000, 600, 0.01, "D").MaxHeadroom);
        Assert.Equal(1.0, new HdrDisplayInfo(false, 200, 1000, 600, 0.01, "D").MaxHeadroom);
        Assert.Equal(1.0, new HdrDisplayInfo(true, 300, 250, 250, 0, "D").MaxHeadroom);
        Assert.Equal(1.0, HdrDisplayInfo.Sdr.MaxHeadroom);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HdrDisplayInfo(true, 0, 1000, 600, 0, "D"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HdrDisplayInfo(true, 80, -1, 600, 0, "D"));
    }

    [Fact]
    public void HdrPresentationState_ValidatesAndScalesSdrWhite()
    {
        Assert.Equal(2.5, new HdrPresentationState(2, 200, true).ScRgbSdrWhite);
        Assert.Equal(1.0, HdrPresentationState.Sdr.Headroom);
        Assert.Throws<ArgumentOutOfRangeException>(() => new HdrPresentationState(0.9, 80, false));
        Assert.Throws<ArgumentOutOfRangeException>(() => new HdrPresentationState(1, double.NaN, false));
    }

    [Fact]
    public void GlassScene_ClampsIntensity_AndRejectsBadCapsules()
    {
        var capsule = new GlassCapsule(1, new RectD(0, 0, 100, 36), 18, GlassCapsuleKind.Toolbar);
        Assert.Equal(1f, new GlassScene([capsule], 1.5f, 0, 52, false, true).Intensity);
        Assert.Equal(0f, new GlassScene([capsule], -2f, 0, 52, false, true).Intensity);
        Assert.Equal(0.5f, new GlassScene([capsule], float.NaN, 0, 52, false, true).Intensity);
        Assert.Throws<ArgumentException>(() => new GlassScene([capsule, capsule with { BoundsDips = new RectD(200, 0, 50, 36) }], 0.5f, 0, 52, false, true));
        Assert.Throws<ArgumentException>(() => new GlassScene([null!], 0.5f, 0, 52, false, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GlassScene([], 0.5f, 0, -1, false, true));
        Assert.False(GlassScene.Disabled.Enabled);
        Assert.Empty(GlassScene.Disabled.Capsules);
    }

    [Theory]
    [InlineData(-5, 0.0)]
    [InlineData(0, 0.0)]
    [InlineData(12, 0.5)]
    [InlineData(24, 1.0)]
    [InlineData(400, 1.0)]
    public void GlassScene_ScrollEdgeFactorEasesOver24Dips(double offset, double expected)
        => TestSupport.Near(expected, new GlassScene([], 0.5f, offset, 52, true, true).ScrollEdgeFactor, 1e-12);

    [Fact]
    public void GlassCapsule_ValidatesRadiusAndLimitsEffectiveRadius()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new GlassCapsule(1, new RectD(0, 0, 10, 10), -1, GlassCapsuleKind.Loupe));
        Assert.Throws<ArgumentOutOfRangeException>(() => new GlassCapsule(1, new RectD(0, 0, -10, 10), 1, GlassCapsuleKind.Loupe));
        Assert.Equal(18, new GlassCapsule(1, new RectD(0, 0, 120, 36), 100, GlassCapsuleKind.MarkupPill, true).EffectiveCornerRadius);
        Assert.Equal(new GlassLuminanceSample(3, 0.4), new GlassLuminanceSample(3, 0.4));
    }

    [Fact]
    public void RedactionDtos_ValidateAndCombine()
    {
        var options = RedactionOptions.Default;
        Assert.True(options.RemoveText && options.ClipPaths && options.ZeroImagePixels && options.Verify);
        var page = Guid.NewGuid();
        var withOrder = options with { PageOrder = [Guid.NewGuid(), page] };
        Assert.Equal(1, withOrder.ResolvePageIndex(new RedactionRect(Guid.NewGuid(), page, new RectD(0, 0, 10, 10))));
        Assert.Equal(-1, options.ResolvePageIndex(new RedactionRect(Guid.NewGuid(), page, new RectD(0, 0, 10, 10))));

        Assert.Throws<ArgumentOutOfRangeException>(() => new RedactionReport(-1, 0, 0, 0, 0, [], true));
        Assert.Throws<ArgumentNullException>(() => new RedactionReport(0, 0, 0, 0, 0, null!, true));
        var combined = new RedactionReport(3, 1, 2, 1, 1, ["shading"], true).Combine(new RedactionReport(2, 0, 0, 0, 1, [], false));
        Assert.Equal(new[] { 5, 1, 2, 1, 2 }, new[] { combined.GlyphsRemoved, combined.TextObjectsRebuilt, combined.PathsRemoved, combined.PathsClipped, combined.ImagesModified });
        Assert.True(combined.HasWarnings);
        Assert.False(combined.Verified);
        Assert.True(RedactionReport.Empty.Verified);
        Assert.False(PdfSaveOptions.Default.Sanitize);
        Assert.True((PdfSaveOptions.Default with { Sanitize = true }).Sanitize);
    }

    [Fact]
    public void PdfImageRegion_RequiresFourPoints_AndComputesBounds()
    {
        var region = PdfImageRegion.FromQuad(2, [new(10, 0), new(20, 10), new(10, 20), new(0, 10)], ImageContentClass.ContinuousTone);
        Assert.Equal(new RectD(0, 0, 20, 20), region.Bounds);
        Assert.True(region.IsPhoto);
        Assert.Throws<ArgumentException>(() => new PdfImageRegion(0, [new(0, 0)], RectD.Empty, ImageContentClass.Bilevel));
        Assert.Throws<ArgumentOutOfRangeException>(() => PdfImageRegion.FromQuad(-1, region.Quad, ImageContentClass.Bilevel));
    }

    [Fact]
    public void CanvasTileLayer_ColourStagesDefaultOff_AndPhotoMaskMustBeGray8()
    {
        var buffer = ImageFrameBuffer.Create(4, 4, PixelFormatKind.Bgra8Premultiplied);
        var layer = new CanvasTileLayer(new TileKey(Guid.NewGuid(), 0, 0, 0, 0), buffer, new RectD(0, 0, 4, 4));
        Assert.Null(layer.DarkAppearance);
        Assert.Null(layer.PhotoMask);
        Assert.Null(layer.Adjustments);
        Assert.Null(layer.GainMap);
        var mask = ImageFrameBuffer.Create(4, 4, PixelFormatKind.Gray8);
        var dark = layer with { DarkAppearance = DarkAppearanceParameters.Default, PhotoMask = mask };
        Assert.Same(mask, dark.PhotoMask);
        Assert.Throws<ArgumentException>(() => layer with { PhotoMask = buffer });
    }

    [Fact]
    public void CanvasRenderer_NewMembersHaveNoOpDefaults()
    {
        ICanvasRenderer renderer = new M1OnlyRenderer();
        renderer.SetHdrState(new HdrPresentationState(2, 200, true));
        renderer.SetGlassScene(GlassScene.Disabled);
        EventHandler<IReadOnlyList<GlassLuminanceSample>> handler = (_, _) => { };
        renderer.GlassLuminanceSampled += handler;
        renderer.GlassLuminanceSampled -= handler;
        Assert.False(renderer.PollGlassLuminance());
        renderer.Dispose();
    }

    [Fact]
    public void GlassScene_AccentColorDefaultsToRendererChoice()
    {
        Assert.Null(GlassScene.Disabled.AccentColor);
        Assert.Equal(new ColorRgba(0x00, 0x78, 0xD4, 0xFF), GlassScene.DefaultAccentColor);
        var accent = new ColorRgba(1, 2, 3, 255);
        Assert.Equal(accent, (GlassScene.Disabled with { AccentColor = accent }).AccentColor);
    }

    [Fact]
    public void GainMapMembers_OnDecodedImageEncodeOptionsAndDocState()
    {
        var map = new GainMapImage(ImageFrameBuffer.Create(1, 1, PixelFormatKind.Gray8), new GainMapMetadata(new GainMapChannel(0, 1), 0, 1));
        var format = new ImageFormatDescriptor("jpeg", "JPEG", [".jpg"], CodecTier.Standard, true, true, false, true, false, [8], false);
        var decoded = new DecodedImage([ImageFrameBuffer.Create(1, 1, PixelFormatKind.Bgra8Premultiplied)], format, ExifOrientation.Normal, false, true, 2, ColorProfileInfo.Srgb);
        Assert.False(decoded.HasGainMap);
        Assert.True((decoded with { GainMap = map }).HasGainMap);
        Assert.True((decoded with { HasGainMap = true }).HasGainMap);
        Assert.Null(new ImageEncodeOptions("jpeg").GainMap);

        var state = new ImageDocState();
        var raised = new List<string?>();
        ((INotifyPropertyChanged)state).PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        state.GainMap = map;
        Assert.Same(map, state.GainMap);
        Assert.Contains(nameof(ImageDocState.GainMap), raised);
    }

    private sealed class M1OnlyRenderer : ICanvasRenderer
    {
        public event EventHandler? SwapChainChanged
        {
            add { }
            remove { }
        }

        public nint SwapChainHandle => 0;

        public CanvasOutputMode OutputMode => CanvasOutputMode.Sdr8;

        public void Resize(int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY)
        {
        }

        public void SetBackdropColor(ColorRgba color)
        {
        }

        public void SetScene(CanvasScene scene)
        {
        }

        public void RenderFrame()
        {
        }

        public ImageFrameBuffer ReadbackCanvas() => ImageFrameBuffer.Create(1, 1, PixelFormatKind.Bgra8Premultiplied);

        public void Dispose()
        {
        }
    }
}
