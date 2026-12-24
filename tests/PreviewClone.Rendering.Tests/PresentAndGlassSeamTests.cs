using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;

namespace PreviewClone.Rendering.Tests;

/// <summary>The HDR present pass (soft-knee tone map, SDR white scaling) and the post-composite glass seam.</summary>
[Collection(GpuCollection.Name)]
public sealed class PresentAndGlassSeamTests(WarpDeviceFixture fixture)
{
    private static readonly float[] Ramp = [-0.2f, 0f, 0.25f, 0.5f, 1f, 1.5f, 2f, 3f, 3.25f, 3.6f, 4f, 6f, 8f, 16f, 30f, 60f];

    private D3D12CanvasRenderer CreateRenderer(CanvasOutputMode mode)
    {
        var renderer = new D3D12CanvasRenderer(fixture.RequireProvider(), new D3D12CanvasRendererOptions { OutputMode = mode, PresentSyncInterval = 0 });
        renderer.Resize(Ramp.Length, 1, 1f, 1f);
        renderer.SetScene(Canvas.Scene(Canvas.Tile(RampTile(), new RectD(0, 0, Ramp.Length, 1))));
        return renderer;
    }

    [Fact]
    public void ScRgbPresent_AtHeadroomOne_IsExactlyTheSdrClamp()
    {
        using var renderer = CreateRenderer(CanvasOutputMode.ScRgbFp16);
        RequireMode(renderer, CanvasOutputMode.ScRgbFp16);
        renderer.SetHdrState(HdrPresentationState.Sdr);

        var presented = renderer.ReadbackPresentedFrame();

        for (var x = 0; x < Ramp.Length; x++)
        {
            var expected = Math.Clamp(Ramp[x], 0f, 1f);
            ColorTestSupport.AssertHalf(presented, x, 0, new LinearRgb(expected, expected, expected), tolerance: 1e-3, context: $"x={Ramp[x]}");
        }

        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void Sdr8Present_ToneMapsToOneAndEncodesSrgb()
    {
        using var renderer = CreateRenderer(CanvasOutputMode.Sdr8);
        renderer.SetHdrState(new HdrPresentationState(4.0, 240, true)); // ignored by an 8-bit output

        var presented = renderer.ReadbackPresentedFrame();

        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, presented.Format);
        for (var x = 0; x < Ramp.Length; x++)
        {
            var expected = ColorSpaces.LinearToSrgbByte(Math.Clamp(Ramp[x], 0f, 1f));
            var p = presented.GetPixel(x, 0);
            Assert.InRange(p[2], expected - 1, expected + 1);
            Assert.Equal(255, p[3]);
        }
    }

    [Fact]
    public void ScRgbPresent_AtHeadroomFour_PreservesHighlightsMonotonicallyAndScalesSdrWhite()
    {
        using var renderer = CreateRenderer(CanvasOutputMode.ScRgbFp16);
        RequireMode(renderer, CanvasOutputMode.ScRgbFp16);
        const double headroom = 4.0;
        const double sdrWhiteNits = 200.0;
        renderer.SetHdrState(new HdrPresentationState(headroom, sdrWhiteNits, true));
        var scale = sdrWhiteNits / HdrDisplayInfo.ScRgbReferenceWhiteNits;

        var presented = renderer.ReadbackPresentedFrame();

        var previous = double.NegativeInfinity;
        var knee = PresentToneMap.Knee(headroom);
        for (var x = 0; x < Ramp.Length; x++)
        {
            var value = ColorTestSupport.HalfAt(presented, x, 0).R / scale;
            Assert.Equal(PresentToneMap.Apply(Ramp[x], headroom), value, 0.01 * Math.Max(1, value));
            if (Ramp[x] is > 0 and <= 3.25f)
            {
                Assert.Equal(Ramp[x], value, 0.004 * Math.Max(1, value)); // highlights up to the knee are untouched
            }

            if (Ramp[x] > knee)
            {
                Assert.InRange(value, knee, headroom); // compressed into the headroom, never clipped flat
            }

            Assert.True(value >= previous - 1e-3, $"Tone curve not monotonic at {Ramp[x]}: {value} < {previous}.");
            previous = value;
        }

        Assert.True(previous <= headroom && previous > knee + (0.9 * (headroom - knee)));
        fixture.AssertNoDebugLayerErrors();
    }

