using Microsoft.Extensions.Logging;
using PreviewClone.App.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// Pictures whose file holds more than the document, such as layers or 16 bits per channel (<see cref="ProtectedFilePolicy"/>):
/// the shell follows each document with a <see cref="ReducedDepthWatcher"/> and the window shows the active document's notice.
/// </summary>
internal sealed partial class ShellViewModel
{
    private readonly Dictionary<PreviewDocument, ReducedDepthWatcher> _reducedDepth = [];

    /// <summary>Raised when <see cref="ImageNotice"/> may have changed for the active document.</summary>
    public event EventHandler? ImageNoticeChanged;

    /// <summary>Gets the notice about the active image document, or <see langword="null"/>.</summary>
    public string? ImageNotice => _document is { } doc && _reducedDepth.TryGetValue(doc, out var watcher) ? watcher.Notice : null;

    /// <summary>Takes the active document's notice away.</summary>
    public void DismissImageNotice()
    {
        if (_document is { } doc && _reducedDepth.TryGetValue(doc, out var watcher))
        {
            watcher.DismissNotice();
        }
    }

    /// <summary>Returns the name suggested for Save As: a copy of a protected file must not get the file's own name.</summary>
    /// <param name="doc">The document.</param>
    /// <returns>The name without its extension.</returns>
    private static string SuggestedSaveName(PreviewDocument doc)
        => Path.GetFileNameWithoutExtension(doc.DisplayName) + ProtectedFilePolicy.CopyNameSuffix(doc);

    private void WatchReducedDepth(PreviewDocument document)
    {
        if (document.Kind == DocumentKind.Image && !_reducedDepth.ContainsKey(document))
        {
            _reducedDepth.Add(document, new ReducedDepthWatcher(document, () => Versioning?.EditableMode ?? PersistenceMode.ExplicitSave, OnImageNoticeChanged));
        }
    }

    private void UnwatchReducedDepth(PreviewDocument document)
    {
        if (_reducedDepth.Remove(document, out var watcher))
        {
            watcher.Dispose();
        }
    }

    private void OnImageNoticeChanged(PreviewDocument document)
    {
        _logger.LogDebug("The file holds more than the document: {Document} is now {Mode}.", document.DisplayName, document.PersistenceMode);
        if (ReferenceEquals(document, _document))
        {
            ImageNoticeChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
