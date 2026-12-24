namespace PreviewClone.Core.Abstractions.Engines;

/// <summary>Chooses the engine for a file.</summary>
public interface IDocumentEngineRegistry
{
    /// <summary>Gets the registered engines in priority order.</summary>
    IReadOnlyList<IDocumentEngine> Engines { get; }

    /// <summary>Returns the engine for a file, or <see langword="null"/> when none can open it.</summary>
    /// <param name="path">The file path or name (only the extension is used).</param>
    /// <param name="header">The first bytes of the content.</param>
    /// <returns>The engine.</returns>
    IDocumentEngine? Resolve(string path, ReadOnlySpan<byte> header);
}
