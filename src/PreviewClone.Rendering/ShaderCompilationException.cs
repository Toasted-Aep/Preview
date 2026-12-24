namespace PreviewClone.Rendering;

/// <summary>Thrown when the runtime HLSL → DXIL compilation of an embedded shader fails.</summary>
public sealed class ShaderCompilationException : Exception
{
    /// <summary>Initializes a new instance.</summary>
    /// <param name="entryPoint">The shader entry point that failed.</param>
    /// <param name="diagnostics">The compiler output.</param>
    public ShaderCompilationException(string entryPoint, string diagnostics)
        : base($"Compiling shader entry point '{entryPoint}' failed: {diagnostics}")
    {
        EntryPoint = entryPoint;
        Diagnostics = diagnostics;
    }

    /// <summary>Gets the shader entry point that failed.</summary>
    public string EntryPoint { get; }

    /// <summary>Gets the compiler diagnostics.</summary>
    public string Diagnostics { get; }
}
