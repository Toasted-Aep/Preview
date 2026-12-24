using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Session;

/// <summary>The user's answer to the question about unsaved changes.</summary>
public enum DocumentCloseAnswer
{
    /// <summary>Save the changes, then close.</summary>
    Save,

    /// <summary>Close without the changes.</summary>
    Discard,

    /// <summary>Keep the document open.</summary>
    Cancel,

    /// <summary>The question was not shown: the document was closed or saved while it waited for its turn.</summary>
    NotNeeded,
}

/// <summary>What <see cref="DocumentCloseFlow"/> needs from the window. Every member gets the document it is about.</summary>
public interface IDocumentCloseHost
{
    /// <summary>
    /// Commits typed text that is not a document command yet (an open form field), when the document is the one on screen.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <returns>A task.</returns>
    Task CommitPendingEditsAsync(PreviewDocument document);

    /// <summary>In Auto-Save mode, saves the document without a question.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when its changes are in the file; otherwise the user is asked.</returns>
    Task<bool> TryAutoSaveAsync(PreviewDocument document);

    /// <summary>
    /// Shows the document and asks what to do with its changes. Other sheets of the window can be open: the question waits for
    /// its turn, then calls <paramref name="isStillNeeded"/> and is not shown when that returns <see langword="false"/>.
    /// </summary>
    /// <param name="document">The document.</param>
    /// <param name="isStillNeeded">Returns whether the document is still open and has changes.</param>
    /// <returns>The answer.</returns>
    Task<DocumentCloseAnswer> AskAsync(PreviewDocument document, Func<bool> isStillNeeded);

    /// <summary>Tells the user that the document stays open because its save has not finished yet.</summary>
    /// <param name="document">The document.</param>
    /// <returns>A task.</returns>
    Task ReportStillSavingAsync(PreviewDocument document);

    /// <summary>Releases a document that has just left the window.</summary>
    /// <param name="document">The document.</param>
    /// <returns>A task.</returns>
    Task ReleaseAsync(PreviewDocument document);
}

/// <summary>
/// The decisions of closing a tab, one document of a tab, or the window, without any window code.
/// <list type="bullet">
/// <item>One request at a time: the next one waits until the one before has ended. A second request for the same tab, document or
/// window joins the first and is not asked again.</item>
/// <item>A question is about the document it names, and so is the save that follows it, whatever is on screen by then.</item>
/// <item>After each wait and each question the document is looked at again: closed ones need nothing more, saved ones no question,
/// and one that was edited while its changes were being written is asked about again.</item>
/// <item>Closing waits for a save, a restore, an export or an edit that still runs.</item>
/// <item>A Cancel also ends the requests that waited meanwhile and would ask the same question again.</item>
/// </list>
/// Call from one thread (the UI thread).
/// </summary>
public sealed class DocumentCloseFlow
{
    private readonly WindowSession _session;
    private readonly DocumentWorkTracker _work;
    private readonly DocumentSaveFlow _saves;
    private readonly IDocumentCloseHost _host;
    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly Dictionary<object, Request> _requests = [];

