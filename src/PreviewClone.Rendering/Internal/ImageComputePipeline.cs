using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Color;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Internal;

/// <summary>Histogram source kinds (values match <c>ImageCompute.hlsl</c>).</summary>
internal enum HistogramSourceKind : uint
{
    /// <summary>8-bit BGRA or 16-bit integer RGBA, straight alpha (16-bit values are rounded to the 8-bit bins).</summary>
    BgraStraight = 0,

    /// <summary>8-bit BGRA, premultiplied alpha (un-premultiplied with the CPU's integer rounding).</summary>
    BgraPremultiplied = 1,

    /// <summary>8-bit or 16-bit integer gray.</summary>
    Gray = 2,

    /// <summary>FP16 / FP32 linear, premultiplied alpha.</summary>
    FloatPremultiplied = 3,
}

/// <summary>Constants of <c>CSAdjust</c> (<c>BakeConstants</c>, 256 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct BakeConstants
{
    /// <summary>The size in bytes.</summary>
    public const int SizeInBytes = ColorParams.SizeInBytes + 64;

    /// <summary>The colour parameters.</summary>
    public ColorParams Color;

    /// <summary>Output block origin inside the source texture (x).</summary>
    public int RegionX;

    /// <summary>Output block origin inside the source texture (y).</summary>
    public int RegionY;

    /// <summary>Output block width.</summary>
    public int RegionWidth;

    /// <summary>Output block height.</summary>
    public int RegionHeight;

    /// <summary>Uploaded (valid) texture width.</summary>
    public int BoundsWidth;

    /// <summary>Uploaded (valid) texture height.</summary>
    public int BoundsHeight;

    /// <summary>Image x of texel (0, 0).</summary>
    public int ImageOriginX;

    /// <summary>Image y of texel (0, 0).</summary>
    public int ImageOriginY;

    /// <summary>xy = full image size.</summary>
    public Vector4 ImageSize;

    /// <summary>The decode mode (<see cref="CompositeMode"/>).</summary>
    public uint DecodeMode;

    /// <summary>The output row stride in elements.</summary>
    public uint OutputStride;

    /// <summary>Padding.</summary>
    public uint Reserved0;

    /// <summary>Padding.</summary>
    public uint Reserved1;
}

/// <summary>Constants of <c>CSHistogram</c> (<c>HistogramConstants</c>, 2080 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct HistogramConstants
{
    /// <summary>The size in bytes.</summary>
    public const int SizeInBytes = 32 + (2 * 256 * 4);

    /// <summary>Block origin x.</summary>
    public int RegionX;

    /// <summary>Block origin y.</summary>
    public int RegionY;

    /// <summary>Block width.</summary>
    public int RegionWidth;

    /// <summary>Block height.</summary>
    public int RegionHeight;

    /// <summary>The <see cref="HistogramSourceKind"/>.</summary>
    public uint Kind;

    /// <summary>Padding.</summary>
    public uint Reserved0;

    /// <summary>Padding.</summary>
    public uint Reserved1;

    /// <summary>Padding.</summary>
    public uint Reserved2;

    /// <summary>The sRGB byte → linear table.</summary>
    public fixed float Lut[256];

    /// <summary>The bin thresholds (see <see cref="ImageComputePipeline.BinThresholds"/>).</summary>
    public fixed float Thresholds[256];
}

/// <summary>
/// The compute root signature and pipeline states of <see cref="GpuImageAdjustmentProcessor"/>: a root CBV (b0), three
/// one-descriptor tables (t0 source, t1 gain map, u0 output) and the <c>CSAdjust</c> / <c>CSHistogram</c> PSOs.
/// </summary>
internal sealed class ImageComputePipeline : IDisposable
{
    /// <summary>Root parameter of the constants CBV.</summary>
    public const uint ConstantsParameter = 0;

    /// <summary>Root parameter of the source SRV table.</summary>
    public const uint SourceParameter = 1;

    /// <summary>Root parameter of the gain-map SRV table.</summary>
    public const uint GainMapParameter = 2;

