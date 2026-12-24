using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// An open PDF document owned by the PDFium engine (<see cref="IPdfDocumentHandle"/>). Every member is thread-safe: work is
/// marshalled to the <see cref="PdfiumWorker"/> thread. Page indices always refer to the current (edited) page order.
/// </summary>
/// <remarks>
/// The handle object is stable for the document's lifetime: snapshot-based undo replaces the native document
/// <em>inside</em> this object, so references held by views, commands and caches stay valid. <see cref="Revision"/> grows
/// with every mutation (use it in tile cache keys).
/// </remarks>
public sealed class PdfiumDocumentHandle : IPdfDocumentHandle
{
    /// <summary>
    /// A larger document is not saved in memory after a change so that it can survive a PDF that blocks PDFium; it can go on
    /// then only if it was not changed.
    /// </summary>
    private const long MaxKeptBytes = 512L * 1024 * 1024;

    private readonly PdfiumWorker _worker;
    private readonly PdfiumWorkOwner _owner;
    private readonly Lock _regionGate = new();
    private readonly Dictionary<int, IReadOnlyList<PdfImageRegion>> _imageRegions = [];
    private long _imageRegionRevision = -1;
    private NativeDocument? _document;
    private int _pageCount;
    private long _revision;
    private int _disposed;
    private (long Revision, NativeDocument Document, PdfFileReader Reader)? _fileView;
    private (long Revision, byte[] Bytes)? _kept;

    /// <param name="worker">The PDFium worker.</param>
    /// <param name="document">The loaded document (ownership transfers to the handle).</param>
    /// <param name="pageCount">The page count, read on the worker thread while loading (this constructor runs off it).</param>
    /// <param name="filePath">The source file, if any.</param>
    /// <param name="password">The open password used.</param>
    /// <param name="hasOpenPassword">Whether the document needed that password.</param>
    /// <param name="owner">What the work on the document belongs to, or <see langword="null"/> for a new owner.</param>
    internal PdfiumDocumentHandle(PdfiumWorker worker, NativeDocument document, int pageCount, string? filePath, string? password, bool hasOpenPassword, PdfiumWorkOwner? owner = null)
    {
        _worker = worker;
        _owner = owner ?? new PdfiumWorkOwner(filePath is null ? null : Path.GetFileName(filePath), document.Source?.Length ?? 0);
        _document = document;
        FilePath = filePath;
        Password = password;
        HasOpenPassword = hasOpenPassword;
        IsWithoutForms = document.IsWithoutForms;
        _pageCount = pageCount;
    }

    /// <summary>Finalizes the handle: a leaked document is released on the PDFium thread (never on the finalizer thread).</summary>
    ~PdfiumDocumentHandle()
    {
        if (Volatile.Read(ref _disposed) == 0 && _document is { } document)
        {
            _worker.TryPost(document.ReleaseOnWorker);
        }
    }

    /// <summary>Raised (on a thread-pool thread) after every mutation of the native document.</summary>
    public event EventHandler? Changed;

    /// <inheritdoc />
    public int PageCount => Volatile.Read(ref _pageCount);

    /// <summary>Gets the file the document was opened from, or <see langword="null"/> (stream or new document).</summary>
    public string? FilePath { get; }

    /// <summary>Gets the mutation counter (0 when unchanged since opening).</summary>
    public long Revision => Interlocked.Read(ref _revision);

    /// <summary>Gets a value indicating whether the document needed a password to open.</summary>
    public bool HasOpenPassword { get; }

    /// <summary>
    /// Gets a value indicating whether the interactive form of the file was left alone because reading it would not end. The
    /// fields are not shown and cannot be filled in; they stay in the file.
    /// </summary>
    public bool IsWithoutForms { get; }

    /// <summary>Gets a value indicating whether the handle has been disposed.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Gets the password the document was opened with (needed to reload snapshots of encrypted files).</summary>
    internal string? Password { get; }

    /// <inheritdoc />
    public string? OpenPassword => Password;

