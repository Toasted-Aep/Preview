using System.Numerics;
using System.Runtime.InteropServices;
using Vortice.Dxc;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Internal;

/// <summary>The 12 root constants (48 bytes) of one highlight draw (<c>DrawConstants</c> in <c>Highlight.hlsl</c>).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HighlightDrawConstants
{
    /// <summary>Screen pass: the item rectangle in canvas pixels (x0, y0, x1, y1).</summary>
    public Vector4 Rect;

    /// <summary>Screen pass: the sRGB-encoded colour premultiplied by the effective alpha (rgb; w unused).</summary>
    public Vector4 Source;

    /// <summary>The canvas size in pixels.</summary>
    public Vector2 CanvasSize;

    /// <summary>Mask pass: the index of the group's first quad in the quad buffer.</summary>
    public uint FirstQuad;

    /// <summary>Unused padding.</summary>
    public uint Reserved;
}

/// <summary>One convex quad in canvas pixels (<c>HighlightQuad</c> in <c>Highlight.hlsl</c>, 32 bytes).</summary>
[StructLayout(LayoutKind.Sequential)]
internal struct HighlightQuadData
{
    /// <summary>The first corner.</summary>
    public Vector2 P0;

    /// <summary>The second corner.</summary>
    public Vector2 P1;

    /// <summary>The third corner.</summary>
    public Vector2 P2;

    /// <summary>The fourth corner.</summary>
    public Vector2 P3;
}

/// <summary>Compiled shader bytecode of the embedded highlight shaders (<c>Highlight.hlsl</c>).</summary>
/// <param name="MaskVertexShader">The quad bounding-box vertex shader of the coverage pass.</param>
/// <param name="MaskPixelShader">The 16-sample coverage mask pixel shader.</param>
/// <param name="RectVertexShader">The item rectangle vertex shader of the screen pass.</param>
/// <param name="ScreenPixelShader">The display-referred screen blend pixel shader.</param>
internal sealed record HighlightShaderSet(byte[] MaskVertexShader, byte[] MaskPixelShader, byte[] RectVertexShader, byte[] ScreenPixelShader);

/// <summary>
/// The root signature and pipeline states of the dark-aware highlight screen pass (<c>Highlight.hlsl</c>): 12 root constants
/// (b0), a root SRV with the frame's quad buffer (t0) and a two-SRV descriptor table (t1 coverage mask, t2 canvas copy); a
/// logic-op OR PSO writing 16-sample coverage masks into an <see cref="MaskFormat"/> target and an opaque PSO writing the
/// screen-blended result into the FP16 canvas.
/// </summary>
internal sealed class HighlightPipeline : IDisposable
{
    /// <summary>The root parameter index of the root constants.</summary>
    public const uint RootConstantsParameter = 0;

    /// <summary>The root parameter index of the quad buffer root SRV (t0).</summary>
    public const uint QuadsParameter = 1;

    /// <summary>The root parameter index of the mask/copy SRV table (t1, t2).</summary>
    public const uint TexturesParameter = 2;

    /// <summary>The number of 32-bit root constants.</summary>
    public const uint RootConstantCount = 12;

    /// <summary>The coverage mask format (16 sample bits per pixel).</summary>
    public const Format MaskFormat = Format.R16_UInt;

    /// <summary>The manifest name of the embedded highlight shader source.</summary>
    public const string ShaderResourceName = "PreviewClone.Rendering.Shaders.Highlight.hlsl";

    private static readonly Lock s_lock = new();
    private static HighlightShaderSet? s_shaders;

    /// <summary>Creates the root signature and pipeline states.</summary>
    /// <param name="device">The device.</param>
    public HighlightPipeline(ID3D12Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        var shaders = GetShaders();
        var parameters = new[]
        {
            new RootParameter1(new RootConstants(0, 0, RootConstantCount), ShaderVisibility.All),
            new RootParameter1(RootParameterType.ShaderResourceView, new RootDescriptor1(0, 0, RootDescriptorFlags.None), ShaderVisibility.All),
            new RootParameter1(
                new RootDescriptorTable1([new DescriptorRange1(DescriptorRangeType.ShaderResourceView, 2, 1, 0, 0, DescriptorRangeFlags.DataVolatile)]),
                ShaderVisibility.Pixel),
        };
        var flags = RootSignatureFlags.DenyHullShaderRootAccess
                    | RootSignatureFlags.DenyDomainShaderRootAccess
                    | RootSignatureFlags.DenyGeometryShaderRootAccess;
        var rootDescription = new VersionedRootSignatureDescription(new RootSignatureDescription1(flags, parameters, []));
        RootSignature = device.CreateRootSignature(in rootDescription);
        try
        {
            RootSignature.Name = "PreviewClone highlight root signature";
            var or = BlendDescription.Opaque;
            or.RenderTarget[0] = new RenderTargetBlendDescription
            {
                BlendEnable = false,
                LogicOpEnable = true,
                SourceBlend = Blend.One,
                DestinationBlend = Blend.Zero,
                BlendOperation = BlendOperation.Add,
                SourceBlendAlpha = Blend.One,
                DestinationBlendAlpha = Blend.Zero,
                BlendOperationAlpha = BlendOperation.Add,
                LogicOp = LogicOp.Or,
                RenderTargetWriteMask = ColorWriteEnable.All,
            };
            MaskPipeline = Create(device, shaders.MaskVertexShader, shaders.MaskPixelShader, MaskFormat, or, "coverage mask");
            ScreenPipeline = Create(device, shaders.RectVertexShader, shaders.ScreenPixelShader, CanvasPipeline.CanvasFormat, BlendDescription.Opaque, "screen");
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the root signature.</summary>
    public ID3D12RootSignature RootSignature { get; }

    /// <summary>Gets the coverage mask PSO (logic op OR into <see cref="MaskFormat"/>).</summary>
    public ID3D12PipelineState MaskPipeline { get; } = null!;

    /// <summary>Gets the screen PSO (opaque into the canvas).</summary>
    public ID3D12PipelineState ScreenPipeline { get; } = null!;

    /// <summary>Returns whether the device supports the output-merger logic ops the coverage pass needs.</summary>
    /// <param name="device">The device.</param>
    /// <returns><see langword="true"/> when highlight layers can be composited.</returns>
    public static bool IsSupported(ID3D12Device device)
    {
        ArgumentNullException.ThrowIfNull(device);
        return device.Options.OutputMergerLogicOp;
    }

    /// <summary>Gets the compiled highlight shaders, compiling them on first use (cached for the process).</summary>
    /// <returns>The shader set.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error.</exception>
    public static HighlightShaderSet GetShaders()
    {
        var cached = Volatile.Read(ref s_shaders);
        if (cached is not null)
        {
            return cached;
        }

        lock (s_lock)
        {
            if (s_shaders is null)
            {
                const string file = "Highlight.hlsl";
                var source = ShaderCompiler.LoadEmbeddedSource(ShaderResourceName);
                s_shaders = new HighlightShaderSet(
                    ShaderCompiler.Compile(source, DxcShaderStage.Vertex, "VSMask", file),
                    ShaderCompiler.Compile(source, DxcShaderStage.Pixel, "PSMask", file),
                    ShaderCompiler.Compile(source, DxcShaderStage.Vertex, "VSRect", file),
                    ShaderCompiler.Compile(source, DxcShaderStage.Pixel, "PSScreen", file));
            }

            return s_shaders;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        MaskPipeline?.Dispose();
        ScreenPipeline?.Dispose();
        RootSignature?.Dispose();
    }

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
        pipeline.Name = $"PreviewClone highlight {name} PSO";
        return pipeline;
    }
}