    [Fact]
    public void PresentToneMap_IsAClampAtHeadroomOneAndSmoothMonotonicAbove()
    {
        foreach (var x in new[] { -1.0, 0.0, 0.3, 1.0, 1.0001, 5.0, double.NaN })
        {
            Assert.Equal(double.IsNaN(x) ? 0 : Math.Clamp(x, 0, 1), PresentToneMap.Apply(x, 1.0), 12);
        }

        foreach (var h in new[] { 1.5, 4.0, 12.5 })
        {
            var knee = PresentToneMap.Knee(h);
            var slope = (PresentToneMap.Apply(knee + 1e-6, h) - PresentToneMap.Apply(knee, h)) / 1e-6;
            Assert.Equal(1.0, slope, 4); // C1 at the knee
            var previous = 0.0;
            for (var x = 0.0; x < 100; x += 0.05)
            {
                var y = PresentToneMap.Apply(x, h);
                Assert.True(y >= previous && y <= h);
                previous = y;
            }
        }

        var (scale, headroom, kneeValue) = PresentToneMap.Parameters(true, new HdrPresentationState(4, 240, true));
        Assert.Equal((3f, 4f, 3.25f), (scale, headroom, kneeValue));
        Assert.Equal((1f, 1f, 1f), PresentToneMap.Parameters(false, new HdrPresentationState(4, 240, true)));
    }

    [Fact]
    public void GlassSeam_RunsBetweenCompositeAndPresentWithSceneAndToolbarBand()
    {
        var provider = fixture.RequireProvider();
        var renderer = new D3D12CanvasRenderer(provider, new D3D12CanvasRendererOptions { PresentSyncInterval = 0 });
        var pass = new RecordingPass();
        var raised = 0;
        renderer.GlassLuminanceSampled += (_, _) => raised++;
        renderer.Resize(120, 90, 1.5f, 1.5f);
        var scene = new GlassScene([new GlassCapsule(1, new RectD(10, 6, 60, 40), 20, GlassCapsuleKind.Toolbar)], 0.7f, 12, 52, true, true);
        renderer.SetGlassScene(scene);
        renderer.SetHdrState(new HdrPresentationState(2, 160, true));

        renderer.PostCompositePass = pass;
        renderer.RenderFrame();
        _ = renderer.ReadbackCanvas(); // clean canvas: no second composite
        Assert.Equal(1, pass.Records);
        renderer.SetGlassScene(scene); // a new scene dirties the canvas, so the readback re-runs composite + glass
        _ = renderer.ReadbackCanvas();

        Assert.Same(scene, renderer.GlassScene);
        Assert.Equal(2, pass.Records);
        var context = pass.Last!.Value;
        Assert.Same(scene, context.Scene);
        Assert.Equal(new RectD(0, 0, 120, 78), context.ToolbarBandPixels);
        Assert.Equal((120, 90, 1.5f), (context.Width, context.Height, context.CompositionScaleY));
        Assert.Equal(2.0, context.Hdr.Headroom);
        Assert.Equal(Vortice.DXGI.Format.R16G16B16A16_Float, context.Canvas.Description.Format);
        Assert.Equal(0, raised); // the seam alone never samples luminance

        renderer.Dispose();
        Assert.True(pass.Disposed);
        Assert.True(pass.Released >= 1);
        fixture.AssertNoDebugLayerErrors();
    }

    private static ImageFrameBuffer RampTile()
    {
        var tile = ImageFrameBuffer.Create(Ramp.Length, 1, PixelFormatKind.Rgba32Float);
        var floats = MemoryMarshal.Cast<byte, float>(tile.GetRow(0));
        for (var x = 0; x < Ramp.Length; x++)
        {
            floats[(x * 4) + 0] = Ramp[x];
            floats[(x * 4) + 1] = Ramp[x];
            floats[(x * 4) + 2] = Ramp[x];
            floats[(x * 4) + 3] = 1f;
        }

        return tile;
    }

    private static void RequireMode(D3D12CanvasRenderer renderer, CanvasOutputMode mode)
    {
        if (renderer.OutputMode != mode)
        {
            Assert.Skip($"The {mode} swap chain is unavailable here ({renderer.SwapChainError}).");
        }
    }

    private sealed class RecordingPass : ICanvasPostCompositePass
    {
        public int Records { get; private set; }

        public int Released { get; private set; }

        public bool Disposed { get; private set; }

        public CanvasPassContext? Last { get; private set; }

        public void Record(in CanvasPassContext context)
        {
            Records++;
            Last = context;
        }

        public void ReleaseDeviceResources() => Released++;

        public void Dispose() => Disposed = true;
    }
}
