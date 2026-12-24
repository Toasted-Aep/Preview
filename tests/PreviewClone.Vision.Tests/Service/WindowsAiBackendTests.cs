using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Tests.TestSupport;
using PreviewClone.Vision.WindowsAi;

namespace PreviewClone.Vision.Tests.Service;

public sealed class WindowsAiBackendTests
{
    [Fact]
    public void RealPlatform_InTestProcess_ReportsPreciseReasonWithoutThrowing()
    {
        var backend = new WindowsAiBackend(new WindowsAiPlatform());
        foreach (var capability in Enum.GetValues<VisionCapability>())
        {
            var status = backend.GetStatus(capability);
            Assert.False(status.IsReady);
            Assert.False(string.IsNullOrWhiteSpace(status.Reason));
        }

        // No Windows App SDK runtime is deployed next to the tests (compile-only reference).
        Assert.Equal(WindowsAiBackend.NoRuntimeReason, backend.GetStatus(VisionCapability.TextRecognition).Reason);
        Assert.Equal(WindowsAiBackend.NotOfferedReason, backend.GetStatus(VisionCapability.FormLayoutDetection).Reason);
    }

    [Theory]
    [InlineData((int)WindowsAiReadyState.NotSupportedOnCurrentSystem, true, WindowsAiBackend.NoCopilotPcReason)]
    [InlineData((int)WindowsAiReadyState.NotCompatibleWithSystemHardware, true, WindowsAiBackend.NoCopilotPcReason)]
    [InlineData((int)WindowsAiReadyState.CapabilityMissing, false, WindowsAiBackend.NoIdentityReason)]
    [InlineData((int)WindowsAiReadyState.NotReady, true, WindowsAiBackend.NotInstalledReason)]
    [InlineData((int)WindowsAiReadyState.DisabledByUser, true, WindowsAiBackend.DisabledReason)]
    public void ReadyStates_MapToPreciseReasons(int rawState, bool identity, string reason)
    {
        var state = (WindowsAiReadyState)rawState;
        var status = WindowsAiBackend.FromReadyState(state, identity);
        Assert.False(status.IsReady);
        Assert.Equal(reason, status.Reason);
        Assert.Equal(state == WindowsAiReadyState.NotReady, status.CanInstall);
    }

    [Fact]
    public async Task NotInstalled_EnsureReadyInstallsCachesAndRaisesStatusChanged()
    {
        var platform = new FakeWindowsAiPlatform { States = { [WindowsAiFeature.TextRecognizer] = WindowsAiReadyState.NotReady } };
        var backend = new WindowsAiBackend(platform, () => true, () => true);
        var raised = new List<VisionCapability?>();
        backend.StatusChanged += (_, c) => raised.Add(c);

        Assert.True(backend.GetStatus(VisionCapability.TextRecognition).CanInstall);
        Assert.True(backend.GetStatus(VisionCapability.TextRecognition).CanInstall);
        Assert.Equal(1, platform.ProbeCount);

        var status = await backend.EnsureReadyAsync(VisionCapability.TextRecognition, null, TestContext.Current.CancellationToken);
        Assert.True(status.IsReady);
        Assert.Equal([VisionCapability.TextRecognition], raised);
        var text = await backend.RecognizeTextAsync(TestImages.Page(20, 10), TestContext.Current.CancellationToken);
        Assert.Equal(VisionTier.NpuNative, text.Tier);
    }

    [Fact]
    public async Task RunFailure_IsWrappedAndMarksTheFeatureUnavailable()
    {
        var platform = new FakeWindowsAiPlatform { RunFailure = new COMException("NPU lost", unchecked((int)0x887A0005)) };
        platform.ReadyAll();
        var backend = new WindowsAiBackend(platform, () => true, () => true);
        var changed = 0;
        backend.StatusChanged += (_, _) => changed++;

        await Assert.ThrowsAsync<InvalidOperationException>(() => backend.DescribeImageAsync(TestImages.Page(8, 8), TestContext.Current.CancellationToken));
        Assert.False(backend.GetStatus(VisionCapability.ImageDescription).IsReady);
        Assert.True(backend.GetStatus(VisionCapability.TextSummarization).IsReady);
        Assert.Equal(1, changed);
    }

    [Fact]
    public void Hint_UsesWholeImageForForegroundAndClampsPromptBox()
    {
        var (rects, points) = WindowsAiBackend.BuildHint(100, 50, null);
        Assert.Equal([new PixelRect(0, 0, 100, 50)], rects);
        Assert.Empty(points);

        (rects, points) = WindowsAiBackend.BuildHint(100, 50, new ObjectPrompt([new PointD(120, -4)], new RectD(90, 40, 30, 30)));
        Assert.Equal([new PixelRect(90, 40, 10, 10)], rects);
        Assert.Equal([(99, 0)], points);
    }
}
