using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D;

/// <summary>Reading an in-place document's file again (a restored version, File › Revert To).</summary>
public sealed partial class Scene3DSession
{
    /// <summary>Every kind of change: a reload replaces the whole scene.</summary>
    internal const SceneChangeKind ReloadChangeKinds = SceneChangeKind.Transform | SceneChangeKind.Visibility | SceneChangeKind.Material
        | SceneChangeKind.Topology | SceneChangeKind.Cameras | SceneChangeKind.Stage | SceneChangeKind.Geometry;

    /// <summary>The file of a reload that released the stage but could not open the file again (the next reload retries it).</summary>
    private string? _pendingReloadPath;

    /// <inheritdoc />
    /// <remarks>
    /// True for a native single-layer USD document edited in place (also after Save As), and after a reload that could not open
    /// the file, so that the caller can put the previous file back and read it again.
    /// </remarks>
    public bool CanReloadFromDisk
        => Volatile.Read(ref _disposed) == 0
           && (Volatile.Read(ref _pendingReloadPath) is not null
               || (IsNative && _import is null && !_forked && _policy == Scene3DEditMode.EditInPlace && Scene3DEditPolicy.IsUsd(_format) && InPlaceFile is not null));

    /// <summary>Gets the file that Save writes in place, or <see langword="null"/>.</summary>
    private string? InPlaceFile => _saveTarget?.Path ?? _inPlacePath;

    /// <inheritdoc />
    /// <remarks>
    /// The file is first opened and extracted in the engine's helper process (as on open), then a copy of it is opened and
    /// extracted on the worker thread, while the current stage stays as it is: a damaged file, one that OpenUSD cannot read or
    /// one over the budgets throws <see cref="InvalidDataException"/> and changes nothing. Only then is the current stage (with
    /// its Storm renderer and undo records) released - OpenUSD shares layers by identifier, so a stage opened while the old one
    /// is alive would get the old in-memory layer back - and the file opened again. Should that still fail (the file was
    /// replaced or locked in between), the session has no stage until the next successful reload and the exception is rethrown.
    /// </remarks>
    public async Task ReloadFromDiskAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (!CanReloadFromDisk)
        {
            throw new NotSupportedException(_policy == Scene3DEditMode.ViewOnly
                ? ViewOnlyReason
                : "Only a single-file USD document that is edited in place can be read again from its file.");
        }

