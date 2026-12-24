using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Scene3D;

/// <summary>
/// Saves 3D documents for Auto-Save (M4-DESIGN §1 Versioning): a single-file USD goes through its
/// <see cref="IScene3DSession"/>, every other kind through the decorated service. A file that another program changed is never
/// overwritten here: the save fails with <see cref="Scene3DSaveConflictException"/>, the document stays edited and Save asks.
/// </summary>
/// <param name="inner">The decorated persistence service (PDF and images).</param>
/// <param name="engine">Returns the 3D engine, or <see langword="null"/> without one.</param>
internal sealed class Scene3DPersistenceService(IDocumentPersistenceService inner, Func<IScene3DEngine?> engine) : IDocumentPersistenceService
{
    /// <summary>Gets the decorated service.</summary>
    public IDocumentPersistenceService Inner { get; } = inner ?? throw new ArgumentNullException(nameof(inner));

    /// <inheritdoc />
    public Task SaveAsync(PreviewDocument document, CancellationToken ct) => SaveDocumentAsync(document, ct);

    /// <inheritdoc />
    public Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct) => SaveDocumentAsAsync(document, path, ct);

    /// <inheritdoc />
    public async Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Kind != DocumentKind.Scene3D)
        {
            return await Inner.SaveDocumentAsync(document, ct).ConfigureAwait(true);
        }

        var path = document.FilePath ?? throw new InvalidOperationException($"\"{document.DisplayName}\" has not been saved yet. Use Save As.");
        if (!document.IsDirty)
        {
            return new DocumentSaveResult(path, Written: false);
        }

        // An edit made while the file is being written keeps the document edited.
        var savePoint = document.UndoStack.GetCurrentSavePoint();
        await Session(document).SaveAsync(ct).ConfigureAwait(true);
        document.UndoStack.MarkSaved(savePoint);
        return new DocumentSaveResult(path, Written: true);
    }

    /// <inheritdoc />
    public Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        return document.Kind == DocumentKind.Scene3D
            ? throw new NotSupportedException("3D scenes are saved under another name with File › Save As.")
            : Inner.SaveDocumentAsAsync(document, path, ct);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A single-file USD scene edited in place is read again from its file (a restored version, File › Revert To): the session
    /// replaces its stage, and the undo history is cleared and the document marked saved, as for PDFs and images. A file that
    /// cannot be opened leaves the scene, its edits and its undo history as they were.
    /// </remarks>
    /// <exception cref="NotSupportedException">The 3D document cannot be read again (an import, a forked copy, a multi-layer stage).</exception>
    public async Task RevertAsync(PreviewDocument document, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.Kind != DocumentKind.Scene3D)
        {
            await Inner.RevertAsync(document, ct).ConfigureAwait(true);
            return;
        }

        var session = Session(document);
        if (!session.CanReloadFromDisk)
        {
            throw new NotSupportedException("Close and reopen this 3D scene to discard its changes: only a single-file USD scene that is edited in place is read again from its file.");
        }

        if (document.UndoStack.IsInTransaction)
        {
            throw new InvalidOperationException("Finish the current edit before reverting.");
        }

        await session.ReloadFromDiskAsync(ct).ConfigureAwait(true);
        document.UndoStack.Clear();
        document.UndoStack.MarkSaved();
    }

    private IScene3DSession Session(PreviewDocument document)
        => (engine() ?? throw new NotSupportedException("The 3D engine is not available.")).GetSession(document);
}
