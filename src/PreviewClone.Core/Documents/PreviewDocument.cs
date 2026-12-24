using System.Globalization;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Commands;

namespace PreviewClone.Core.Documents;

/// <summary>
/// One open document: persistent payload, vector overlay, metadata and its own undo timeline, plus ephemeral view
/// state and the engine-owned native handle.
/// </summary>
/// <remarks>
/// Change notifications are raised on the thread that mutates the document (the UI thread). <see cref="IsDirty"/>
/// mirrors the save point of <see cref="UndoStack"/>.
/// </remarks>
public sealed class PreviewDocument : ObservableModel, IAsyncDisposable
{
    /// <summary>The display name of documents without a file.</summary>
    public const string UntitledDisplayName = "Untitled";

    private string? _filePath;
    private string _displayName;
    private PersistenceMode _persistenceMode = PersistenceMode.ExplicitSave;
    private MediaPayload _payload;
    private DocumentMetadata _metadata = new();
    private DocumentCapabilities _capabilities;
    private IAsyncDisposable? _engineHandle;
    private bool _isDirty;
    private bool _canUndo;
    private bool _canRedo;
    private int _disposed;

    /// <summary>Initializes a new document.</summary>
    /// <param name="payload">The persistent content; its <see cref="MediaPayload.Kind"/> defines <see cref="Kind"/>.</param>
    /// <param name="filePath">The backing file, or <see langword="null"/> (clipboard, screenshot, unsaved fork).</param>
    /// <param name="overlay">The vector overlay; an empty <see cref="InMemoryOverlaySceneGraph"/> when omitted.</param>
    /// <param name="viewState">The view state; the default for the kind when omitted. Must match the kind.</param>
    /// <param name="id">The document identifier; a new one when omitted.</param>
    /// <exception cref="ArgumentException"><paramref name="viewState"/> belongs to another document kind.</exception>
    public PreviewDocument(
        MediaPayload payload,
        string? filePath = null,
        IOverlaySceneGraph? overlay = null,
        DocumentViewState? viewState = null,
        Guid? id = null)
    {
        ArgumentNullException.ThrowIfNull(payload);
        Kind = payload.Kind;
        viewState ??= DocumentViewState.CreateFor(Kind);
        if (viewState.Kind != Kind)
        {
            throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"A {viewState.Kind} view state cannot be used with a {Kind} document."), nameof(viewState));
        }

        Id = id ?? Guid.NewGuid();
        _payload = payload;
        _filePath = filePath;
        _displayName = DeriveDisplayName(filePath);
        Overlay = overlay ?? new InMemoryOverlaySceneGraph();
        ViewState = viewState;
        UndoStack = new UnifiedCommandStack();
        UndoStack.StateChanged += OnUndoStackStateChanged;
    }

    /// <summary>Gets the document identifier.</summary>
    public Guid Id { get; }

    /// <summary>Gets the document kind.</summary>
    public DocumentKind Kind { get; }

    /// <summary>
    /// Gets or sets the backing file path. Setting it (Save As, rename) also updates <see cref="DisplayName"/> to the
    /// file name.
    /// </summary>
    public string? FilePath
    {
        get => _filePath;
        set
        {
            if (SetProperty(ref _filePath, value))
            {
                DisplayName = DeriveDisplayName(value);
            }
        }
    }

    /// <summary>Gets or sets the title shown in the tab and the title proxy.</summary>
    public string DisplayName
    {
        get => _displayName;
        set => SetProperty(ref _displayName, string.IsNullOrWhiteSpace(value) ? UntitledDisplayName : value);
    }

    /// <summary>Gets or sets how edits reach the file.</summary>
    public PersistenceMode PersistenceMode
    {
        get => _persistenceMode;
        set
        {
            if (SetProperty(ref _persistenceMode, value))
            {
                OnPropertyChanged(nameof(IsReadOnly));
            }
        }
    }

    /// <summary>Gets a value indicating whether the document is read-only.</summary>
    public bool IsReadOnly => _persistenceMode == PersistenceMode.ReadOnly;

    /// <summary>Gets or sets the persistent content (replaced on Revert). The kind must not change.</summary>
    /// <exception cref="ArgumentException">The payload belongs to another document kind.</exception>
    public MediaPayload Payload
    {
        get => _payload;
        set
        {
            ArgumentNullException.ThrowIfNull(value);
            if (value.Kind != Kind)
            {
                throw new ArgumentException(string.Create(CultureInfo.InvariantCulture, $"A {value.Kind} payload cannot replace the payload of a {Kind} document."), nameof(value));
            }

            SetProperty(ref _payload, value);
        }
    }

    /// <summary>Gets the vector overlay (markup).</summary>
    public IOverlaySceneGraph Overlay { get; }

    /// <summary>Gets or sets the metadata.</summary>
    public DocumentMetadata Metadata
    {
        get => _metadata;
        set => SetProperty(ref _metadata, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets the document's own undo/redo timeline (structural, raster, colour, vector and 3D edits).</summary>
    public UnifiedCommandStack UndoStack { get; }

    /// <summary>Gets or sets what the document supports (drives toolbar enable state).</summary>
    public DocumentCapabilities Capabilities
    {
        get => _capabilities;
        set => SetProperty(ref _capabilities, value);
    }

    /// <summary>Gets a value indicating whether the document differs from its last saved state.</summary>
    public bool IsDirty => _isDirty;

    /// <summary>Gets a value indicating whether Undo is available (mirrors <see cref="UndoStack"/>).</summary>
    public bool CanUndo => _canUndo;

    /// <summary>Gets a value indicating whether Redo is available (mirrors <see cref="UndoStack"/>).</summary>
    public bool CanRedo => _canRedo;

    /// <summary>Gets the ephemeral view state.</summary>
    public DocumentViewState ViewState { get; }

    /// <summary>
    /// Gets or sets the engine-owned native handle (e.g. the PDFium document). Disposed with the document.
    /// </summary>
    public IAsyncDisposable? EngineHandle
    {
        get => _engineHandle;
        set => SetProperty(ref _engineHandle, value);
    }

    /// <summary>Gets a value indicating whether <see cref="DisposeAsync"/> has run.</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>Returns <see langword="true"/> when every flag of <paramref name="capability"/> is present.</summary>
    /// <param name="capability">The capability (or capabilities) to test.</param>
    /// <returns>Whether the capability is present.</returns>
    public bool HasCapability(DocumentCapabilities capability) => _capabilities.HasAll(capability);

    /// <summary>Returns the payload as <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The expected payload type.</typeparam>
    /// <returns>The payload.</returns>
    /// <exception cref="InvalidOperationException">The payload is of another type.</exception>
    public T GetPayload<T>()
        where T : MediaPayload
        => _payload as T ?? throw new InvalidOperationException($"The document payload is a {_payload.GetType().Name}, not a {typeof(T).Name}.");

    /// <summary>Returns the view state as <typeparamref name="T"/>.</summary>
    /// <typeparam name="T">The expected view state type.</typeparam>
    /// <returns>The view state.</returns>
    /// <exception cref="InvalidOperationException">The view state is of another type.</exception>
    public T GetViewState<T>()
        where T : DocumentViewState
        => ViewState as T ?? throw new InvalidOperationException($"The document view state is a {ViewState.GetType().Name}, not a {typeof(T).Name}.");

    /// <summary>Disposes the engine handle and releases the undo history. Safe to call more than once.</summary>
    /// <returns>A task that completes when the engine handle is disposed.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        UndoStack.StateChanged -= OnUndoStackStateChanged;
        var handle = Interlocked.Exchange(ref _engineHandle, null);
        try
        {
            UndoStack.ClearHistory();
        }
        finally
        {
            if (handle is not null)
            {
                await handle.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc />
    public override string ToString() => $"{DisplayName} ({Kind}, {Id})";

    private static string DeriveDisplayName(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return UntitledDisplayName;
        }

        var name = Path.GetFileName(filePath);
        return string.IsNullOrWhiteSpace(name) ? UntitledDisplayName : name;
    }

    private void OnUndoStackStateChanged(object? sender, EventArgs e)
    {
        var dirty = UndoStack.IsDirty;
        var canUndo = UndoStack.CanUndo;
        var canRedo = UndoStack.CanRedo;
        SetProperty(ref _isDirty, dirty, nameof(IsDirty));
        SetProperty(ref _canUndo, canUndo, nameof(CanUndo));
        SetProperty(ref _canRedo, canRedo, nameof(CanRedo));
    }
}
