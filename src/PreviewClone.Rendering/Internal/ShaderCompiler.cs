using System.Reflection;
using Vortice.Dxc;

namespace PreviewClone.Rendering.Internal;

/// <summary>Compiled shader bytecode of the embedded canvas shaders (device-independent, compiled once per process).</summary>
/// <param name="CompositeVertexShader">The composite (tile quad) vertex shader.</param>
/// <param name="CompositePixelShader">The composite pixel shader.</param>
/// <param name="PresentVertexShader">The present (full-screen triangle) vertex shader.</param>
/// <param name="PresentPixelShader">The present pixel shader.</param>
internal sealed record CanvasShaderSet(
    byte[] CompositeVertexShader,
    byte[] CompositePixelShader,
    byte[] PresentVertexShader,
    byte[] PresentPixelShader);

/// <summary>Compiled shader bytecode of the embedded image compute shaders (<c>ImageCompute.hlsl</c>).</summary>
/// <param name="AdjustComputeShader">The adjustment / gain-map bake compute shader (<c>CSAdjust</c>).</param>
/// <param name="HistogramComputeShader">The histogram compute shader (<c>CSHistogram</c>).</param>
internal sealed record ImageComputeShaderSet(byte[] AdjustComputeShader, byte[] HistogramComputeShader);

/// <summary>Compiled shader bytecode of the embedded Liquid Glass shaders (<c>Glass.hlsl</c>).</summary>
/// <param name="FullscreenVertexShader">The full-screen triangle vertex shader (pyramid and luminance passes).</param>
/// <param name="QuadVertexShader">The canvas-pixel quad vertex shader (band and capsule passes).</param>
/// <param name="DownsamplePixelShader">The dual-Kawase downsample pixel shader.</param>
/// <param name="UpsamplePixelShader">The dual-Kawase upsample pixel shader.</param>
/// <param name="LuminancePixelShader">The per-capsule average luminance pixel shader.</param>
/// <param name="BandPixelShader">The scroll-edge separation band pixel shader.</param>
/// <param name="CapsulePixelShader">The capsule refraction pixel shader.</param>
internal sealed record GlassShaderSet(
    byte[] FullscreenVertexShader,
    byte[] QuadVertexShader,
    byte[] DownsamplePixelShader,
    byte[] UpsamplePixelShader,
    byte[] LuminancePixelShader,
    byte[] BandPixelShader,
    byte[] CapsulePixelShader);

/// <summary>
/// Compiles the embedded HLSL with DXC to Shader Model 6.0 DXIL at runtime.
/// </summary>
/// <remarks>
/// <para><c>Vortice.Dxc</c> 3.8.3 depends on <c>Vortice.Dxc.Native</c> 1.0.5, which ships <c>dxcompiler.dll</c> and
/// <c>dxil.dll</c> for win-x64 and win-arm64 (plus linux-x64) under <c>runtimes/&lt;rid&gt;/native</c>; Vortice's import
/// resolver loads them from there, so no FXC / Shader Model 5.1 fallback is needed. <c>dxil.dll</c> is loaded explicitly
/// before compiling because it validates and signs the DXIL container; Direct3D 12 rejects unsigned DXIL.</para>
/// <para>The shared DXC compiler instance is not documented as thread-safe, so compilation is serialised; the result is
/// cached for the lifetime of the process (bytecode does not depend on the device).</para>
/// </remarks>
internal static class ShaderCompiler
{
    /// <summary>The manifest name of the embedded canvas shader source.</summary>
    public const string CanvasShaderResourceName = "PreviewClone.Rendering.Shaders.Canvas.hlsl";

    /// <summary>The manifest name of the embedded image compute shader source.</summary>
    public const string ImageComputeShaderResourceName = "PreviewClone.Rendering.Shaders.ImageCompute.hlsl";

    /// <summary>The manifest name of the embedded Liquid Glass shader source.</summary>
    public const string GlassShaderResourceName = "PreviewClone.Rendering.Shaders.Glass.hlsl";

    private const string ResourcePrefix = "PreviewClone.Rendering.Shaders.";