        var path = Volatile.Read(ref _pendingReloadPath) ?? InPlaceFile!;
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            throw new FileNotFoundException($"\"{file.Name}\" no longer exists.", path);
        }

        var engineDirectory = Pv3dLibrary.LoadedDirectory ?? throw new NotSupportedException(_engine.Capabilities.Reason ?? "The 3D engine is not available.");
        await DocumentCheck.RunAsync(engineDirectory, path, _engine.Options.DocumentCheckTimeLimit ?? DocumentCheck.DefaultTimeLimit(file.Length), _engine.Logger, ct).ConfigureAwait(true); // the document is updated on the caller's thread

        var multiLayer = false;
        await _engine.Worker.InvokeAsync(token => multiLayer = ReloadOnWorker(path, token), ct).ConfigureAwait(true);
        UpdateDocumentAfterReload(path, multiLayer);
    }

    /// <summary>Replaces the stage with the file (worker thread); returns whether the new stage composes several layers.</summary>
    private bool ReloadOnWorker(string path, CancellationToken ct)
    {
        ThrowIfDisposed();
        if (Volatile.Read(ref _pendingReloadPath) is null)
        {
            ValidateOnWorker(path);
        }

        ct.ThrowIfCancellationRequested(); // the last point at which the session is still unchanged

        // Released first: a stage opened while this one is alive would share its (edited) root layer.
        NativeStorm.Destroy(_storm);
        _storm = 0;
        _stormFailure = null;
        _applied.Clear();
        var previous = _stage;
        _stage = null;
        _builder = null;
        previous?.Dispose();
        Volatile.Write(ref _pendingReloadPath, path);

        NativeStage? stage = null;
        try
        {
            stage = NativeStage.Open(path);
            _assetCache.Clear(); // textures inside a package may differ in the file now
            var builder = new NativeSceneBuilder(stage, _engine.Options.Budget, _assetCache) { RefineLevel = _engine.Options.RefineLevel };
            builder.Rebuild(double.NaN, reuseGeometry: false);
            var info = builder.Info;
            var time = double.NaN;
            if ((info.flags & Pv3d.StageHasAnimation) != 0)
            {
                var start = double.IsFinite(info.start_time_code) ? info.start_time_code : 0;
                var end = double.IsFinite(info.end_time_code) ? Math.Max(start, info.end_time_code) : start;
                var current = Volatile.Read(ref _time);
                time = double.IsFinite(current) && current >= start && current <= end ? current : start;
                builder.Rebuild(time, reuseGeometry: true);
            }

            var multiLayer = (info.flags & Pv3d.StageMultiLayer) != 0;
            _stage = stage;
            stage = null;
            _builder = builder;
            Volatile.Write(ref _time, time);
            _hasGaussianSplats = builder.HasGaussianSplats;
            _policy = Scene3DEditPolicy.Decide(_format, multiLayer, nativeAvailable: true);
            _forked = false;
            _inPlacePath = path;
            _externalFiles = CollectExternalFiles(_stage, path);
            _saveTarget = null; // the stage is backed by the file itself now: Save writes it in place
            _importTextureFolder = null;
            lock (_sessionWarnings)
            {
                _sessionWarnings.Clear();
            }

            Volatile.Write(ref _pendingReloadPath, null);
            Publish(builder.CreateSnapshot(_format, SessionWarnings(), ++_revision));
            RaiseChanged(new SceneChange(_revision, [], ReloadChangeKinds));
            return multiLayer;
        }
        catch
        {
            stage?.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Opens and extracts a copy of <paramref name="path"/> (another layer identifier, so the open stage is not shared) and
    /// throws <see cref="InvalidDataException"/> when that fails (worker thread).
    /// </summary>
    private void ValidateOnWorker(string path)
    {
        var folder = CreateTempSubfolder("reload");
        try
        {
            var copy = Path.Combine(folder, Path.GetFileName(path));
            File.Copy(path, copy);
            using var probe = NativeStage.Open(copy);
            var builder = new NativeSceneBuilder(probe, _engine.Options.Budget, new Dictionary<string, byte[]>(StringComparer.Ordinal)) { RefineLevel = _engine.Options.RefineLevel };
            builder.Rebuild(double.NaN, reuseGeometry: false);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException or ObjectDisposedException or InvalidDataException))
        {
            throw new InvalidDataException($"\"{Path.GetFileName(path)}\" cannot be opened: {ex.Message}", ex);
        }
        finally
        {
            TryDeleteDirectory(folder);
        }
    }

    /// <summary>Brings the document's persistence mode and 3D state in line with the reloaded stage (caller's thread).</summary>
    private void UpdateDocumentAfterReload(string path, bool multiLayer)
    {
        if (_document is null || !_document.TryGetTarget(out var document) || document.IsDisposed)
        {
            return;
        }

        if (document.PersistenceMode != PersistenceMode.ReadOnly)
        {
            document.PersistenceMode = Scene3DEditPolicy.GetPersistenceMode(_policy, _forked, document.PersistenceMode == PersistenceMode.AutoSaveWithLocalSnapshots ? PersistenceMode.AutoSaveWithLocalSnapshots : PersistenceMode.ExplicitSave);
        }

        var snapshot = Snapshot;
        if (document.Payload is Scene3DState state)
        {
            state.IsMultiLayerUsd = multiLayer;
            state.HasGaussianSplats = _hasGaussianSplats;
            state.HasVolumetrics = snapshot.Volumes.Count > 0;
            state.StageUpAxis = snapshot.StageInfo.UpAxis;
            state.MetersPerUnit = snapshot.StageInfo.MetersPerUnit;
        }

        try
        {
            document.Metadata.FileSizeBytes = new FileInfo(path).Length;
        }
        catch (IOException)
        {
            // The size is informational.
        }
    }
}
