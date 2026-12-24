using System.Collections.Concurrent;
using PreviewClone.Rendering;
using Vortice.Dxc;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// Loads the embedded HLSL sources (each prefixed with <c>Common.hlsli</c>) and compiles entry points with DXC through the
/// Rendering seam. Compiled DXIL is cached for the process: every renderer and device generation shares it.
/// </summary>
internal static class ShaderLibrary
{
    private static readonly ConcurrentDictionary<string, string> s_sources = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, byte[]> s_bytecode = new(StringComparer.Ordinal);

    /// <summary>Gets the DXIL of one entry point.</summary>
    /// <param name="file">The shader file name (for example <c>Mesh.hlsl</c>).</param>
    /// <param name="entryPoint">The entry point.</param>
    /// <param name="stage">The stage.</param>
    /// <param name="define">An optional define (set to 1), or <see langword="null"/>.</param>
    /// <returns>The signed DXIL container.</returns>
    public static byte[] Get(string file, string entryPoint, DxcShaderStage stage, string? define = null)
    {
        var key = $"{file}|{entryPoint}|{stage}|{define}";
        return s_bytecode.GetOrAdd(key, _ =>
        {
            var source = s_sources.GetOrAdd(file, static f => Load("Common.hlsli") + "\n#line 1 \"" + f + "\"\n" + Load(f));
            var defines = define is null ? null : new Dictionary<string, string?> { [define] = null };
            return HlslCompiler.Compile(source, stage, entryPoint, DxcShaderModel.Model6_0, defines, file);
        });
    }

    private static string Load(string name)
    {
        var assembly = typeof(ShaderLibrary).Assembly;
        var resource = assembly.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("." + name, StringComparison.Ordinal))
                       ?? throw new InvalidOperationException($"The shader resource '{name}' is missing from {assembly.GetName().Name}.");
        using var stream = assembly.GetManifestResourceStream(resource)!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
