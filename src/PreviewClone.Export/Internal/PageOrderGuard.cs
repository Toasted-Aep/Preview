using System.Collections.Specialized;
using PreviewClone.Core.Documents;

namespace PreviewClone.Export.Internal;

/// <summary>
/// Watches the pages of a document while its redactions are written. Each redaction was matched to the position of its page
/// before that; when pages move, are added or are deleted in the meantime, it could hit another page, and the text it was meant
/// for would stay in a file that counts as redacted. Create it together with the list of redactions, on the caller's thread.
/// </summary>
internal sealed class PageOrderGuard : IDisposable
{
    private readonly PreviewDocument _document;
    private readonly PdfDocState _pdf;
    private volatile bool _hasChanged;

    public PageOrderGuard(PreviewDocument document, PdfDocState pdf)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(pdf);
        _document = document;
        _pdf = pdf;
        _pdf.PageOrder.CollectionChanged += OnPagesChanged;
    }

    /// <summary>Refuses a file that was redacted while the pages changed. Call it before the file replaces another one.</summary>
    /// <param name="ct">The cancellation token.</param>
    /// <exception cref="InvalidOperationException">The pages have changed.</exception>
    public async Task ThrowIfChangedAsync(CancellationToken ct)
    {
        // An edit moves the pages in the engine first and is recorded when that is done.
        await _document.UndoStack.WhenIdleAsync(ct).ConfigureAwait(false);
        if (_hasChanged)
        {
            throw new InvalidOperationException($"The pages of \"{_document.DisplayName}\" were changed while its redactions were being written, so nothing was written. Try again.");
        }
    }

    /// <inheritdoc/>
    public void Dispose() => _pdf.PageOrder.CollectionChanged -= OnPagesChanged;

    private void OnPagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => _hasChanged = true;
}
