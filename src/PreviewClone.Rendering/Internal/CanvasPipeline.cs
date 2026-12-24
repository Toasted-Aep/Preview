using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Internal;

/// <summary>How the composite pixel shader interprets the bound source (values match <c>Canvas.hlsl</c>).</summary>
internal enum CompositeMode : uint
{
    /// <summary>8-bit BGRA, sRGB-encoded, premultiplied alpha.</summary>
    BgraPremultipliedSrgb = 0,

    /// <summary>8-bit BGRA or 16-bit integer RGBA, sRGB-encoded, straight alpha.</summary>
    BgraStraightSrgb = 1,

    /// <summary>FP16 linear scRGB, premultiplied alpha.</summary>
    LinearPremultiplied = 2,

    /// <summary>8-bit or 16-bit integer gray in the red channel, sRGB-encoded, opaque.</summary>
    GraySrgb = 3,

    /// <summary>A solid linear premultiplied colour (no texture read).</summary>
    Solid = 4,
}

/// <summary>How the present pass converts the canvas for the swap chain (values match <c>Canvas.hlsl</c>).</summary>
internal enum PresentMode : uint
{
    /// <summary>FP16 scRGB swap chain: soft-knee tone-map to the headroom, then scale SDR white to SdrWhiteNits / 80.</summary>
    ScRgb = 0,

    /// <summary>8-bit swap chain: tone-map to 1.0 (a clamp), then apply the linear → sRGB transfer.</summary>
    EncodeSrgb = 1,
}

/// <summary>The 16 root constants (64 bytes) shared by the composite and present passes (<c>DrawConstants</c> in HLSL).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct DrawConstants
{
    /// <summary>xy = quad origin (NDC), zw = NDC vector along u.</summary>
    public Vector4 OriginAxisU;

    /// <summary>xy = NDC vector along v, z = opacity, w = mode bits.</summary>
    public Vector4 AxisVOpacityMode;

    /// <summary>xy = UV origin, zw = UV extent.</summary>
    public Vector4 UvRect;

    /// <summary>Linear premultiplied solid colour.</summary>
    public Vector4 SolidColor;

    /// <summary>The mode bit that routes a tile through the colour pipeline (reads the root CBV <c>b1</c>).</summary>
    public const uint ColorPipelineBit = 0x100;

    /// <summary>Encodes a mode value into the float slot that the shader reads with <c>asuint</c>.</summary>
    /// <param name="mode">The mode.</param>
    /// <returns>The float carrying the mode bits.</returns>
    public static float ModeBits(uint mode) => BitConverter.UInt32BitsToSingle(mode);
}

/// <summary>
/// The root signature and pipeline states of one canvas renderer: root constants for the transform (b0), three one-SRV
/// descriptor tables (t0 tile, t1 gain map, t2 photo mask), a root CBV with the tile's <see cref="ColorParams"/> (b1) and a
/// static linear/clamp sampler (s0); a composite PSO drawing premultiplied quads into the FP16 canvas and present PSOs
/// tone-mapping the canvas into the FP16 scRGB or BGRA8 swap chain.
/// </summary>
internal sealed class CanvasPipeline : IDisposable
{
    /// <summary>The root parameter index of the root constants.</summary>
    public const uint RootConstantsParameter = 0;

    /// <summary>The root parameter index of the source (tile / canvas) SRV descriptor table (t0).</summary>
    public const uint SourceTableParameter = 1;

    /// <summary>The root parameter index of the gain-map SRV descriptor table (t1).</summary>
    public const uint GainMapTableParameter = 2;

    /// <summary>The root parameter index of the photo-mask SRV descriptor table (t2).</summary>
    public const uint PhotoMaskTableParameter = 3;

    /// <summary>The root parameter index of the colour-parameters root CBV (b1).</summary>
    public const uint ColorConstantsParameter = 4;

    /// <summary>The allocation size of one colour-parameters constant buffer (CBV alignment).</summary>
    public const int ColorConstantsAllocationBytes = 256;

    /// <summary>The number of 32-bit root constants.</summary>
    public const uint RootConstantCount = 16;

    /// <summary>The canvas (composite render target) format.</summary>
    public const Format CanvasFormat = Format.R16G16B16A16_Float;

    /// <summary>The 8-bit swap chain format (<see cref="Vortice.DXGI.Format.B8G8R8A8_UNorm"/>).</summary>
    public const Format Sdr8PresentFormat = Format.B8G8R8A8_UNorm;

