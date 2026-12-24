using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Internal;

/// <summary>The 8 root constants (32 bytes) of one glass draw (<c>DrawConstants</c> in <c>Glass.hlsl</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct GlassDrawConstants
{
    /// <summary>Quad passes: the quad in canvas pixels (x0, y0, x1, y1).</summary>
    public Vector4 QuadRect;

    /// <summary>The source pyramid level.</summary>
    public uint SourceLevel;

    /// <summary>The capsule index (capsule and luminance passes).</summary>
    public uint CapsuleIndex;

    /// <summary>The up pass blend factor as float bits (1 = pure upsample).</summary>
    public uint BlendBits;

    /// <summary>Unused padding.</summary>
    public uint Reserved;
}

/// <summary>
/// The root signature and pipeline states of the Liquid Glass pass (<c>Glass.hlsl</c>): 8 root constants (b0), three one-SRV
/// descriptor tables (t0 primary, t1 secondary, t2 capsule luminance), a root CBV with the frame block (b1) and a static
/// linear/clamp sampler (s0); opaque PSOs for the FP16 pyramid and the R32 luminance texture, and premultiplied-over PSOs for
/// the band and capsule quads drawn into the canvas.
/// </summary>
internal sealed class GlassPipeline : IDisposable
{
    /// <summary>The root parameter index of the root constants.</summary>
    public const uint RootConstantsParameter = 0;

    /// <summary>The root parameter index of the primary SRV table (t0).</summary>
    public const uint PrimaryTableParameter = 1;

    /// <summary>The root parameter index of the secondary SRV table (t1).</summary>
    public const uint SecondaryTableParameter = 2;

    /// <summary>The root parameter index of the capsule luminance SRV table (t2).</summary>
    public const uint LuminanceTableParameter = 3;

    /// <summary>The root parameter index of the frame constants root CBV (b1).</summary>
    public const uint FrameConstantsParameter = 4;

    /// <summary>The number of 32-bit root constants.</summary>
    public const uint RootConstantCount = 8;

    /// <summary>The pyramid texture format (same as the canvas).</summary>
    public const Format PyramidFormat = CanvasPipeline.CanvasFormat;

    /// <summary>The per-capsule luminance texture format.</summary>
    public const Format LuminanceFormat = Format.R32_Float;

    private readonly List<ID3D12PipelineState> _owned = [];

    /// <summary>Creates the root signature and pipeline states.</summary>
    /// <param name="device">The device.</param>
    /// <param name="shaders">The compiled glass shaders.</param>
    public GlassPipeline(ID3D12Device device, GlassShaderSet shaders)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(shaders);

        var parameters = new[]
        {
            new RootParameter1(new RootConstants(0, 0, RootConstantCount), ShaderVisibility.All),
            SrvTable(0),
            SrvTable(1),
            SrvTable(2),
            new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0, RootDescriptorFlags.None), ShaderVisibility.All),
        };
        var samplers = new[]
        {
            new StaticSamplerDescription(
                0,
                Filter.MinMagMipLinear,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                TextureAddressMode.Clamp,
                0f,
                1,
                ComparisonFunction.Never,
                StaticBorderColor.TransparentBlack,
                0f,
                float.MaxValue,
                ShaderVisibility.Pixel,
                0),
        };
        var flags = RootSignatureFlags.DenyHullShaderRootAccess
                    | RootSignatureFlags.DenyDomainShaderRootAccess
                    | RootSignatureFlags.DenyGeometryShaderRootAccess;
        var rootDescription = new VersionedRootSignatureDescription(new RootSignatureDescription1(flags, parameters, samplers));
        RootSignature = device.CreateRootSignature(in rootDescription);
        try
        {
            RootSignature.Name = "PreviewClone glass root signature";
            var over = new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha);
            DownsamplePipeline = Create(device, shaders.FullscreenVertexShader, shaders.DownsamplePixelShader, PyramidFormat, BlendDescription.Opaque, "downsample");
            UpsamplePipeline = Create(device, shaders.FullscreenVertexShader, shaders.UpsamplePixelShader, PyramidFormat, BlendDescription.Opaque, "upsample");
            LuminancePipeline = Create(device, shaders.FullscreenVertexShader, shaders.LuminancePixelShader, LuminanceFormat, BlendDescription.Opaque, "luminance");
            BandPipeline = Create(device, shaders.QuadVertexShader, shaders.BandPixelShader, CanvasPipeline.CanvasFormat, over, "scroll-edge band");
            CapsulePipeline = Create(device, shaders.QuadVertexShader, shaders.CapsulePixelShader, CanvasPipeline.CanvasFormat, over, "capsule");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the root signature.</summary>
    public ID3D12RootSignature RootSignature { get; }

    /// <summary>Gets the dual-Kawase downsample PSO.</summary>
    public ID3D12PipelineState DownsamplePipeline { get; } = null!;

    /// <summary>Gets the dual-Kawase upsample PSO.</summary>
    public ID3D12PipelineState UpsamplePipeline { get; } = null!;

    /// <summary>Gets the per-capsule luminance PSO.</summary>
    public ID3D12PipelineState LuminancePipeline { get; } = null!;

    /// <summary>Gets the scroll-edge band PSO (premultiplied over the canvas).</summary>
    public ID3D12PipelineState BandPipeline { get; } = null!;

    /// <summary>Gets the capsule PSO (premultiplied over the canvas).</summary>
    public ID3D12PipelineState CapsulePipeline { get; } = null!;

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var pipeline in _owned)
        {
            pipeline.Dispose();
        }

        _owned.Clear();
        RootSignature.Dispose();
    }

    private static RootParameter1 SrvTable(uint register)
        => new(
            new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, register, 0, 0, DescriptorRangeFlags.None)]),
            ShaderVisibility.Pixel);

    private ID3D12PipelineState Create(ID3D12Device device, byte[] vertexShader, byte[] pixelShader, Format format, BlendDescription blend, string name)
    {
        var description = new GraphicsPipelineStateDescription
        {
            RootSignature = RootSignature,
            VertexShader = vertexShader,
            PixelShader = pixelShader,
            InputLayout = new InputLayoutDescription(),
            BlendState = blend,
            SampleMask = uint.MaxValue,
            RasterizerState = RasterizerDescription.CullNone,
            DepthStencilState = DepthStencilDescription.None,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [format],
            DepthStencilFormat = Format.Unknown,
            SampleDescription = new SampleDescription(1, 0),
        };
        var pipeline = device.CreateGraphicsPipelineState(description);
        pipeline.Name = $"PreviewClone glass {name} PSO";
        _owned.Add(pipeline);
        return pipeline;
    }
}
