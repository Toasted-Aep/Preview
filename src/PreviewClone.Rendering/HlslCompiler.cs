using PreviewClone.Rendering.Internal;
using Vortice.Dxc;

namespace PreviewClone.Rendering;

/// <summary>
/// The process-wide DXC compiler (Milestone 4 seam): compiles HLSL to signed DXIL for any Shader Model the bundled
/// <c>dxcompiler.dll</c> supports, including raytracing libraries (<c>lib_6_3</c>). Compilation is serialised with the canvas
/// shaders because the shared DXC instance is not documented as thread-safe; callers should cache the bytecode, which does
/// not depend on the device.
/// </summary>
public static class HlslCompiler
{
    /// <summary>Compiles one entry point.</summary>
    /// <param name="source">The HLSL source (includes must already be expanded).</param>
    /// <param name="stage">The shader stage.</param>
    /// <param name="entryPoint">The entry point.</param>
    /// <param name="shaderModel">The Shader Model (6.0 or later).</param>
    /// <param name="defines">Preprocessor defines (name → value, <see langword="null"/> value = <c>1</c>), or <see langword="null"/>.</param>
    /// <param name="fileName">The file name reported in diagnostics.</param>
    /// <returns>The signed DXIL container.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error or produced unsigned DXIL.</exception>
    public static byte[] Compile(
        string source,
        DxcShaderStage stage,
        string entryPoint,
        DxcShaderModel shaderModel,
        IReadOnlyDictionary<string, string?>? defines = null,
        string fileName = "shader.hlsl")
    {
        ArgumentException.ThrowIfNullOrEmpty(entryPoint);
        return ShaderCompiler.Compile(source, stage, entryPoint, shaderModel, defines, fileName);
    }

    /// <summary>
    /// Compiles a DXIL library (all exported entry points: raytracing shaders for a state object, Shader Model 6.3 or later).
    /// </summary>
    /// <param name="source">The HLSL source (includes must already be expanded).</param>
    /// <param name="shaderModel">The Shader Model (6.3 or later).</param>
    /// <param name="defines">Preprocessor defines, or <see langword="null"/>.</param>
    /// <param name="fileName">The file name reported in diagnostics.</param>
    /// <returns>The signed DXIL library container.</returns>
    /// <exception cref="ShaderCompilationException">DXC reported an error or produced unsigned DXIL.</exception>
    public static byte[] CompileLibrary(
        string source,
        DxcShaderModel shaderModel,
        IReadOnlyDictionary<string, string?>? defines = null,
        string fileName = "library.hlsl")
        => ShaderCompiler.Compile(source, DxcShaderStage.Library, string.Empty, shaderModel, defines, fileName);

    /// <summary>Returns whether bytes are a DXIL container signed by <c>dxil.dll</c> (Direct3D 12 rejects unsigned DXIL).</summary>
    /// <param name="container">The container bytes.</param>
    /// <returns>Whether the container is signed.</returns>
    public static bool IsSignedDxilContainer(ReadOnlySpan<byte> container) => ShaderCompiler.IsSignedDxilContainer(container);
}