    /// <inheritdoc />
    public Task<PdfPageGeometry> GetPageGeometryAsync(int pageIndex, CancellationToken ct = default)
        => InvokeAsync(d => d.ReadGeometry(pageIndex), ct);

    /// <inheritdoc />
    public Task<string?> GetPageLabelAsync(int pageIndex, CancellationToken ct = default)
        => InvokeAsync(d => d.ReadPageLabel(pageIndex), ct);

    /// <inheritdoc />
    public Task<ImageFrameBuffer> RenderAsync(PdfRenderRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return InvokeAsync(d => d.Render(request), ct);
    }

    /// <inheritdoc />
    public Task<string> GetPageTextAsync(int pageIndex, CancellationToken ct = default)
        => InvokeAsync(d => d.GetPageText(pageIndex).Text, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<PdfSearchHit>> SearchAsync(string query, PdfSearchOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        options ??= PdfSearchOptions.Default;
        return InvokeAsync(d => d.Search(query, options, ct), ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<PdfOutlineNode>> GetOutlineAsync(CancellationToken ct = default)
        => InvokeAsync(d => d.ReadOutline(), ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<PdfLinkInfo>> GetLinksAsync(int pageIndex, CancellationToken ct = default)
        => InvokeAsync(d => d.ReadLinks(pageIndex), ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<PdfFormFieldInfo>> GetFormFieldsAsync(int pageIndex, CancellationToken ct = default)
        => InvokeAsync(d => d.ReadFormFields(pageIndex), ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<AnnotationRecord>> GetAnnotationsAsync(int pageIndex, CancellationToken ct = default)
        => InvokeAsync(d => d.ReadAnnotations(pageIndex), ct);

    /// <inheritdoc />
    public Task<PdfSecurityInfo> GetSecurityAsync(CancellationToken ct = default)
        => InvokeAsync(d => d.ReadSecurity(HasOpenPassword), ct);

    /// <inheritdoc />
    public Task<int> GetTextCharIndexAtAsync(int pageIndex, PointD point, CancellationToken ct = default)
        => InvokeAsync(d => d.GetCharIndexAt(pageIndex, point), ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<RectD>> GetTextRectsAsync(int pageIndex, int start, int count, CancellationToken ct = default)
        => InvokeAsync(d => d.GetTextRects(pageIndex, start, count), ct);

    /// <inheritdoc />
    /// <remarks>
    /// Results are cached per page index for the current <see cref="Revision"/>; any mutation (structural edits, annotation
    /// writes, redaction, snapshot restore) bumps the revision and so invalidates the whole cache.
    /// </remarks>
    public async Task<IReadOnlyList<PdfImageRegion>> GetImageRegionsAsync(int pageIndex, CancellationToken ct = default)
    {
        lock (_regionGate)
        {
            if (_imageRegionRevision == Revision && _imageRegions.TryGetValue(pageIndex, out var cached))
            {
                return cached;
            }
        }

        // The revision is read on the worker thread, where mutations happen, so it matches the regions exactly.
        var (revision, regions) = await InvokeAsync(d => (Revision, d.ReadImageRegions(pageIndex, ct)), ct).ConfigureAwait(false);
        lock (_regionGate)
        {
            if (_imageRegionRevision != revision)
            {
                _imageRegions.Clear();
                _imageRegionRevision = revision;
            }

            _imageRegions[pageIndex] = regions;
        }

        return regions;
    }

    /// <summary>
    /// Gets a value indicating whether every other PDF waits for this document right now
    /// (<see cref="PdfWorkState.Slow"/>). The file name in the status can belong to several documents, or be an old one.
    /// </summary>
    public bool KeepsOthersWaiting => _worker.IsSlow(_owner);

    /// <summary>Closes the native document (on the PDFium thread).</summary>
    /// <returns>A task that completes when the document is closed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        GC.SuppressFinalize(this);
        _owner.BeforeOthers = null;
        var isStuck = _owner.Failure is not null;
        try
        {
            // Without the owner: its work is refused once the document did not respond. Closing never waits for a stuck call.
            await _worker.WaitUnlessSlowAsync(_worker.InvokeAsync(
                () =>
                {
                    _document?.Release(isStuck || _owner.Failure is not null);
                    _document = null;
                    _fileView = null;
                    _kept = null;
                })).ConfigureAwait(false);
        }
        catch (PdfNotRespondingException)
        {
            // No PDFium is left; the memory goes with the process.
        }
        catch (ObjectDisposedException)
        {
            // The worker shut down first; it releases every document it still tracks before destroying the library.
        }
    }

    /// <summary>Runs read-only work against the native document on the PDFium thread.</summary>
    internal Task<T> InvokeAsync<T>(Func<NativeDocument, T> func, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        return _worker.InvokeAsync(() => func(Alive()), _owner, ct);
    }

    /// <summary>Runs a mutation on the PDFium thread, then refreshes the page count and bumps <see cref="Revision"/>.</summary>
    /// <param name="func">The work.</param>
    /// <param name="ct">Cancels it while it waits.</param>
    /// <param name="owner">What it belongs to when another file is the risk: the one that is given up when the work never ends.</param>
    internal async Task<T> MutateAsync<T>(Func<NativeDocument, T> func, CancellationToken ct, PdfiumWorkOwner? owner = null)
    {
        ObjectDisposedException.ThrowIf(IsDisposed, this);
        if (_owner.Failure is { } failure)
        {
            throw failure;
        }

        try
        {
            return await _worker.InvokeAsync(
                () =>
                {
                    var document = Alive();
                    _owner.BeforeOthers = KeepState;
                    _owner.HasChanges = true;
                    try
                    {
                        return func(document);
                    }
                    finally
                    {
                        // Even a failed edit may have changed part of the document. A snapshot restore swaps _document.
                        // Work that was given up and comes back after all changed a document nobody has any more.
                        if (PdfiumThread.Current is not { IsAbandoned: true })
                        {
                            if (_document is { } live && !IsDisposed)
                            {
                                Volatile.Write(ref _pageCount, live.PageCount);
                            }

                            Interlocked.Increment(ref _revision);
                        }
                    }
                },
                owner ?? _owner,
                ct).ConfigureAwait(false);
        }
        finally
        {
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>Serializes the current document state (used by snapshot-based undo).</summary>
    internal Task<byte[]> CaptureSnapshotAsync(CancellationToken ct)
        => InvokeAsync(d => d.SaveToArray(PdfiumConstants.SaveNoIncremental), ct);

    /// <summary>Replaces the native document with a snapshot, keeping this handle object.</summary>
    internal Task RestoreSnapshotAsync(byte[] snapshot, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return MutateAsync(
            current =>
            {
                using var buffer = NativeMemoryBuffer.FromBytes(snapshot);
                var replacement = NativeDocument.Load(buffer, Password, FilePath, IsWithoutForms);
                current.ReleaseOnWorker();
                _document = replacement;
                Volatile.Write(ref _pageCount, replacement.PageCount);
                return true;
            },
            ct);
    }

    /// <summary>
    /// Runs read-only work against the document's file structure: the current state saved by PDFium (incrementally onto the
    /// source bytes when there are any) and parsed by the managed <see cref="PdfFileReader"/>. The parse is cached per
    /// <see cref="Revision"/>, so repeated reads of an unchanged document cost nothing.
    /// </summary>
    internal Task<T> ReadFileAsync<T>(Func<NativeDocument, PdfFileReader, T> read, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(read);
        return InvokeAsync(
            d =>
            {
                // The view outlives this operation: it only listens to the operation's token while it runs.
                var reader = GetFileView(d, ct);
                reader.Cancellation = ct;
                try
                {
                    return read(d, reader);
                }
                finally
                {
                    reader.Cancellation = CancellationToken.None;
                }
            },
            ct);
    }

    /// <summary>
    /// Applies an edit PDFium has no API for: the current state is saved (incrementally onto the source bytes when there
    /// are any, so the original bytes survive), <paramref name="edit"/> records object changes in a
    /// <see cref="PdfIncrementalUpdate"/>, and when it changed anything the document is reloaded from the updated bytes
    /// (this handle object, its password and the redaction log are kept). Runs as a mutation (bumps <see cref="Revision"/>).
    /// </summary>
    internal Task<T> EditFileAsync<T>(Func<NativeDocument, PdfIncrementalUpdate, T> edit, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(edit);
        return MutateAsync(current => EditFileOnWorker(current, edit, ct), ct);
    }

    /// <summary>
    /// The worker-thread part of <see cref="EditFileAsync{T}"/>, for callers already running a mutation. A caller that has
    /// changed the document before does not pass a token: stopping halfway would leave the two parts of its change apart
    /// (the work is limited by <see cref="PdfWorkBudget"/> all the same).
    /// </summary>
    internal T EditFileOnWorker<T>(NativeDocument current, Func<NativeDocument, PdfIncrementalUpdate, T> edit, CancellationToken ct = default)
    {
        var bytes = SaveFileBase(current);
        var reader = PdfFileReader.Open(bytes, Password, PdfWorkBudget.ForObjects(bytes.Length, ct));
        var update = new PdfIncrementalUpdate(reader);
        var result = edit(current, update);
        if (!update.IsEmpty)
        {
            ReloadOnWorker(current, update.Build());
        }

        return result;
    }

    /// <summary>Saves the document for managed inspection: incrementally onto its source bytes when it has any.</summary>
    internal static byte[] SaveFileBase(NativeDocument document)
        => document.SaveToArray(document.HasSourceBytes ? PdfiumConstants.SaveIncremental : PdfiumConstants.SaveNoIncremental);

    private PdfFileReader GetFileView(NativeDocument document, CancellationToken ct)
    {
        var revision = Revision;
        if (_fileView is { } view && view.Revision == revision && ReferenceEquals(view.Document, document))
        {
            return view.Reader;
        }

        var bytes = SaveFileBase(document);
        var reader = PdfFileReader.Open(bytes, Password, PdfWorkBudget.ForObjects(bytes.Length, ct));
        _fileView = (revision, document, reader);
        return reader;
    }

    private void ReloadOnWorker(NativeDocument current, byte[] bytes)
    {
        using var buffer = NativeMemoryBuffer.FromBytes(bytes);
        var replacement = NativeDocument.Load(buffer, Password, FilePath, IsWithoutForms);
        replacement.AdoptStateFrom(current);
        current.ReleaseOnWorker();
        _document = replacement;
        _fileView = null;
    }

    private NativeDocument Alive()
        => _document is { } document && !IsDisposed
            ? document.IsAbandoned ? Reopen(document) : document
            : throw new ObjectDisposedException(nameof(PdfiumDocumentHandle), "The PDF document has been closed.");

    /// <summary>Saves the changed document in memory before work on another one starts, which may never end.</summary>
    private void KeepState()
    {
        _owner.BeforeOthers = null;
        if (_document is { IsAbandoned: false } document && !IsDisposed && (document.Source?.Length ?? 0) <= MaxKeptBytes)
        {
            _kept = null;
            _kept = (Revision, document.SaveToArray());
        }
    }

    /// <summary>
    /// Opens the document again after another one has blocked the PDFium it was open in: from its file bytes when it was not
    /// changed, otherwise from the state that was saved before the work on that other document began.
    /// </summary>
    private NativeDocument Reopen(NativeDocument lost)
    {
        NativeDocument replacement;
        if (Revision == 0 && lost.Source is { } source)
        {
            replacement = NativeDocument.Load(source, Password, FilePath, IsWithoutForms);
        }
        else if (_kept is { } kept && kept.Revision == Revision)
        {
            using var buffer = NativeMemoryBuffer.FromBytes(kept.Bytes);
            replacement = NativeDocument.Load(buffer, Password, FilePath, IsWithoutForms);
        }
        else
        {
            throw new PdfNotRespondingException("This PDF was changed and its last state could not be kept when another PDF stopped responding. Open its file again.", null);
        }

        replacement.AdoptStateFrom(lost);
        lost.ReleaseOnWorker();
        _document = replacement;
        _fileView = null;
        return replacement;
    }
}
