using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Engines;

/// <summary>
/// Default <see cref="IDocumentEngineRegistry"/>: an engine that claims the extension and accepts the header wins;
/// otherwise the first engine that accepts the header (content sniffing, e.g. a PNG saved as <c>.jpg</c>).
/// </summary>
public sealed class DocumentEngineRegistry : IDocumentEngineRegistry
{
    /// <summary>The number of leading bytes <see cref="ResolveFileAsync"/> reads for sniffing.</summary>
    public const int HeaderLength = 64;

    private readonly IDocumentEngine[] _engines;

    /// <summary>Initializes the registry.</summary>
    /// <param name="engines">The engines in priority order (typically all <see cref="IDocumentEngine"/> registrations).</param>
    public DocumentEngineRegistry(IEnumerable<IDocumentEngine> engines)
    {
        ArgumentNullException.ThrowIfNull(engines);
        _engines = engines.ToArray();
        if (Array.IndexOf(_engines, null) >= 0)
        {
            throw new ArgumentException("Engines must not contain null.", nameof(engines));
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<IDocumentEngine> Engines => _engines;

    /// <summary>Gets every claimed extension (lower-case, with a leading dot), sorted.</summary>
    public IReadOnlyList<string> AllExtensions
        => _engines.SelectMany(e => e.SupportedExtensions).Select(NormalizeExtension).Where(e => e.Length > 0)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    /// <summary>Normalizes an extension to lower-case with a leading dot ("PDF" → ".pdf"); empty stays empty.</summary>
    /// <param name="extension">The extension, with or without a dot.</param>
    /// <returns>The normalized extension.</returns>
    public static string NormalizeExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return string.Empty;
        }

        var trimmed = extension.Trim().ToLowerInvariant();
        return trimmed.StartsWith('.') ? trimmed : "." + trimmed;
    }

    /// <inheritdoc />
    public IDocumentEngine? Resolve(string path, ReadOnlySpan<byte> header)
    {
        ArgumentNullException.ThrowIfNull(path);
        var extension = NormalizeExtension(Path.GetExtension(path));
        foreach (var engine in _engines)
        {
            if (Claims(engine, extension) && engine.CanOpen(extension, header))
            {
                return engine;
            }
        }

        foreach (var engine in _engines)
        {
            if (!Claims(engine, extension) && engine.CanOpen(extension, header))
            {
                return engine;
            }
        }

        return null;
    }

    /// <summary>Returns whether any engine claims <paramref name="extension"/>.</summary>
    /// <param name="extension">The extension, with or without a dot.</param>
    /// <returns>Whether the extension is supported.</returns>
    public bool IsSupportedExtension(string extension)
    {
        var normalized = NormalizeExtension(extension);
        return normalized.Length > 0 && _engines.Any(e => Claims(e, normalized));
    }

    /// <summary>Returns the first engine producing <paramref name="kind"/>, or <see langword="null"/>.</summary>
    /// <param name="kind">The document kind.</param>
    /// <returns>The engine.</returns>
    public IDocumentEngine? GetEngine(DocumentKind kind) => _engines.FirstOrDefault(e => e.Kind == kind);

    /// <summary>Reads the first <see cref="HeaderLength"/> bytes of a file and resolves its engine.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The engine, or <see langword="null"/>.</returns>
    public async Task<IDocumentEngine?> ResolveFileAsync(string path, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var buffer = new byte[HeaderLength];
        var read = 0;
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
        await using (stream.ConfigureAwait(false))
        {
            while (read < buffer.Length)
            {
                var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0)
                {
                    break;
                }

                read += n;
            }
        }

        return Resolve(path, buffer.AsSpan(0, read));
    }

    private static bool Claims(IDocumentEngine engine, string normalizedExtension)
        => normalizedExtension.Length > 0
           && engine.SupportedExtensions.Any(e => string.Equals(NormalizeExtension(e), normalizedExtension, StringComparison.Ordinal));
}
