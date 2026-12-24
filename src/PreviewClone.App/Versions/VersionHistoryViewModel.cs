using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Versions;

/// <summary>A version opened for the right-hand pane: a read-only document on a temporary copy, and its page source.</summary>
/// <param name="Item">The timeline entry.</param>
/// <param name="Document">
/// The read-only document (owned by the view model), or <see langword="null"/> for a 3D version, which is opened only while it is
/// drawn (<see cref="Scene3DPagePreviewSource"/>).
/// </param>
/// <param name="Source">The pages.</param>
internal sealed record VersionPreview(VersionTimelineItem Item, PreviewDocument? Document, IPagePreviewSource Source);

/// <summary>
/// State and engine work of the Version History browser (M3-DESIGN §8): the timeline of the live document's versions and the
/// selected version opened by the normal engines from a temporary copy as a read-only document. Single-file USD scenes are
/// drawn offline with the Direct3D 12 renderer (<see cref="Scene3DPreviewRenderer"/>); without the native engine or renderer
/// both panes show the document-type icon with the reason. The view drives it; all members are called on the UI thread.
/// </summary>
internal sealed class VersionHistoryViewModel : IAsyncDisposable
{
    /// <summary>Password prompt used when a version of an encrypted PDF does not open with the live document's password.</summary>
    /// <param name="fileName">The file name shown.</param>
    /// <param name="wasIncorrect">Whether a password was tried.</param>
    /// <returns>The password, or <see langword="null"/> to cancel.</returns>
    public delegate Task<string?> PasswordPrompt(string fileName, bool wasIncorrect);

