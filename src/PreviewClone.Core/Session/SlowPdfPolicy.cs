using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Session;

/// <summary>
/// What closing a window does about a PDF that keeps every other PDF waiting (<see cref="PdfWorkState.Slow"/>). The PDF may be
/// damaged and never finish, or be healthy and only need long for a large page. Giving it up lets the window ask about and save
/// the others at once, but loses what was changed in it; so that is done without the user only when nothing can be lost.
/// Otherwise the window waits, and the notice with its Stop button leaves the choice to the user.
/// </summary>
public static class SlowPdfPolicy
{
    /// <summary>Returns whether the PDF may be given up without asking, because a window closes.</summary>
    /// <param name="slow">The open document that is slow; <see langword="null"/> when it is a file that is being opened or read.</param>
    /// <param name="closing">The window that closes.</param>
    /// <param name="hasWorkToKeep">Returns whether a document has changes, or work that is still running, that the user has not discarded.</param>
    /// <returns><see langword="true"/> when nothing of value is lost.</returns>
    public static bool MayGiveUp(PreviewDocument? slow, WindowSession closing, Func<PreviewDocument, bool> hasWorkToKeep)
    {
        ArgumentNullException.ThrowIfNull(closing);
        ArgumentNullException.ThrowIfNull(hasWorkToKeep);
        if (slow is not null)
        {
            // Another window goes on with its document.
            return closing.IsOpen(slow) && !hasWorkToKeep(slow);
        }

        // A file that is being opened, or whose pages are being inserted. The first has nothing to lose; the second is an edit
        // that is still running. A window that needs nothing from the engine does not have to wait for either.
        var pdfs = closing.AllDocuments.Where(d => d.Kind == DocumentKind.Pdf && !d.IsDisposed).ToArray();
        return pdfs.Any(hasWorkToKeep) && !pdfs.Any(d => d.UndoStack.IsBusy);
    }
}