    /// <summary>The FP16 scRGB swap chain format (<see cref="Vortice.DXGI.Format.R16G16B16A16_Float"/>).</summary>
    public const Format ScRgbPresentFormat = Format.R16G16B16A16_Float;

    /// <summary>Creates the root signature and pipeline states.</summary>
    /// <param name="device">The device.</param>
    /// <param name="shaders">The compiled shaders.</param>
    public CanvasPipeline(ID3D12Device device, CanvasShaderSet shaders)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(shaders);

        var parameters = new[]
        {
            new RootParameter1(new RootConstants(0, 0, RootConstantCount), ShaderVisibility.All),
            SrvTable(0),
            SrvTable(1),
            SrvTable(2),
            new RootParameter1(RootParameterType.ConstantBufferView, new RootDescriptor1(1, 0, RootDescriptorFlags.None), ShaderVisibility.Pixel),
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

        ID3D12PipelineState? composite = null;
        ID3D12PipelineState? presentScRgb = null;
        RootSignature = device.CreateRootSignature(in rootDescription);
        try
        {
            RootSignature.Name = "PreviewClone canvas root signature";
            composite = device.CreateGraphicsPipelineState(CreateDescription(
                RootSignature,
                shaders.CompositeVertexShader,
                shaders.CompositePixelShader,
                CanvasFormat,
                new BlendDescription(Blend.One, Blend.InverseSourceAlpha, Blend.One, Blend.InverseSourceAlpha)));
            composite.Name = "PreviewClone canvas composite PSO";
            presentScRgb = device.CreateGraphicsPipelineState(CreateDescription(
                RootSignature,
                shaders.PresentVertexShader,
                shaders.PresentPixelShader,
                ScRgbPresentFormat,
                BlendDescription.Opaque));
            presentScRgb.Name = "PreviewClone canvas present PSO (FP16 scRGB)";
            PresentSdr8Pipeline = device.CreateGraphicsPipelineState(CreateDescription(
                RootSignature,
                shaders.PresentVertexShader,
                shaders.PresentPixelShader,
                Sdr8PresentFormat,
                BlendDescription.Opaque));
            PresentSdr8Pipeline.Name = "PreviewClone canvas present PSO (BGRA8)";
            CompositePipeline = composite;
            PresentScRgbPipeline = presentScRgb;
        }
        catch
        {
            presentScRgb?.Dispose();
            composite?.Dispose();
            RootSignature.Dispose();
            throw;
        }
    }

    /// <summary>Gets the shared root signature.</summary>
    public ID3D12RootSignature RootSignature { get; }

    /// <summary>Gets the composite PSO (premultiplied-alpha blending into the FP16 canvas).</summary>
    public ID3D12PipelineState CompositePipeline { get; }

    /// <summary>Gets the present PSO writing an FP16 scRGB swap chain.</summary>
    public ID3D12PipelineState PresentScRgbPipeline { get; }

    /// <summary>Gets the present PSO writing a BGRA8 swap chain.</summary>
    public ID3D12PipelineState PresentSdr8Pipeline { get; }

    /// <inheritdoc />
    public void Dispose()
    {
        PresentSdr8Pipeline.Dispose();
        PresentScRgbPipeline.Dispose();
        CompositePipeline.Dispose();
        RootSignature.Dispose();
    }

    private static RootParameter1 SrvTable(uint register)
        => new(
            new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 1, register, 0, 0, DescriptorRangeFlags.None)]),
            ShaderVisibility.Pixel);

    private static GraphicsPipelineStateDescription CreateDescription(
        ID3D12RootSignature rootSignature,
        byte[] vertexShader,
        byte[] pixelShader,
        Format renderTargetFormat,
        BlendDescription blend)
        => new()
        {
            RootSignature = rootSignature,
            VertexShader = vertexShader,
            PixelShader = pixelShader,
            InputLayout = new InputLayoutDescription(),
            BlendState = blend,
            SampleMask = uint.MaxValue,
            RasterizerState = RasterizerDescription.CullNone,
            DepthStencilState = DepthStencilDescription.None,
            PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            RenderTargetFormats = [renderTargetFormat],
            DepthStencilFormat = Format.Unknown,
            SampleDescription = new SampleDescription(1, 0),
        };
}