    /// <summary>Initializes a new instance of the <see cref="DocumentCloseFlow"/> class.</summary>
    /// <param name="session">The window's documents.</param>
    /// <param name="work">The work that runs on them.</param>
    /// <param name="saves">Saves a document when the user asks for it.</param>
    /// <param name="host">The window.</param>
    public DocumentCloseFlow(WindowSession session, DocumentWorkTracker work, DocumentSaveFlow saves, IDocumentCloseHost host)
    {
        _session = session ?? throw new ArgumentNullException(nameof(session));
        _work = work ?? throw new ArgumentNullException(nameof(work));
        _saves = saves ?? throw new ArgumentNullException(nameof(saves));
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    /// <summary>
    /// Gets or sets how long closing waits for work that still runs before it goes on without it (a save to a folder that stopped
    /// answering must not keep the window open for ever).
    /// </summary>
    public TimeSpan RunningWorkLimit { get; set; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Gets or sets how long the save that the user chose may write (questions and the file picker do not count) before closing
    /// gives up and leaves the document open, at most twice as long.
    /// </summary>
    public TimeSpan SaveLimit { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Gets a value indicating whether the window may close: <see cref="CloseWindowAsync"/> has asked about every document. No
    /// document may be opened in it any more.
    /// </summary>
    public bool IsWindowClosed { get; private set; }

    /// <summary>Closes a tab after asking about the unsaved changes of its documents.</summary>
    /// <param name="groupId">The tab.</param>
    /// <returns><see langword="true"/> when the tab is gone; <see langword="false"/> when it stays open or did not exist.</returns>
    public Task<bool> CloseGroupAsync(Guid groupId)
    {
        if (_session.FindGroup(groupId) is null)
        {
            return Task.FromResult(false);
        }

        return JoinOrRun(groupId, doc => _session.FindGroup(groupId)?.Find(doc.Id) is not null, async request =>
        {
            if (!await ConfirmAsync(request, () => _session.FindGroup(groupId)?.Items ?? []).ConfigureAwait(true))
            {
                return false;
            }

            if (_session.FindGroup(groupId) is not { } group)
            {
                return true; // Its last document was closed meanwhile, which closed the tab.
            }

            var documents = group.Items.ToArray();
            _session.RemoveGroup(groupId);
            foreach (var document in documents)
            {
                await _host.ReleaseAsync(document).ConfigureAwait(true);
            }

            return true;
        });
    }

    /// <summary>Closes one document after asking about its unsaved changes; its tab goes with the last document.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="true"/> when the document is gone; <see langword="false"/> when it stays open or was not open.</returns>
    public Task<bool> CloseDocumentAsync(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (FindGroupOf(document) is not { } tab)
        {
            return Task.FromResult(false);
        }

        if (tab.Items.Count == 1)
        {
            return CloseGroupAsync(tab.GroupId);
        }

        return JoinOrRun(document.Id, doc => ReferenceEquals(doc, document), async request =>
        {
            if (!await ConfirmAsync(request, () => _session.IsOpen(document) ? [document] : []).ConfigureAwait(true))
            {
                return false;
            }

            // The tab the document is in now, not the one on screen.
            if (FindGroupOf(document) is { } group)
            {
                group.Remove(document.Id);
                if (group.Items.Count == 0)
                {
                    _session.RemoveGroup(group.GroupId);
                }

                await _host.ReleaseAsync(document).ConfigureAwait(true);
            }

            return true;
        });
    }

    /// <summary>Asks about the unsaved changes of every document before the window closes. The caller releases the documents.</summary>
    /// <returns><see langword="true"/> when the window may close.</returns>
    public Task<bool> CloseWindowAsync()
        => IsWindowClosed
            ? Task.FromResult(true)
            : JoinOrRun(_session, static _ => true, async request =>
            {
                if (!await ConfirmAsync(request, () => _session.AllDocuments).ConfigureAwait(true))
                {
                    return false;
                }

                IsWindowClosed = true;
                return true;
            });

    private DocumentGroup? FindGroupOf(PreviewDocument document) => _session.Tabs.FirstOrDefault(t => ReferenceEquals(t.Find(document.Id), document));

    private Task<bool> JoinOrRun(object key, Func<PreviewDocument, bool> covers, Func<Request, Task<bool>> close)
    {
        if (_requests.TryGetValue(key, out var same))
        {
            return same.Task;
        }

        var request = new Request(covers);
        _requests.Add(key, request);
        request.Task = RunAsync(key, request, close);
        return request.Task;
    }

    private async Task<bool> RunAsync(object key, Request request, Func<Request, Task<bool>> close)
    {
        await _turn.WaitAsync().ConfigureAwait(true);
        try
        {
            return !request.IsCancelled && !IsWindowClosed && await close(request).ConfigureAwait(true);
        }
        finally
        {
            _requests.Remove(key);
            _turn.Release();
        }
    }

    /// <summary>Asks until every document is unchanged, or given up by the user.</summary>
    /// <param name="request">The request.</param>
    /// <param name="documents">Returns the documents of the request as they are now.</param>
    /// <returns><see langword="false"/> when a document has to stay open.</returns>
    private async Task<bool> ConfirmAsync(Request request, Func<IEnumerable<PreviewDocument>> documents)
    {
        var seen = new HashSet<PreviewDocument>(ReferenceEqualityComparer.Instance);
        var discarded = new HashSet<PreviewDocument>(ReferenceEqualityComparer.Instance);

        // Looked for anew each time: during a question about one document another can be closed, opened or edited.
        while (documents().FirstOrDefault(d => !d.IsDisposed && !discarded.Contains(d) && (!seen.Contains(d) || d.IsDirty || _work.IsBusy(d))) is { } document)
        {
            seen.Add(document);
            switch (await ConfirmOneAsync(document).ConfigureAwait(true))
            {
                case Verdict.StaysOpen:
                    CancelRequestsAbout(document, request);
                    return false;
                case Verdict.Discarded:
                    discarded.Add(document);
                    break;
            }
        }

        return true;
    }

    private async Task<Verdict> ConfirmOneAsync(PreviewDocument document)
    {
        await _host.CommitPendingEditsAsync(document).ConfigureAwait(true);
        var isIdle = await _work.WhenIdleAsync(document, RunningWorkLimit).ConfigureAwait(true);
        if (!IsStillEdited())
        {
            // Without changes, work that does not end is no reason to keep the document.
            return isIdle ? Verdict.Unchanged : Verdict.Discarded;
        }

        if ((await _host.TryAutoSaveAsync(document).ConfigureAwait(true) && !document.IsDirty) || !IsStillEdited())
        {
            return Verdict.Unchanged;
        }

        switch (await _host.AskAsync(document, IsStillEdited).ConfigureAwait(true))
        {
            case DocumentCloseAnswer.Cancel:
                return Verdict.StaysOpen;
            case DocumentCloseAnswer.Discard:
                await _work.WhenIdleAsync(document, RunningWorkLimit).ConfigureAwait(true);
                return Verdict.Discarded;
            case DocumentCloseAnswer.NotNeeded:
                return Verdict.Unchanged; // Looked at again by the caller.
        }

        if (!IsStillEdited())
        {
            return Verdict.Unchanged;
        }

        var save = _saves.SaveAsync(document, saveAs: false);
        if (!await WhenSavedAsync(document, save).ConfigureAwait(true))
        {
            await _host.ReportStillSavingAsync(document).ConfigureAwait(true);
            return Verdict.StaysOpen;
        }

        // Saved: unchanged now, or edited while the file was being written, and then the caller asks again.
        return await save.ConfigureAwait(true) is DocumentSaveOutcome.Saved or DocumentSaveOutcome.DocumentClosed ? Verdict.Unchanged : Verdict.StaysOpen;

        bool IsStillEdited() => _session.IsOpen(document) && document.IsDirty;
    }

    /// <summary>Waits for a save; <see langword="false"/> when its file was being written at two checks in a row.</summary>
    private async Task<bool> WhenSavedAsync(PreviewDocument document, Task save)
    {
        using var ended = new CancellationTokenSource();
        for (var wasWriting = false; !save.IsCompleted; wasWriting = _saves.IsWriting(document))
        {
            var limit = Task.Delay(SaveLimit, ended.Token);
            if (await Task.WhenAny(save, limit).ConfigureAwait(true) == limit && wasWriting && _saves.IsWriting(document))
            {
                return false;
            }
        }

        ended.Cancel();
        return true;
    }

    private void CancelRequestsAbout(PreviewDocument document, Request current)
    {
        foreach (var request in _requests.Values.Where(r => r != current && r.Covers(document)))
        {
            request.IsCancelled = true;
        }
    }

    private enum Verdict
    {
        Unchanged,
        Discarded,
        StaysOpen,
    }

    private sealed class Request(Func<PreviewDocument, bool> covers)
    {
        public Func<PreviewDocument, bool> Covers { get; } = covers;

        public Task<bool> Task { get; set; } = System.Threading.Tasks.Task.FromResult(false);

        /// <summary>Gets or sets a value indicating whether the user cancelled the question about one of its documents.</summary>
        public bool IsCancelled { get; set; }
    }
}
