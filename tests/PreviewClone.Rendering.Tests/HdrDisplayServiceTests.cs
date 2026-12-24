using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

public sealed class HdrDisplayServiceTests
{
    [Fact]
    public void Query_OnThisMachine_ReturnsSaneValuesForAnyWindowRect()
    {
        var service = new HdrDisplayService();

        foreach (var rect in new[] { new RectD(100, 100, 800, 600), new RectD(-50000, -50000, 10, 10), new RectD(0, 0, 0, 0), new RectD(double.NaN, 0, 1, 1) })
        {
            var info = service.Query(rect);

            Assert.True(info.SdrWhiteNits > 0 && double.IsFinite(info.SdrWhiteNits));
            Assert.True(info.MaxLuminanceNits >= info.MaxFullFrameNits && info.MaxFullFrameNits >= 0 && info.MinLuminanceNits <= info.MaxLuminanceNits);
            Assert.True(info.MaxHeadroom >= 1 && double.IsFinite(info.MaxHeadroom));
            if (!info.IsHdrActive)
            {
                Assert.Equal(1.0, info.MaxHeadroom);
                Assert.Equal(HdrDisplayInfo.ScRgbReferenceWhiteNits, info.SdrWhiteNits);
            }
        }
    }

    [Fact]
    public void ComposeAndSdrWhiteLevel_PureMaths()
    {
        Assert.Equal(80.0, HdrDisplayService.SdrWhiteLevelToNits(1000));
        Assert.Equal(200.0, HdrDisplayService.SdrWhiteLevelToNits(2500));
        Assert.Equal(80.0, HdrDisplayService.SdrWhiteLevelToNits(null));
        Assert.Equal(80.0, HdrDisplayService.SdrWhiteLevelToNits(0));
        Assert.Same(HdrDisplayInfo.Sdr, HdrDisplayService.Compose(null, 2500));

        var hdr = Output(DisplayColorSpace.Hdr10G2084P2020, max: 1000, fullFrame: 600, min: 0.05f);
        var info = HdrDisplayService.Compose(hdr, 2500);
        Assert.True(info.IsHdrActive);
        Assert.Equal((200.0, 1000.0, 600.0, "\\\\.\\DISPLAY2"), (info.SdrWhiteNits, info.MaxLuminanceNits, info.MaxFullFrameNits, info.DeviceName));
        Assert.Equal(5.0, info.MaxHeadroom, 6);

        var noEdid = HdrDisplayService.Compose(Output(DisplayColorSpace.Hdr10G2084P2020, max: 0, fullFrame: 0, min: 0), null);
        Assert.Equal((HdrDisplayService.FallbackHdrPeakNits, HdrDisplayService.FallbackHdrPeakNits), (noEdid.MaxLuminanceNits, noEdid.MaxFullFrameNits));

        var sdr = HdrDisplayService.Compose(Output(DisplayColorSpace.SrgbG22P709, max: 300, fullFrame: 300, min: 0.2f), 3000);
        Assert.False(sdr.IsHdrActive);
        Assert.Equal((80.0, 1.0), (sdr.SdrWhiteNits, sdr.MaxHeadroom));
    }

    [Fact]
    public void AddPreviewCloneRendering_RegistersHdrServiceAndReplacesOnlyTheCpuProcessor()
    {
        var services = new ServiceCollection().AddSingleton<IImageAdjustmentProcessor, CpuImageAdjustmentProcessor>();

        services.AddPreviewCloneRendering();

        Assert.Equal(ServiceLifetime.Singleton, Assert.Single(services, d => d.ServiceType == typeof(IHdrDisplayService)).Lifetime);
        var processor = Assert.Single(services, d => d.ServiceType == typeof(IImageAdjustmentProcessor));
        Assert.NotNull(processor.ImplementationFactory);

        var custom = new CpuImageAdjustmentProcessor();
        var withCustomFactory = new ServiceCollection().AddSingleton<IImageAdjustmentProcessor>(_ => custom);
        withCustomFactory.AddPreviewCloneRendering();
        var kept = Assert.Single(withCustomFactory, d => d.ServiceType == typeof(IImageAdjustmentProcessor));
        Assert.Same(custom, kept.ImplementationFactory!(null!));
    }

    private static DxgiOutputInfo Output(DisplayColorSpace colorSpace, float max, float fullFrame, float min)
        => new("\\\\.\\DISPLAY2", "Test adapter", new PixelRect(0, 0, 1920, 1080), 0, colorSpace, (int)colorSpace, 10, min, max, fullFrame);
}