    private readonly VersioningShell _versioning;
    private readonly EngineServices _engines;
    private readonly string _tempRoot;
    private readonly IOverlayRasterizer? _rasterizer;
    private readonly PasswordPrompt _passwordPrompt;
    private readonly ILogger _logger;
    private VersionPreview? _preview;
    private string? _previewFolder;
    private Scene3DPreviewRenderer? _renderer3D;
    private string? _renderer3DReason;
    private bool _renderer3DResolved;
    private int _openSequence;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="VersionHistoryViewModel"/> class.</summary>
    /// <param name="document">The live document.</param>
    /// <param name="versioning">The shell versioning service.</param>
    /// <param name="engines">The engine services.</param>
    /// <param name="paths">The application paths (temporary copies go under <see cref="AppPaths.TempFolder"/>).</param>
    /// <param name="rasterizer">The overlay rasterizer for the live image's markup, if any.</param>
    /// <param name="passwordPrompt">The password prompt.</param>
    /// <param name="logger">The logger.</param>
    public VersionHistoryViewModel(
        PreviewDocument document,
        VersioningShell versioning,
        EngineServices engines,
        AppPaths paths,
        IOverlayRasterizer? rasterizer,
        PasswordPrompt passwordPrompt,
        ILogger logger)
    {
        Document = document ?? throw new ArgumentNullException(nameof(document));
        _versioning = versioning ?? throw new ArgumentNullException(nameof(versioning));
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        ArgumentNullException.ThrowIfNull(paths);
        _tempRoot = Path.Combine(paths.TempFolder, "Versions");
        _rasterizer = rasterizer;
        _passwordPrompt = passwordPrompt ?? throw new ArgumentNullException(nameof(passwordPrompt));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Gets the live document.</summary>
    public PreviewDocument Document { get; }

    /// <summary>Gets the timeline, newest first (empty until <see cref="LoadAsync"/>).</summary>
    public IReadOnlyList<VersionTimelineItem> Items { get; private set; } = [];

    /// <summary>Gets the number of stored snapshots behind <see cref="Items"/>.</summary>
    public int SnapshotCount { get; private set; }

    /// <summary>Gets the version shown on the right, if any.</summary>
    public VersionPreview? Preview => _preview;

    /// <summary>Gets a value indicating whether Restore is available for the live document.</summary>
    public bool CanRestore => _versioning.CanRestore(Document);

    /// <summary>Loads the timeline.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    public async Task LoadAsync(CancellationToken ct)
    {
        var versions = await _versioning.ListVersionsAsync(Document, ct).ConfigureAwait(true);
        var currentHash = await VersioningShell.HashFileAsync(Document.FilePath, ct).ConfigureAwait(true);
        SnapshotCount = versions.Count;
        Items = VersionTimelineItem.Build(versions, currentHash);
    }

    /// <summary>Creates the page source of the live document (left pane).</summary>
    /// <returns>The source, or <see langword="null"/> when the document cannot be rendered.</returns>
    public IPagePreviewSource? CreateLiveSource() => CreateSource(Document, _rasterizer);

    /// <summary>
    /// Opens <paramref name="item"/> as a read-only document from a temporary copy (the previous preview is closed).
    /// Returns <see langword="null"/> when a newer request superseded this one or the user cancelled a password prompt.
    /// </summary>
    /// <param name="item">The timeline entry.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The preview, or <see langword="null"/>.</returns>
    /// <exception cref="InvalidDataException">The version cannot be opened.</exception>
    public async Task<VersionPreview?> OpenAsync(VersionTimelineItem item, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(item);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var sequence = ++_openSequence;
        await ClosePreviewAsync().ConfigureAwait(true);
        if (Document.Kind == DocumentKind.Scene3D)
        {
            return await Open3DAsync(item, sequence, ct).ConfigureAwait(true);
        }

        var folder = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N")[..12]);
        var fileName = FileName;
        var path = Path.Combine(folder, fileName);
        PreviewDocument? opened = null;
        try
        {
            Directory.CreateDirectory(folder);
            await _versioning.ExtractAsync(item.Version, path, ct).ConfigureAwait(true);
            if (sequence != _openSequence)
            {
                return null;
            }

            opened = await OpenReadOnlyAsync(path, ct).ConfigureAwait(true);
            if (opened is null || sequence != _openSequence || _disposed)
            {
                return null;
            }

            var source = CreateSource(opened, rasterizer: null)
                ?? throw new InvalidDataException("This version cannot be shown.");
            _preview = new VersionPreview(item, opened, source);
            _previewFolder = folder;
            opened = null;
            folder = null;
            return _preview;
        }
        finally
        {
            if (opened is not null)
            {
                await DisposeQuietlyAsync(opened).ConfigureAwait(true);
            }

            if (folder is not null)
            {
                DeleteFolder(folder);
            }
        }
    }

    /// <summary>Closes the right-hand preview document and deletes its temporary copy.</summary>
    /// <returns>A task.</returns>
    public async Task ClosePreviewAsync()
    {
        var preview = _preview;
        var folder = _previewFolder;
        _preview = null;
        _previewFolder = null;
        if (preview?.Document is { } document)
        {
            await DisposeQuietlyAsync(document).ConfigureAwait(true);
        }

        if (folder is not null)
        {
            DeleteFolder(folder);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _openSequence++;
        await ClosePreviewAsync().ConfigureAwait(true);
        _renderer3D?.Dispose();
        _renderer3D = null;
    }

    private string FileName => Path.GetFileName(Document.FilePath) is { Length: > 0 } name ? name : Document.DisplayName;

    /// <summary>Returns the shared 3D preview renderer, or <see langword="null"/> with the reason previews cannot be drawn.</summary>
    private Scene3DPreviewRenderer? Renderer3D(out string? reason)
    {
        if (!_renderer3DResolved)
        {
            _renderer3DResolved = true;
            try
            {
                _renderer3D = Scene3DPreviewRenderer.TryCreate(_engines, _logger, out _renderer3DReason);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "The 3D version preview renderer is unavailable.");
                _renderer3DReason = ex.Message;
            }
        }

        reason = _renderer3DReason;
        return _renderer3D;
    }

    private static PreviewPlaceholderSource Placeholder3D(string what, string? reason)
        => new(Scene3DPreviewRenderer.DocumentGlyph, $"{what} can’t be drawn on this PC. {reason ?? "The 3D renderer is not available."}");

    /// <summary>
    /// Opens a 3D version: its temporary copy is drawn once (opened read-only, rendered, closed; or found in the cache) so a version
    /// that cannot be opened is reported here; later renders at other sizes open the copy again.
    /// </summary>
    private async Task<VersionPreview?> Open3DAsync(VersionTimelineItem item, int sequence, CancellationToken ct)
    {
        if (Renderer3D(out var reason) is not { } renderer || _engines.Scene3DEngine is not { } engine)
        {
            _preview = new VersionPreview(item, null, Placeholder3D("A preview of this version", reason));
            return _preview;
        }

        var folder = Path.Combine(_tempRoot, Guid.NewGuid().ToString("N")[..12]);
        var path = Path.Combine(folder, FileName);
        try
        {
            Directory.CreateDirectory(folder);
            await _versioning.ExtractAsync(item.Version, path, ct).ConfigureAwait(true);
            if (sequence != _openSequence)
            {
                return null;
            }

            var source = Scene3DPagePreviewSource.ForVersion(engine, path, item.Version.ContentHash, Path.GetDirectoryName(Document.FilePath), renderer, Scene3DPreviewLook.For(Document));
            await source.PrepareAsync(ct).ConfigureAwait(true);
            if (sequence != _openSequence || _disposed)
            {
                return null;
            }

            _logger.LogInformation("Drew the preview of 3D version {Version} ({Reason}).", item.Version.Id.Value, item.Version.Reason);

            _preview = new VersionPreview(item, null, source);
            _previewFolder = folder;
            folder = null;
            return _preview;
        }
        finally
        {
            if (folder is not null)
            {
                DeleteFolder(folder);
            }
        }
    }

    private IPagePreviewSource? CreateSource(PreviewDocument document, IOverlayRasterizer? rasterizer)
    {
        if (document.IsDisposed)
        {
            return null;
        }

        return document.Payload switch
        {
            PdfDocState pdf when _engines.GetPdfHandle(document) is { } handle => new PdfPagePreviewSource(handle, pdf),
            ImageDocState { Frames.Count: > 0 } => new ImagePagePreviewSource(document, rasterizer),
            Scene3DState => CreateLive3DSource(document),
            _ => null,
        };
    }

    private IPagePreviewSource? CreateLive3DSource(PreviewDocument document)
    {
        if (Renderer3D(out var reason) is not { } renderer || _engines.Scene3DEngine is not { } engine)
        {
            return Placeholder3D("The current scene", reason);
        }

        try
        {
            return Scene3DPagePreviewSource.ForLive(engine.GetSession(document), renderer, Scene3DPreviewLook.For(document));
        }
        catch (Exception ex) when (ex is ArgumentException or ObjectDisposedException or InvalidOperationException)
        {
            _logger.LogWarning(ex, "The live 3D document has no session to draw.");
            return null;
        }
    }

    private async Task<PreviewDocument?> OpenReadOnlyAsync(string path, CancellationToken ct)
    {
        var engine = _engines.GetEngine(Document.Kind)
            ?? throw new InvalidDataException($"The {Document.Kind} engine is not installed in this build.");
        var password = (Document.EngineHandle as IPdfDocumentHandle)?.OpenPassword;
        var prompted = false;
        while (true)
        {
            try
            {
                return await engine.OpenAsync(new FileDocumentSource(path), new DocumentOpenOptions(password, PersistenceMode.ReadOnly), ct).ConfigureAwait(true);
            }
            catch (PasswordRequiredException ex)
            {
                // An older version may have had another password than the one that opened the live document.
                password = await _passwordPrompt(Path.GetFileName(Document.FilePath) ?? Document.DisplayName, prompted || ex.WasPasswordIncorrect).ConfigureAwait(true);
                prompted = true;
                if (password is null)
                {
                    return null;
                }
            }
        }
    }

    private async Task DisposeQuietlyAsync(PreviewDocument document)
    {
        try
        {
            await document.DisposeAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Closing a version preview failed.");
        }
    }

    private void DeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "The temporary version copy {Folder} could not be deleted yet.", folder);
        }
    }
}