    private static readonly Lock s_lock = new();
    private static CanvasShaderSet? s_canvasShaders;
    private static ImageComputeShaderSet? s_imageComputeShaders;
    private static GlassShaderSet? s_glassShaders;
    private static bool s_dxilLoaded;

    /// <summary>Gets the compiled Liquid Glass shaders, compiling them on first use.</summary>
    /// <returns>The shader set.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error.</exception>
    public static GlassShaderSet GetGlassShaders()
    {
        var cached = Volatile.Read(ref s_glassShaders);
        if (cached is not null)
        {
            return cached;
        }

        lock (s_lock)
        {
            if (s_glassShaders is null)
            {
                const string file = "Glass.hlsl";
                var source = LoadEmbeddedSource(GlassShaderResourceName);
                s_glassShaders = new GlassShaderSet(
                    Compile(source, DxcShaderStage.Vertex, "VSFullscreen", file),
                    Compile(source, DxcShaderStage.Vertex, "VSQuad", file),
                    Compile(source, DxcShaderStage.Pixel, "PSDown", file),
                    Compile(source, DxcShaderStage.Pixel, "PSUp", file),
                    Compile(source, DxcShaderStage.Pixel, "PSLuminance", file),
                    Compile(source, DxcShaderStage.Pixel, "PSBand", file),
                    Compile(source, DxcShaderStage.Pixel, "PSCapsule", file));
            }

            return s_glassShaders;
        }
    }

    /// <summary>Gets the compiled image compute shaders, compiling them on first use.</summary>
    /// <returns>The shader set.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error.</exception>
    public static ImageComputeShaderSet GetImageComputeShaders()
    {
        var cached = Volatile.Read(ref s_imageComputeShaders);
        if (cached is not null)
        {
            return cached;
        }

        lock (s_lock)
        {
            if (s_imageComputeShaders is null)
            {
                var source = LoadEmbeddedSource(ImageComputeShaderResourceName);
                s_imageComputeShaders = new ImageComputeShaderSet(
                    Compile(source, DxcShaderStage.Compute, "CSAdjust", "ImageCompute.hlsl"),
                    Compile("#define PREVIEWCLONE_HISTOGRAM 1\n" + source, DxcShaderStage.Compute, "CSHistogram", "ImageCompute.hlsl"));
            }

            return s_imageComputeShaders;
        }
    }

    /// <summary>Gets the compiled canvas shaders, compiling them on first use.</summary>
    /// <returns>The shader set.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error.</exception>
    public static CanvasShaderSet GetCanvasShaders()
    {
        var cached = Volatile.Read(ref s_canvasShaders);
        if (cached is not null)
        {
            return cached;
        }

        lock (s_lock)
        {
            if (s_canvasShaders is null)
            {
                var source = LoadEmbeddedSource(CanvasShaderResourceName);
                s_canvasShaders = new CanvasShaderSet(
                    Compile(source, DxcShaderStage.Vertex, "VSComposite"),
                    Compile(source, DxcShaderStage.Pixel, "PSComposite"),
                    Compile(source, DxcShaderStage.Vertex, "VSPresent"),
                    Compile(source, DxcShaderStage.Pixel, "PSPresent"));
            }

            return s_canvasShaders;
        }
    }

