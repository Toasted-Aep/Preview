using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Engines;

/// <summary>A document engine (PDF, image, 3D) that opens files into <see cref="PreviewDocument"/>s.</summary>
public interface IDocumentEngine
{
    /// <summary>Gets the kind of documents this engine produces.</summary>
    DocumentKind Kind { get; }

    /// <summary>Gets the claimed file extensions, lower-case with a leading dot (e.g. <c>.pdf</c>).</summary>
    IReadOnlyCollection<string> SupportedExtensions { get; }

    /// <summary>Returns whether the engine can open a file with this extension and leading bytes.</summary>
    /// <param name="extension">The extension with a leading dot (any case), or empty.</param>
    /// <param name="header">The first bytes of the content (may be empty or shorter than requested).</param>
    /// <returns>Whether the engine can open it.</returns>
    bool CanOpen(string extension, ReadOnlySpan<byte> header);

    /// <summary>Opens a document.</summary>
    /// <param name="source">The content source.</param>
    /// <param name="options">Open options (password, persistence override).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The opened document (the engine sets payload, capabilities, metadata and its engine handle).</returns>
    /// <exception cref="PasswordRequiredException">The document is encrypted and no (or a wrong) password was given.</exception>
    Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct);
}
