using System.Diagnostics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Tests;

/// <summary>Waiting for the graphics card and for the desktop, without anything getting in between.</summary>
[Collection(GpuCollection.Name)]
public sealed class FrameWaitTests(WarpDeviceFixture fixture)
{
    [Fact]
    public void An_old_signal_does_not_end_the_wait()
    {
        var device = fixture.RequireProvider().Context.Device;
        using var fence = device.CreateFence(0);
        using var signal = new AutoResetEvent(true); // left over from a wait before
        var watch = Stopwatch.StartNew();
        using var timer = new Timer(_ => fence.Signal(7), null, 150, Timeout.Infinite);
        FenceWait.Wait(device, fence, 7, signal);
        Assert.True(fence.CompletedValue >= 7);
        Assert.InRange(watch.ElapsedMilliseconds, 100, 5000);
    }

    [Fact]
    public void No_window_message_runs_while_the_graphics_card_is_waited_for()
    {
        var device = fixture.RequireProvider().Context.Device;
        using var fence = device.CreateFence(0);
        using var signal = new AutoResetEvent(false);
        var (calls, during) = (0, -1);
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try
            {
                WindowProcedure procedure = (window, message, w, l) =>
                {
                    calls += message == 0x0400 ? 1 : 0;
                    return DefWindowProcW(window, message, w, l);
                };
                var handle = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 0, 0, -3, 0, 0, 0);
                SetWindowLongPtrW(handle, -4, Marshal.GetFunctionPointerForDelegate(procedure));
                using var sender = new Timer(_ => SendNotifyMessageW(handle, 0x0400, 0, 0), null, 20, 20); // as a change of the size does
                using var timer = new Timer(_ => fence.Signal(1), null, 300, Timeout.Infinite);
                FenceWait.Wait(device, fence, 1, signal);
                during = calls;
                Thread.CurrentThread.Join(100); // this one lets messages through: the test can see them
                sender.Dispose();
                DestroyWindow(handle);
                GC.KeepAlive(procedure);
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(10_000));
        Assert.Null(error);
        Assert.Equal(0, during);
        Assert.True(calls > 0);
    }

    [Fact]
    public async Task The_renderer_says_when_the_desktop_takes_another_frame()
    {
        using var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = CanvasOutputMode.Sdr8 });
        renderer.Resize(64, 64, 1f, 1f);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(new Core.Documents.ImageFrameBuffer(1, 1, 4, Core.Documents.PixelFormatKind.Bgra8Premultiplied, new byte[4]), new RectD(0, 0, 64, 64))));
        if (renderer.SwapChainHandle == 0)
        {
            Assert.Skip("There is no swap chain on this machine.");
        }

        // A swap chain that no window shows: the first frames are taken, then there is no room, and the caller is not held up.
        for (var i = 0; i < 6; i++)
        {
            var ready = new TaskCompletionSource();
            var watch = Stopwatch.StartNew();
            if (renderer.MustWait(() => ready.TrySetResult()))
            {
                Assert.InRange(watch.ElapsedMilliseconds, 0, 100);
                await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.False(renderer.MustWait(static () => { }));
            }

            renderer.RenderFrame();
        }

        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public async Task Whoever_waits_is_told_when_the_renderer_goes_away()
    {
        var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = CanvasOutputMode.Sdr8 });
        renderer.Resize(64, 64, 1f, 1f);
        var ready = new TaskCompletionSource();
        var waits = false;
        for (var i = 0; i < 8 && !(waits = renderer.MustWait(() => ready.TrySetResult())); i++)
        {
            renderer.RenderFrame();
        }

        renderer.Dispose();
        if (waits)
        {
            await ready.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }

        Assert.False(renderer.MustWait(static () => Assert.Fail("It is gone.")));
    }

    private delegate nint WindowProcedure(nint window, uint message, nint w, nint l);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint extended, string type, string? name, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);

    [DllImport("user32.dll")]
    private static extern nint SetWindowLongPtrW(nint window, int index, nint value);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint window, uint message, nint w, nint l);

    [DllImport("user32.dll")]
    private static extern bool SendNotifyMessageW(nint window, uint message, nint w, nint l);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
}
