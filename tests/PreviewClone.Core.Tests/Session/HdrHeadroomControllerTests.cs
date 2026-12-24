using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Session;

namespace PreviewClone.Core.Tests.Session;

public sealed class HdrHeadroomControllerTests
{
    private readonly ManualTimeProvider _clock = new();
    private readonly HdrHeadroomController _controller;

    public HdrHeadroomControllerTests()
    {
        _controller = new HdrHeadroomController(_clock);
        _controller.SetContentPeakHeadroom(4.0);
        _controller.SetDisplayMaxHeadroom(3.0);
    }

    [Fact]
    public void StartsAtSdr_AndDoesNotRampWhileBackground()
    {
        Assert.Equal(1.0, _controller.Current);
        Assert.False(_controller.IsRamping);
        Assert.Equal(1.0, _controller.Target);
    }

    [Fact]
    public void FocusIn_RampsWithSmoothstepOver200Ms_TowardMinOfContentAndDisplay()
    {
        var changes = 0;
        _controller.Changed += (_, _) => changes++;
        _controller.SetWindowState(isForeground: true, isKeyWindow: true);
        Assert.True(_controller.IsRamping);
        Assert.Equal(3.0, _controller.Target);

        Step(50);
        TestSupport.Near(1.0 + (2.0 * 0.15625), _controller.Current, 1e-9);
        Step(50);
        TestSupport.Near(2.0, _controller.Current, 1e-9);
        Step(100);
        Assert.Equal(3.0, _controller.Current);
        Assert.False(_controller.IsRamping);
        Assert.True(changes >= 4);
    }

    [Fact]
    public void FocusOut_RampsBackToOne()
    {
        FocusAndSettle();
        _controller.SetWindowState(isForeground: false, isKeyWindow: false);
        Step(100);
        TestSupport.Near(2.0, _controller.Current, 1e-9);
        Step(100);
        Assert.Equal(1.0, _controller.Current);
        Assert.False(_controller.IsRamping);
    }

    [Fact]
    public void RetargetMidRamp_ContinuesFromCurrentValueWithoutJump()
    {
        _controller.SetWindowState(true, true);
        Step(50);
        var atSwitch = _controller.Current;
        _controller.SetWindowState(true, false);
        Assert.Equal(atSwitch, _controller.Current);
        Assert.True(_controller.IsRamping);
        Step(100);
        TestSupport.Near(atSwitch + ((1.0 - atSwitch) * 0.5), _controller.Current, 1e-9);
        Step(100);
        Assert.Equal(1.0, _controller.Current);
    }

    [Fact]
    public void DisplayChange_RampsToTheNewDisplayMaximum()
    {
        FocusAndSettle();
        _controller.SetDisplayMaxHeadroom(2.0);
        Assert.True(_controller.IsRamping);
        Step(200);
        Assert.Equal(2.0, _controller.Current);
        _controller.SetDisplayMaxHeadroom(8.0);
        Step(200);
        Assert.Equal(4.0, _controller.Current);
    }

    [Fact]
    public void SdrContent_StaysAtOneEvenWhenForeground()
    {
        var controller = new HdrHeadroomController(_clock);
        controller.SetDisplayMaxHeadroom(5.0);
        var changes = 0;
        controller.Changed += (_, _) => changes++;
        controller.SetWindowState(true, true);
        _clock.Advance(TimeSpan.FromMilliseconds(300));
        controller.Tick();
        Assert.Equal(1.0, controller.Current);
        Assert.False(controller.IsRamping);
        Assert.False(controller.IsContentHdr);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void InvalidHeadroom_Throws_AndPresentationStateUsesDisplayWhite()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _controller.SetContentPeakHeadroom(0.5));
        Assert.Throws<ArgumentOutOfRangeException>(() => _controller.SetDisplayMaxHeadroom(double.NaN));
        FocusAndSettle();
        var state = _controller.ToPresentationState(new HdrDisplayInfo(true, 200, 600, 400, 0.05, "DISPLAY1"));
        Assert.Equal(new HdrPresentationState(3.0, 200, true), state);
    }

    private void FocusAndSettle()
    {
        _controller.SetWindowState(true, true);
        Step(250);
        Assert.Equal(3.0, _controller.Current);
    }

    private void Step(int milliseconds)
    {
        _clock.Advance(TimeSpan.FromMilliseconds(milliseconds));
        _controller.Tick();
    }
}
