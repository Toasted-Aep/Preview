using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.App.Versions;

/// <summary>
/// One 3D scene as a single "page" of the Version History browser, drawn offline by the <see cref="Scene3DPreviewRenderer"/>.
/// The live document is drawn from its open session as it is now (unsaved edits included). A version is drawn from its file:
/// each render opens the file in a temporary read-only session, draws it and closes it again, and the image is kept in the
/// <see cref="Scene3DThumbnailCache"/> by content hash. Textures and layers next to the document are read from its folder as they
/// are now: a version holds the document alone, which <see cref="Note"/> says when it matters.
/// </summary>
internal sealed class Scene3DPagePreviewSource : IPagePreviewSource
{
    /// <summary>The width a version is first drawn at (the pane asks again for more when it is wider).</summary>
    public const int PreferredWidth = 1280;

    /// <summary>The <see cref="Note"/> of a version that was drawn with files from the document's folder.</summary>
    public const string CurrentFilesNote = "Textures and linked files are the current ones. Versions keep only the document.";

    private static readonly SizeD NaturalSize = new(1600, 1600 / Scene3DPreviewRenderer.Aspect);

    private readonly Scene3DPreviewRenderer _renderer;
    private readonly Scene3DPreviewLook _look;
    private readonly IScene3DSession? _live;
    private readonly IScene3DEngine? _engine;
    private readonly string? _versionPath;
    private readonly string? _assetFolder;
    private readonly string? _cacheKey;
    private ImageFrameBuffer? _incomplete;

    private Scene3DPagePreviewSource(Scene3DPreviewRenderer renderer, Scene3DPreviewLook look, IScene3DSession? live, IScene3DEngine? engine, string? versionPath, string? contentHash, string? assetFolder)
    {
        _renderer = renderer;
        _look = look;
        _live = live;
        _engine = engine;
        _versionPath = versionPath;
        _assetFolder = assetFolder;
        _cacheKey = contentHash is null ? null : Scene3DThumbnailCache.KeyFor(contentHash, assetFolder);
    }

    /// <inheritdoc />
    public int PageCount => 1;

    /// <inheritdoc />
    public bool IsPaper => false;

    /// <inheritdoc />
    public string? Note { get; private set; }

    /// <summary>Creates the source of the live document.</summary>
    /// <param name="session">The live document's session.</param>
    /// <param name="renderer">The preview renderer.</param>
    /// <param name="look">The appearance.</param>
    /// <returns>The source.</returns>
    public static Scene3DPagePreviewSource ForLive(IScene3DSession session, Scene3DPreviewRenderer renderer, Scene3DPreviewLook look)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(look);
        return new Scene3DPagePreviewSource(renderer, look, session, null, null, null, null);
    }

    /// <summary>Creates the source of a version extracted to <paramref name="path"/>.</summary>
    /// <param name="engine">The 3D engine that opens the file.</param>
    /// <param name="path">The temporary copy of the version.</param>
    /// <param name="contentHash">The version's content hash (cache key).</param>
    /// <param name="assetFolder">The folder of the live document, where its textures and layers are, or <see langword="null"/>.</param>
    /// <param name="renderer">The preview renderer.</param>
    /// <param name="look">The appearance.</param>
    /// <returns>The source.</returns>
    public static Scene3DPagePreviewSource ForVersion(IScene3DEngine engine, string path, string contentHash, string? assetFolder, Scene3DPreviewRenderer renderer, Scene3DPreviewLook look)
    {
        ArgumentNullException.ThrowIfNull(engine);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(contentHash);
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(look);
        return new Scene3DPagePreviewSource(renderer, look, null, engine, path, contentHash, assetFolder);
    }

    /// <inheritdoc />
    public SizeD GetPageSize(int index)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(index, 0);
        return NaturalSize;
    }

    /// <summary>Draws the version once at <see cref="PreferredWidth"/> (or finds it in the cache), so that a version that cannot be opened is reported at once.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task.</returns>
    /// <exception cref="InvalidDataException">The version cannot be opened.</exception>
    public Task PrepareAsync(CancellationToken ct) => RenderAsync(0, PreferredWidth, ct);

    /// <inheritdoc />
    public async Task<ImageFrameBuffer> RenderAsync(int index, int pixelWidth, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNotEqual(index, 0);
        if (_live is { } session)
        {
            return await _renderer.RenderAsync(session.Snapshot, session.TimeCode, pixelWidth, _look, ct).ConfigureAwait(true);
        }

        if (Scene3DThumbnailCache.TryGet(_cacheKey!, pixelWidth) is { } cached)
        {
            Note = cached.UsesExternalFiles ? CurrentFilesNote : null;
            return cached.Image;
        }

        if (_incomplete is { } drawn && drawn.Width >= Scene3DPreviewRenderer.SizeFor(pixelWidth).Width * 0.9)
        {
            return drawn;
        }

        var document = await Scene3DVersionFiles.OpenReadOnlyAsync(_engine!, _versionPath!, _assetFolder, ct).ConfigureAwait(true);
        try
        {
            var version = _engine!.GetSession(document);

            // A volume in a USD scene is a .vdb file next to it, unless the scene is a package.
            var files = version.ExternalFiles;
            var usesExternalFiles = files.Count > 0 || (version.Snapshot.Volumes.Count > 0 && !_versionPath!.EndsWith(".usdz", StringComparison.OrdinalIgnoreCase));
            var stamps = Scene3DThumbnailCache.Stamp(files);
            var image = await _renderer.RenderAsync(version.Snapshot, version.TimeCode, Math.Max(pixelWidth, PreferredWidth), _look, ct).ConfigureAwait(true);
            if (version.Warnings.Count == 0)
            {
                Scene3DThumbnailCache.Add(_cacheKey!, image, stamps, usesExternalFiles);
            }
            else
            {
                _incomplete = image; // a missing file may be back the next time the version is selected
            }

            Note = usesExternalFiles ? CurrentFilesNote : null;
            return image;
        }
        finally
        {
            await document.DisposeAsync().ConfigureAwait(true);
        }
    }
}
