using System.ComponentModel;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Versioning;

namespace PreviewClone.App.Imaging;

/// <summary>
/// Keeps an image document in step with <see cref="ProtectedFilePolicy"/>: while a picture whose file holds more than the
/// document (16 bits per channel, layers) has edits, the document is a copy, and the user is told when the first edit makes it
/// one. Created for every document that opens, because restoring a version can turn an ordinary picture into such a one. UI
/// thread only.
/// </summary>
internal sealed class ReducedDepthWatcher : IDisposable
{
    private readonly PreviewDocument _document;
    private readonly Func<PersistenceMode> _editableMode;
    private readonly Action<PreviewDocument> _noticeChanged;
    private bool _isCopy;
    private bool _isProtected;
    private bool _isDisposed;

    /// <summary>Initializes a new instance of the <see cref="ReducedDepthWatcher"/> class and applies the policy.</summary>
    /// <param name="document">The document.</param>
    /// <param name="editableMode">Returns the persistence mode of an ordinary editable document (explicit Save or Auto-Save).</param>
    /// <param name="noticeChanged">Called when <see cref="Notice"/> has changed.</param>
    public ReducedDepthWatcher(PreviewDocument document, Func<PersistenceMode> editableMode, Action<PreviewDocument> noticeChanged)
    {
        _document = document;
        _editableMode = editableMode;
        _noticeChanged = noticeChanged;
        document.PropertyChanged += OnDocumentPropertyChanged;
        document.UndoStack.StateChanged += OnUndoStateChanged;
        Sync();
    }

    /// <summary>Gets the notice to show while the document is active, or <see langword="null"/>.</summary>
    public string? Notice { get; private set; }

    /// <summary>Takes the notice away (the user closed it).</summary>
    public void DismissNotice() => SetNotice(null);

    /// <inheritdoc />
    public void Dispose()
    {
        _isDisposed = true;
        _document.PropertyChanged -= OnDocumentPropertyChanged;
        _document.UndoStack.StateChanged -= OnUndoStateChanged;
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PreviewDocument.PersistenceMode) or nameof(PreviewDocument.Payload) or nameof(PreviewDocument.FilePath))
        {
            RunSync();
        }
    }

    private void OnUndoStateChanged(object? sender, EventArgs e) => RunSync();

    private void RunSync()
    {
        if (UiThread.HasAccess)
        {
            Sync();
        }
        else
        {
            UiThread.Post(Sync);
        }
    }

    private void Sync()
    {
        if (_isDisposed || _document.IsDisposed || _document.Payload is not ImageDocState)
        {
            return;
        }

        var mode = _document.PersistenceMode;
        var wanted = ProtectedFilePolicy.Resolve(_document, _editableMode());
        if (_isCopy && wanted == PersistenceMode.ExplicitSave)
        {
            // Save As or Restore has made it an ordinary document again: back to the user's save behaviour.
            wanted = _editableMode();
        }

        var isCopy = wanted == PersistenceMode.CopyOnEditForked;
        var isProtected = ProtectedFilePolicy.ProtectsFile(_document);
        var changed = isCopy != _isCopy || isProtected != _isProtected;
        _isCopy = isCopy;
        _isProtected = isProtected;
        if (wanted != mode)
        {
            _document.PersistenceMode = wanted; // comes back here through PropertyChanged and finds nothing to do
        }

        if (changed)
        {
            SetNotice(!isProtected ? null : isCopy ? ProtectedFilePolicy.ForkNotice(_document) : ProtectedFilePolicy.OpenNotice(_document));
        }
    }

    private void SetNotice(string? notice)
    {
        if (Notice != notice)
        {
            Notice = notice;
            _noticeChanged(_document);
        }
    }
}