    /// <summary>Compiles one entry point to Shader Model 6.0 DXIL.</summary>
    /// <param name="source">The HLSL source.</param>
    /// <param name="stage">The shader stage.</param>
    /// <param name="entryPoint">The entry point.</param>
    /// <param name="fileName">The file name reported in diagnostics.</param>
    /// <returns>The signed DXIL container.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error.</exception>
    public static byte[] Compile(string source, DxcShaderStage stage, string entryPoint, string fileName = "Canvas.hlsl")
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPoint);
        return Compile(source, stage, entryPoint, DxcShaderModel.Model6_0, null, fileName);
    }

    /// <summary>Compiles one entry point (or a whole library when <paramref name="stage"/> is <see cref="DxcShaderStage.Library"/>).</summary>
    /// <param name="source">The HLSL source.</param>
    /// <param name="stage">The shader stage.</param>
    /// <param name="entryPoint">The entry point (ignored and may be empty for libraries).</param>
    /// <param name="shaderModel">The Shader Model.</param>
    /// <param name="defines">Preprocessor defines (a <see langword="null"/> value defines the name as <c>1</c>), or <see langword="null"/>.</param>
    /// <param name="fileName">The file name reported in diagnostics.</param>
    /// <returns>The signed DXIL container.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error.</exception>
    public static byte[] Compile(
        string source,
        DxcShaderStage stage,
        string entryPoint,
        DxcShaderModel shaderModel,
        IReadOnlyDictionary<string, string?>? defines,
        string fileName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(entryPoint);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        if (stage != DxcShaderStage.Library && entryPoint.Length == 0)
        {
            throw new ArgumentException("An entry point is required for non-library shaders.", nameof(entryPoint));
        }

        var dxcDefines = defines?.Select(static d => new DxcDefine { Name = d.Key, Value = d.Value ?? "1" }).ToArray();
        lock (s_lock)
        {
            EnsureDxilLoaded();
            var options = new DxcCompilerOptions
            {
                ShaderModel = shaderModel,
                OptimizationLevel = 3,
                WarningsAreErrors = false,
            };

            using var result = DxcCompiler.Compile(stage, source, entryPoint, options, fileName: fileName, defines: dxcDefines);
            var status = result.GetStatus();
            if (status.Failure)
            {
                throw new ShaderCompilationException(entryPoint, result.GetErrors() ?? DxgiErrors.Describe(status));
            }

            var bytecode = result.GetObjectBytecodeArray();
            if (bytecode.Length == 0)
            {
                throw new ShaderCompilationException(entryPoint, "DXC produced no bytecode.");
            }

            if (!IsSignedDxilContainer(bytecode))
            {
                throw new ShaderCompilationException(entryPoint, "DXC produced an unsigned DXIL container (dxil.dll could not be loaded).");
            }

            return bytecode;
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="container"/> is a DXBC/DXIL container whose 16-byte digest is
    /// set (dxil.dll validated and signed it).
    /// </summary>
    /// <param name="container">The container bytes.</param>
    /// <returns>Whether the container is signed.</returns>
    public static bool IsSignedDxilContainer(ReadOnlySpan<byte> container)
    {
        if (container.Length < 20 || container[0] != (byte)'D' || container[1] != (byte)'X' || container[2] != (byte)'B' || container[3] != (byte)'C')
        {
            return false;
        }

        return container.Slice(4, 16).IndexOfAnyExcept((byte)0) >= 0;
    }

    private static void EnsureDxilLoaded()
    {
        if (!s_dxilLoaded)
        {
            Dxc.LoadDxil();
            s_dxilLoaded = true;
        }
    }

    /// <summary>
    /// Loads an embedded shader and expands <c>#include "Name"</c> lines with the embedded <c>Shaders/Name</c> resource
    /// (DXC runs without an include handler). Each file is included at most once.
    /// </summary>
    /// <param name="resourceName">The manifest resource name.</param>
    /// <returns>The expanded source.</returns>
    internal static string LoadEmbeddedSource(string resourceName)
    {
        var builder = new System.Text.StringBuilder();
        AppendExpanded(resourceName, builder, new HashSet<string>(StringComparer.Ordinal));
        return builder.ToString();
    }

    private static void AppendExpanded(string resourceName, System.Text.StringBuilder builder, HashSet<string> included)
    {
        if (!included.Add(resourceName))
        {
            return;
        }

        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(resourceName)
            ?? throw new InvalidOperationException($"Embedded shader '{resourceName}' is missing.");
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("#include \"", StringComparison.Ordinal))
            {
                var end = trimmed.IndexOf('"', 10);
                if (end > 10)
                {
                    AppendExpanded(ResourcePrefix + trimmed[10..end], builder, included);
                    continue;
                }
            }

            builder.Append(line).Append('\n');
        }
    }
}
