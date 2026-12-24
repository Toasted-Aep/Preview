using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Rendering.Tests;

/// <summary>Serialises every test that touches the shared WARP device.</summary>
[CollectionDefinition(Name)]
public sealed class GpuCollection : ICollectionFixture<WarpDeviceFixture>
{
    /// <summary>The collection name.</summary>
    public const string Name = "Shared WARP device";
}

/// <summary>One forced-WARP device provider shared by the GPU tests, so they run on machines without a GPU.</summary>
public sealed class WarpDeviceFixture : IDisposable
{
    private readonly Exception? _creationError;

    /// <summary>Creates the provider, remembering a creation failure so dependent tests can skip with the reason.</summary>
    public WarpDeviceFixture()
    {
        try
        {
            Provider = new D3D12DeviceProvider(new D3D12DeviceOptions { ForceWarp = true });
        }
        catch (Exception ex)
        {
            _creationError = ex;
        }
    }

    /// <summary>Gets the provider, or <see langword="null"/> when WARP is unavailable.</summary>
    internal D3D12DeviceProvider? Provider { get; }

    /// <summary>Returns the provider or skips the calling test when no Direct3D 12 device can be created.</summary>
    internal D3D12DeviceProvider RequireProvider()
    {
        if (Provider is null)
        {
            Assert.Skip($"Direct3D 12 on WARP is not available on this machine: {_creationError?.Message}");
        }

        return Provider;
    }

    /// <summary>Fails when the D3D12 debug layer (active only in Debug builds with Graphics Tools installed) reported an error.</summary>
    internal void AssertNoDebugLayerErrors()
    {
        if (Provider is null || !Provider.IsDebugLayerActive)
        {
            return;
        }

        var errors = Provider.GetDebugMessageHistory().Where(static m => m.IsError).Select(static m => $"[{m.Id}] {m.Description}").ToArray();
        Assert.True(errors.Length == 0, "D3D12 debug layer errors:\n" + string.Join('\n', errors));
    }

    /// <inheritdoc />
    public void Dispose() => Provider?.Dispose();
}

/// <summary>Pixel helpers for canvas readbacks (linear scRGB, premultiplied, <see cref="PixelFormatKind.Rgba16Float"/>).</summary>
internal static class Canvas
{
    /// <summary>The FP16 comparison tolerance for values around 1.0 (half precision has ~3 decimal digits).</summary>
    public const float Tolerance = 2e-3f;

    /// <summary>Reads one canvas pixel as linear premultiplied RGBA.</summary>
    public static Vector4 Pixel(ImageFrameBuffer canvas, int x, int y)
    {
        Assert.Equal(PixelFormatKind.Rgba16Float, canvas.Format);
        var halves = MemoryMarshal.Cast<byte, Half>(canvas.GetPixel(x, y));
        return new Vector4((float)halves[0], (float)halves[1], (float)halves[2], (float)halves[3]);
    }

    /// <summary>Asserts that a canvas pixel equals the expected linear colour within <paramref name="tolerance"/>.</summary>
    public static void AssertPixel(ImageFrameBuffer canvas, int x, int y, Vector4 expected, float tolerance = Tolerance)
    {
        var actual = Pixel(canvas, x, y);
        var ok = MathF.Abs(actual.X - expected.X) <= tolerance
                 && MathF.Abs(actual.Y - expected.Y) <= tolerance
                 && MathF.Abs(actual.Z - expected.Z) <= tolerance
                 && MathF.Abs(actual.W - expected.W) <= tolerance;
        Assert.True(ok, $"Pixel ({x},{y}) is {actual}, expected {expected} (±{tolerance}).");
    }

    /// <summary>The linear value of an sRGB-encoded 8-bit channel.</summary>
    public static float Linear(byte encoded)
    {
        var c = encoded / 255.0;
        return (float)(c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4));
    }

    /// <summary>The linear, opaque colour of an sRGB <see cref="ColorRgba"/>.</summary>
    public static Vector4 Linear(ColorRgba color) => new(Linear(color.R), Linear(color.G), Linear(color.B), color.A / 255f);

    public static readonly Vector4 Red = new(1, 0, 0, 1);
    public static readonly Vector4 Green = new(0, 1, 0, 1);
    public static readonly Vector4 Blue = new(0, 0, 1, 1);

    /// <summary>A solid premultiplied BGRA8 tile.</summary>
    public static ImageFrameBuffer SolidBgra(int width, int height, byte r, byte g, byte b, byte a = 255)
        => ImageFrameBuffer.CreateFilled(width, height, b, g, r, a);

    /// <summary>A scene with the given layers through an identity viewport (zoom 1, no pan, rasterization scale 1).</summary>
    public static CanvasScene Scene(params CanvasLayer[] layers) => new(layers, new ViewportTransform());

    /// <summary>A tile layer with a fresh source id.</summary>
    public static CanvasTileLayer Tile(ImageFrameBuffer buffer, RectD destination, int column = 0, long revision = 0, Guid? source = null)
        => new(new TileKey(source ?? Guid.NewGuid(), 0, 0, column, 0, revision), buffer, destination);
}