    /// <summary>Root parameter of the output UAV table.</summary>
    public const uint OutputParameter = 3;

    /// <summary>Thread-group size of <c>CSAdjust</c> (both axes).</summary>
    public const int AdjustGroupSize = 8;

    /// <summary>Thread-group size of <c>CSHistogram</c> (both axes).</summary>
    public const int HistogramGroupSize = 16;

    /// <summary>The number of histogram counters (4 × 256 bins + 4 above-1.0 counts).</summary>
    public const int HistogramCounterCount = (4 * 256) + 4;

    /// <summary>Creates the root signature and PSOs.</summary>
    /// <param name="device">The device.</param>
    /// <param name="shaders">The compiled compute shaders.</param>
    public ImageComputePipeline(ID3D12Device device, ImageComputeShaderSet shaders)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(shaders);

        var parameters = new[]
        {
            new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(0, 0, RootDescriptorFlags.None), ShaderVisibility.All),
            Table(DescriptorRangeType.ShaderResourceView, 0),
            Table(DescriptorRangeType.ShaderResourceView, 1),
            Table(DescriptorRangeType.UnorderedAccessView, 0),
        };
        var rootDescription = new VersionedRootSignatureDescription(new RootSignatureDescription1(RootSignatureFlags.None, parameters, []));
        RootSignature = device.CreateRootSignature(in rootDescription);
        ID3D12PipelineState? adjust = null;
        try
        {
            RootSignature.Name = "PreviewClone image compute root signature";
            adjust = device.CreateComputePipelineState(new ComputePipelineStateDescription { RootSignature = RootSignature, ComputeShader = shaders.AdjustComputeShader });
            adjust.Name = "PreviewClone CSAdjust PSO";
            HistogramPipeline = device.CreateComputePipelineState(new ComputePipelineStateDescription { RootSignature = RootSignature, ComputeShader = shaders.HistogramComputeShader });
            HistogramPipeline.Name = "PreviewClone CSHistogram PSO";
            AdjustPipeline = adjust;
        }
        catch
        {
            adjust?.Dispose();
            RootSignature.Dispose();
            throw;
        }
    }

    /// <summary>Gets the root signature.</summary>
    public ID3D12RootSignature RootSignature { get; }

    /// <summary>Gets the adjustment / gain-map bake PSO.</summary>
    public ID3D12PipelineState AdjustPipeline { get; }

    /// <summary>Gets the histogram PSO.</summary>
    public ID3D12PipelineState HistogramPipeline { get; }

    /// <summary>
    /// Gets the histogram bin thresholds: <c>[i]</c> (i ≥ 1) is the smallest float <c>v</c> with
    /// <c>round(LinearToSrgb(v) · 255) ≥ i</c>, i.e. <c>SrgbToLinear((i − 0.5) / 255)</c> rounded up to float, so the shader's
    /// float comparison equals <see cref="Core.Abstractions.Imaging.ImageHistogram"/>'s double-precision binning;
    /// <c>[0]</c> is <see cref="float.MinValue"/>.
    /// </summary>
    public static float[] BinThresholds { get; } = BuildThresholds();

    /// <inheritdoc />
    public void Dispose()
    {
        HistogramPipeline.Dispose();
        AdjustPipeline.Dispose();
        RootSignature.Dispose();
    }

    private static RootParameter1 Table(DescriptorRangeType type, uint register)
        => new(new RootDescriptorTable1([new DescriptorRange1(type, 1, register, 0, 0, DescriptorRangeFlags.None)]), ShaderVisibility.All);

    private static float[] BuildThresholds()
    {
        var thresholds = new float[256];
        thresholds[0] = float.MinValue;
        for (var i = 1; i < 256; i++)
        {
            var exact = ColorSpaces.SrgbToLinear((i - 0.5) / 255.0);
            var f = (float)exact;
            thresholds[i] = f < exact ? MathF.BitIncrement(f) : f;
        }

        return thresholds;
    }
}
