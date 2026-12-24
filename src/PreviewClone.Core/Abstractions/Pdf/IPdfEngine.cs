using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>The PDF document engine.</summary>
public interface IPdfEngine : IDocumentEngine
{
    /// <summary>Returns the engine handle of a PDF document opened by this engine.</summary>
    /// <param name="doc">The document.</param>
    /// <returns>The handle.</returns>
    /// <exception cref="ArgumentException">The document is not a PDF opened by this engine.</exception>
    /// <exception cref="ObjectDisposedException">The document has been disposed.</exception>
    IPdfDocumentHandle GetHandle(PreviewDocument doc);
}
