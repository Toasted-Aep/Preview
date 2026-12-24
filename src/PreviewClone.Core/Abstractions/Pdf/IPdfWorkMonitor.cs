namespace PreviewClone.Core.Abstractions.Pdf;

/// <summary>Whether the PDF engine responds.</summary>
public enum PdfWorkState
{
    /// <summary>It works or has nothing to do.</summary>
    Responding,

    /// <summary>One step has been running for a long time. Every other PDF waits for it.</summary>
    Slow,

    /// <summary>A file was given up because it did not respond. The other PDFs go on.</summary>
    Stopped,

    /// <summary>A file did not respond and PDFs cannot be shown any more until the app is started again.</summary>
    Unavailable,
}

/// <summary>What the PDF engine says about itself.</summary>
/// <param name="State">The state.</param>
/// <param name="FileName">The name of the file the state is about (<see langword="null"/> for a document without a file).</param>
public sealed record PdfWorkStatus(PdfWorkState State, string? FileName);

/// <summary>
/// Watches the PDF engine. All PDFs share one thread, and a damaged or hostile file can keep it busy without end; a native
/// call cannot be interrupted, only left behind.
/// </summary>
public interface IPdfWorkMonitor
{
    /// <summary>Raised on a thread-pool thread when <see cref="Status"/> has changed.</summary>
    event EventHandler? StatusChanged;

    /// <summary>Gets the state.</summary>
    PdfWorkStatus Status { get; }

    /// <summary>
    /// Gives up the file that is <see cref="PdfWorkState.Slow"/> right now instead of waiting on. Work on it fails with a
    /// <see cref="PdfNotRespondingException"/>; the other PDFs go on.
    /// </summary>
    /// <returns><see langword="false"/> when nothing is slow (any more).</returns>
    bool StopWaiting();
}

/// <summary>Work on a PDF failed because it, or another one before it, did not respond.</summary>
/// <param name="message">A message for the user.</param>
/// <param name="fileName">The name of the file that did not respond.</param>
public sealed class PdfNotRespondingException(string message, string? fileName) : IOException(message)
{
    /// <summary>Gets the name of the file that did not respond.</summary>
    public string? FileName { get; } = fileName;
}
