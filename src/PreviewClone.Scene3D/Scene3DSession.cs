using System.Numerics;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Import;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D;

/// <summary>A request for one OpenUSD Storm frame (the renderer's external-frame provider adapts to this).</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Camera">The viewing camera.</param>
/// <param name="TimeCode">The time code.</param>
/// <param name="ClearColor">The linear background colour.</param>
/// <param name="Selection">Selected prim paths (highlighted by Storm), or <see langword="null"/>.</param>
/// <param name="View">
/// The world-to-view matrix (row vectors), or <see langword="null"/> for <see cref="CameraState.GetViewMatrix"/> (stereo eyes and
/// offline overrides pass theirs).
/// </param>
/// <param name="Projection">
/// The renderer's projection (Direct3D convention, e.g. reverse-Z or an off-axis stereo frustum), or <see langword="null"/> for a
/// symmetric frustum from <paramref name="Camera"/>. Its x/y terms are kept and the depth rows are rebuilt for OpenGL from the
/// camera's near/far planes (<see cref="Scene3DSession.ToGlProjection"/>), so Storm frames line up with the overlay.
/// </param>
/// <param name="Environment">
/// The environment that lights the scene together with its own lights, or <see langword="null"/> for the scene's lights only (a
/// head light when it has none).
/// </param>
/// <remarks>
/// The renderer's <c>ExternalFrameProvider</c> (PreviewClone.Rendering3D) maps onto <see cref="Scene3DSession.RenderStormFrameAsync"/>:
/// <c>new StormFrameRequest(r.Width, r.Height, r.Camera, r.TimeCode, clear, selection, r.View, r.Projection, environment)</c>, then
/// <c>new ExternalFrame(f.Width, f.Height, f.Rgba16F)</c>.
/// </remarks>
public sealed record StormFrameRequest(
    int Width,
    int Height,
    CameraState Camera,
    double TimeCode,
    Vector4 ClearColor,
    IReadOnlyCollection<string>? Selection = null,
    Matrix4x4? View = null,
    Matrix4x4? Projection = null,
    StormEnvironment? Environment = null);

/// <summary>An environment that lights Storm frames in addition to the stage's own lights.</summary>
/// <param name="MapPath">The path of a latitude-longitude Radiance (.hdr) map; a stage with a dome light keeps its own, because Storm supports a single dome.</param>
/// <param name="KeyLightDirection">The direction towards the key light in the space of the map (Y up).</param>
/// <param name="KeyLightIrradiance">The linear irradiance of the key light on a surface facing it (zero for none).</param>
public sealed record StormEnvironment(string MapPath, Vector3 KeyLightDirection = default, Vector3 KeyLightIrradiance = default);

/// <summary>One Storm frame: RGBA16F pixels (8 bytes per pixel, rows top to bottom).</summary>
/// <param name="Width">Width in pixels.</param>
/// <param name="Height">Height in pixels.</param>
/// <param name="Rgba16F">The pixels.</param>
public sealed record StormFrame(int Width, int Height, ReadOnlyMemory<byte> Rgba16F);

/// <summary>
/// One open 3D document (M4-DESIGN §4). USD/VDB documents (and imports after their first edit, save or export) are backed
/// by a native stage on the engine's <see cref="UsdWorker"/> thread; PLY/STL/glTF imports start as managed snapshots.
/// Edits go through the native engine and are reverted with its undo tokens; the first edit of a fork-on-edit document
/// forks it (<see cref="PersistenceMode.CopyOnEditForked"/>, subtitle "Edited copy"). <see cref="Changed"/> is raised on the
/// worker thread (or the caller's thread for managed-only documents).
/// </summary>
public sealed partial class Scene3DSession : IScene3DSession
{
    private readonly Scene3DEngine _engine;
    private readonly List<AppliedEntry> _applied = [];
    private readonly Dictionary<string, byte[]> _assetCache = new(StringComparer.Ordinal);
    private readonly List<string> _sessionWarnings = [];
    private IReadOnlyList<string> _externalFiles = [];
    private readonly object _gate = new();
    private NativeStage? _stage;
    private NativeSceneBuilder? _builder;
    private ImportedScene? _import;
    private ulong _storm;
    private string? _stormFailure;
    private SceneSnapshot _snapshot;
    private long _revision;
    private double _time;
    private Scene3DEditMode _policy;
    private bool _forked;
    private Format3D _format;
    private string? _inPlacePath;
    private SaveTarget? _saveTarget;
    private string? _tempFolder;
    private string? _sourceCopyFolder;
    private string? _importTextureFolder;
    private bool _hasGaussianSplats;
    private WeakReference<PreviewDocument>? _document;
    private int _disposed;

    private Scene3DSession(Scene3DEngine engine, Format3D format, SceneSnapshot initial)
    {
        _engine = engine;
        _format = format;
        _snapshot = initial;
    }

    /// <inheritdoc />
    public event EventHandler<SceneChange>? Changed;

    /// <inheritdoc />
    public SceneSnapshot Snapshot => Volatile.Read(ref _snapshot);

    /// <inheritdoc />
    public double TimeCode => Volatile.Read(ref _time);

    /// <inheritdoc />
    public Scene3DEditMode EditPolicy => _policy;

    /// <inheritdoc />
    public bool IsForked => _forked;

    /// <inheritdoc />
    public IReadOnlyList<string> Warnings
    {
        get
        {
            var stage = Snapshot.StageInfo.Warnings;
            lock (_sessionWarnings)
            {
                return _sessionWarnings.Count == 0 ? stage : [.. stage.Union(_sessionWarnings, StringComparer.Ordinal)];
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> ExternalFiles => Volatile.Read(ref _externalFiles);

    /// <summary>Gets what the last <see cref="ExportUsdAsync"/> had to leave out or change, for the export result.</summary>
    internal IReadOnlyList<string> LastExportWarnings { get; private set; } = [];

    /// <summary>Gets the format of the document (changes after Save As).</summary>
    public Format3D SourceFormat => _format;

    /// <summary>Gets a value indicating whether the scene holds real 3D Gaussian splats (PLY 3DGS or a USD particle field).</summary>
    public bool HasGaussianSplats => _hasGaussianSplats;

    /// <summary>Gets a value indicating whether the scene is backed by a native stage.</summary>
    public bool IsNative => _stage is not null;

    /// <summary>Gets why the document cannot be edited, or <see langword="null"/>.</summary>
    public string? ViewOnlyReason => _policy == Scene3DEditMode.ViewOnly
        ? $"{Scene3DEditPolicy.ViewOnlySubtitle}: {_engine.Capabilities.Reason ?? "the 3D engine is not available"}"
        : null;

    /// <summary>Gets why the last Storm frame could not be rendered, or <see langword="null"/>.</summary>
    public string? StormUnavailableReason => _stormFailure;

    /// <summary>Gets the subtitle shown next to the format ("Edited copy", "View only"), or <see langword="null"/>.</summary>
    public string? Subtitle => Scene3DEditPolicy.GetSubtitle(_policy, _forked);

    // -----------------------------------------------------------------------------------------------------------------
    // Creation
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>Opens a USD/VDB file on the engine's worker.</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="path">The file.</param>
    /// <param name="format">The format.</param>
    /// <param name="saveInPlace">Whether Save writes the file in place (false for temporary copies of streams).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The session.</returns>
    internal static async Task<Scene3DSession> OpenNativeAsync(Scene3DEngine engine, string path, Format3D format, bool saveInPlace, CancellationToken ct)
    {
        var session = new Scene3DSession(engine, format, EmptySnapshot(format));
        try
        {
            await engine.Worker.InvokeAsync(
                _ =>
                {
                    var stage = NativeStage.Open(path);
                    session._stage = stage;
                    session._builder = new NativeSceneBuilder(stage, engine.Options.Budget, session._assetCache) { RefineLevel = engine.Options.RefineLevel };
                    session._builder.Rebuild(double.NaN, reuseGeometry: false);
                    var info = session._builder.Info;
                    var start = double.IsFinite(info.start_time_code) ? info.start_time_code : 0;
                    session._time = (info.flags & Pv3d.StageHasAnimation) != 0 ? start : double.NaN;
                    if (!double.IsNaN(session._time))
                    {
                        session._builder.Rebuild(session._time, reuseGeometry: true);
                    }

                    session._hasGaussianSplats = session._builder.HasGaussianSplats;
                    session._policy = Scene3DEditPolicy.Decide(format, (info.flags & Pv3d.StageMultiLayer) != 0, nativeAvailable: true);
                    session._inPlacePath = saveInPlace && Scene3DEditPolicy.IsUsd(format) ? path : null;
                    session._externalFiles = session.CollectExternalFiles(stage, path);
                    session.Publish(session._builder.CreateSnapshot(format, session.SessionWarnings(), ++session._revision));
                },
                ct).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        return session;
    }

    /// <summary>Creates a session over a managed import.</summary>
    /// <param name="engine">The engine.</param>
    /// <param name="scene">The imported scene.</param>
    /// <returns>The session.</returns>
    internal static Scene3DSession FromImport(Scene3DEngine engine, ImportedScene scene)
    {
        var session = new Scene3DSession(engine, scene.Format, ImportConversion.ToSnapshot(scene, 1))
        {
            _import = scene,
            _revision = 1,
            _hasGaussianSplats = scene.HasGaussianSplats,
            _time = scene.EndTimeCode > scene.StartTimeCode ? scene.StartTimeCode : double.NaN,
        };
        session._policy = Scene3DEditPolicy.Decide(scene.Format, isMultiLayer: false, engine.Capabilities.NativeUsdAvailable);
        return session;
    }

    /// <summary>Attaches the document whose persistence mode and payload follow fork and Save As.</summary>
    /// <param name="document">The document.</param>
    internal void Attach(PreviewDocument document) => _document = new WeakReference<PreviewDocument>(document);

    // -----------------------------------------------------------------------------------------------------------------
    // Queries
    // -----------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScenePrimInfo>> GetPrimChildrenAsync(string primPath, CancellationToken ct = default)
    {
        ScenePath.Validate(primPath, nameof(primPath), allowRoot: true);
        ThrowIfDisposed();
        if (!IsNative)
        {
            return Snapshot.GetChildren(primPath);
        }

        return await _engine.Worker.InvokeAsync<IReadOnlyList<ScenePrimInfo>>(
            token =>
            {
                var stage = RequireStage();
                var result = new List<ScenePrimInfo>();
                foreach (var child in stage.GetChildren(primPath))
                {
                    token.ThrowIfCancellationRequested();
                    if (ScenePath.IsValidPrimPath(child))
                    {
                        result.Add(stage.GetPrimInfo(child, _time, out _));
                    }
                }

                return result;
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ScenePrimProperty>> GetPrimPropertiesAsync(string primPath, CancellationToken ct = default)
    {
        ScenePath.Validate(primPath, nameof(primPath));
        ThrowIfDisposed();
        if (!IsNative)
        {
            return _import is { } scene ? ImportConversion.GetProperties(scene, primPath, _time) : [];
        }

        return await _engine.Worker.InvokeAsync<IReadOnlyList<ScenePrimProperty>>(_ => RequireStage().GetProperties(primPath, _time), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Native stages read the authored common xform ops (with the pivot); imports decompose the node's local matrix.</remarks>
    public async Task<TransformTrs> GetTransformAsync(string primPath, CancellationToken ct = default)
    {
        ScenePath.Validate(primPath, nameof(primPath));
        ThrowIfDisposed();
        if (!IsNative)
        {
            var node = _import?.Nodes.FirstOrDefault(n => n.Path == primPath);
            var local = node?.Animation?.Evaluate(_time) ?? node?.Local ?? Matrix4x4.Identity;
            return TransformTrs.FromMatrix(local);
        }

        return await _engine.Worker.InvokeAsync(token => RequireStage().GetTransform(primPath, _time, out var flags), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>Native stages read the UsdPreviewSurface input; imports read the snapshot material's authored value.</remarks>
    public async Task<MaterialInputValue> GetMaterialChannelAsync(string materialPath, MaterialChannel channel, CancellationToken ct = default)
    {
        ScenePath.Validate(materialPath, nameof(materialPath));
        ThrowIfDisposed();
        if (!IsNative)
        {
            var material = Snapshot.FindMaterial(materialPath) ?? throw new ArgumentException($"{materialPath} is not a material.", nameof(materialPath));
            return MaterialInputValue.FromMaterial(material, channel);
        }

        return await _engine.Worker.InvokeAsync(_ => RequireStage().GetMaterialChannel(materialPath, channel), ct).ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Time
    // -----------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task SetTimeAsync(double timeCode, CancellationToken ct = default)
    {
        if (!double.IsFinite(timeCode))
        {
            throw new ArgumentOutOfRangeException(nameof(timeCode), timeCode, "The time code must be finite.");
        }

        ThrowIfDisposed();
        if (!IsNative)
        {
            SceneChange? change = null;
            lock (_gate)
            {
                if (_time.Equals(timeCode))
                {
                    return;
                }

                Volatile.Write(ref _time, timeCode);
                var current = Snapshot;
                if (current.Transforms.TimeVaryingPaths.Count > 0)
                {
                    Publish(new SceneSnapshot(current.StageInfo, current.Prims, current.Meshes, current.Materials, current.Cameras, current.Lights, current.SplatClouds, current.Volumes, current.Transforms, ++_revision));
                    change = new SceneChange(_revision, [.. current.Transforms.TimeVaryingPaths], SceneChangeKind.Transform);
                }
            }

            if (change is not null)
            {
                RaiseChanged(change);
            }

            return;
        }

        await _engine.Worker.InvokeAsync(
            _ =>
            {
                if (_time.Equals(timeCode))
                {
                    return;
                }

                Volatile.Write(ref _time, timeCode);
                if (RequireBuilder().MoveToTime(timeCode) is { } moved)
                {
                    Publish(_builder!.CreateSnapshot(_format, SessionWarnings(), ++_revision));
                    RaiseChanged(new SceneChange(_revision, [.. moved.Changed.Distinct()], SceneChangeKind.Transform | (moved.Geometry ? SceneChangeKind.Geometry : 0)));
                }
            },
            ct).ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Edits
    // -----------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async Task<Scene3DEdit> ApplyAsync(Scene3DEdit edit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(edit);
        ThrowIfDisposed();
        if (_policy == Scene3DEditMode.ViewOnly)
        {
            throw new InvalidOperationException(ViewOnlyReason);
        }

        var (applied, forkedNow) = await _engine.Worker.InvokeAsync(_ => ApplyOnWorker(edit), ct).ConfigureAwait(true);
        if (forkedNow)
        {
            UpdateDocument();
        }

        return applied;
    }

    /// <inheritdoc />
    public async Task RevertAsync(Scene3DEdit appliedEdit, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(appliedEdit);
        ThrowIfDisposed();
        await _engine.Worker.InvokeAsync(
            _ =>
            {
                var start = FindApplied(appliedEdit);
                if (start < 0)
                {
                    throw new InvalidOperationException("This edit was not applied by this document.");
                }

                // Native undo records are LIFO: a merged drag (one edit standing for a run of applied edits) is undone
                // by undoing the whole run, newest first.
                var stage = RequireStage();
                var end = ReferenceEquals(_applied[start].Edit, appliedEdit) ? start : _applied.Count - 1;
                for (var i = end; i >= start; i--)
                {
                    stage.Undo(_applied[i].Token);
                    _applied.RemoveAt(i);
                }

                Refresh(appliedEdit.ChangeKind, appliedEdit.AffectedPaths, rebuild: false);
            },
            ct).ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Persistence
    // -----------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public Task SaveAsync(CancellationToken ct = default) => SaveAsync(overwriteChangedFile: false, ct);

    /// <inheritdoc />
    public async Task SaveAsync(bool overwriteChangedFile, CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_policy == Scene3DEditMode.ViewOnly)
        {
            throw new InvalidOperationException(ViewOnlyReason);
        }

        if (Scene3DEditPolicy.SaveRequiresSaveAs(_policy, _forked))
        {
            throw new InvalidOperationException(Scene3DEditPolicy.ForkNotice);
        }

        var target = _saveTarget?.Path ?? _inPlacePath ?? throw new InvalidOperationException("This scene has not been saved as a USD file yet. Use Save As.");
        if (!overwriteChangedFile && await HasFileChangedAsync(ct).ConfigureAwait(false))
        {
            throw new Scene3DSaveConflictException(target);
        }

        // With an accepted overwrite this keeps the other program's version in the version history.
        await SnapshotVersionAsync(target, VersionReasons.BeforeSave, ct).ConfigureAwait(false);
        await _engine.Worker.InvokeAsync(
            _ =>
            {
                var stage = RequireStage();
                if (_saveTarget is { } saveTarget)
                {
                    if (!overwriteChangedFile && saveTarget.HasChanged())
                    {
                        throw new Scene3DSaveConflictException(target);
                    }

                    AddWarnings(WriteUsd(stage, saveTarget.Path, saveTarget.Format, saveTarget.Flags, _importTextureFolder));
                    _saveTarget = saveTarget with { Stamp = FileStamp.Of(saveTarget.Path) };
                    return;
                }

                if (overwriteChangedFile)
                {
                    stage.AcceptSource();
                }

                try
                {
                    stage.Save();
                }
                catch (Scene3DNativeException ex) when (ex.IsConflict)
                {
                    throw new Scene3DSaveConflictException(target, ex);
                }
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<bool> HasFileChangedAsync(CancellationToken ct = default)
    {
        ThrowIfDisposed();
        if (_saveTarget is { } target)
        {
            return target.HasChanged();
        }

        return _inPlacePath is not null && IsNative && await _engine.Worker.InvokeAsync(_ => RequireStage().SourceChanged(), ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task SaveAsAsync(string path, UsdSaveOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        if (_policy == Scene3DEditMode.ViewOnly)
        {
            throw new InvalidOperationException(ViewOnlyReason);
        }

        var full = Path.GetFullPath(path);
        CheckExtension(full, options.Format);
        var multiLayerAfter = false;
        await _engine.Worker.InvokeAsync(
            _ =>
            {
                var wasImport = _import is not null;
                if (wasImport)
                {
                    ConvertImportOnWorker();
                }

                var flatten = options.Flatten || wasImport || _importTextureFolder is not null;
                var flags = flatten ? Pv3d.ExportFlatten : 0u;
                AddWarnings(WriteUsd(RequireStage(), full, options.Format, flags, _importTextureFolder));
                multiLayerAfter = !flatten && (RequireBuilder().Info.flags & Pv3d.StageMultiLayer) != 0;
                _saveTarget = new SaveTarget(full, options.Format, flags, FileStamp.Of(full));
                _format = Scene3DEditPolicy.FormatFromExtension(Path.GetExtension(full)) ?? Format3D.Usd;
                _policy = Scene3DEditPolicy.Decide(_format, multiLayerAfter, nativeAvailable: true);
                _forked = false;
                if (wasImport)
                {
                    RequireBuilder().Rebuild(_time, reuseGeometry: false);
                }

                Publish(RequireBuilder().CreateSnapshot(_format, SessionWarnings(), ++_revision));
                RaiseChanged(new SceneChange(_revision, [], SceneChangeKind.Stage | (wasImport ? SceneChangeKind.Topology : 0)));
            },
            ct).ConfigureAwait(true);
        UpdateDocument(full, multiLayerAfter);
        await SnapshotVersionAsync(full, VersionReasons.Saved, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task ExportUsdAsync(string path, UsdExportOptions options, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        if (!_engine.Capabilities.NativeUsdAvailable)
        {
            throw new NotSupportedException(_engine.Capabilities.Reason ?? "USD export needs the x64 3D engine.");
        }

        var full = Path.GetFullPath(path);
        CheckExtension(full, options.Format);
        if (Scene3DEditPolicy.RequiresNonStandardConversionWarning(_format, _hasGaussianSplats))
        {
            AddWarning(Scene3DEditPolicy.NonStandardSplatConversionWarning);
        }

        await _engine.Worker.InvokeAsync(
            _ =>
            {
                var flags = 0u;
                if (options.Flatten || _import is not null)
                {
                    flags |= Pv3d.ExportFlatten;
                }

                if (options.CompressTextures)
                {
                    flags |= Pv3d.ExportCompressTextures;
                }

                if (options.CompressGeometry)
                {
                    flags |= Pv3d.ExportCompressGeometry;
                }

                if (options.AsciiForUsd && options.Format == UsdFileFormat.Usd)
                {
                    flags |= Pv3d.ExportAscii;
                }

                if (_import is { } scene)
                {
                    var folder = CreateTempSubfolder("export");
                    try
                    {
                        using var stage = ImportConversion.ToStage(scene, folder);
                        LastExportWarnings = WriteUsd(stage, full, options.Format, flags | Pv3d.ExportFlatten, Path.Combine(folder, "textures").Replace('\\', '/'));
                    }
                    finally
                    {
                        TryDeleteDirectory(folder);
                    }
                }
                else
                {
                    LastExportWarnings = WriteUsd(RequireStage(), full, options.Format, flags, _importTextureFolder);
                }

                if (options.UnpackToFolder && options.Format == UsdFileFormat.Usdz)
                {
                    var folder = Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full));
                    for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++)
                    {
                        folder = Path.Combine(Path.GetDirectoryName(full)!, $"{Path.GetFileNameWithoutExtension(full)} {n}");
                    }

                    NativeStage.UnpackUsdz(full, folder);
                }
            },
            ct).ConfigureAwait(false);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Storm
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Renders one frame with OpenUSD Storm (<c>pv3d_storm_render</c>, readback to RGBA16F). Returns <see langword="null"/>
    /// with <see cref="StormUnavailableReason"/> set when Storm is unavailable (no native stage, no GL 4.5, ARM64).
    /// </summary>
    /// <param name="request">The request.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The frame, or <see langword="null"/>.</returns>
    public async Task<StormFrame?> RenderStormFrameAsync(StormFrameRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Height);
        ThrowIfDisposed();
        if (!IsNative)
        {
            _stormFailure = _engine.Capabilities.NativeUsdAvailable
                ? "OpenUSD Storm renders USD stages; this import is shown with the D3D12 renderer until it is edited or saved as USD."
                : _engine.Capabilities.Reason;
            return null;
        }

        var capabilities = await _engine.ProbeStormAsync(ct).ConfigureAwait(false);
        if (!capabilities.StormAvailable)
        {
            _stormFailure = capabilities.Reason ?? "OpenUSD Storm is not available.";
            return null;
        }

        return await _engine.Worker.InvokeAsync<StormFrame?>(
            _ =>
            {
                var stage = RequireStage();
                if (_storm == 0)
                {
                    try
                    {
                        _storm = NativeStorm.Create(stage);
                    }
                    catch (Scene3DNativeException ex)
                    {
                        _stormFailure = ex.Message;
                        return null;
                    }
                }

                var aspect = (float)request.Width / request.Height;
                var projection = request.Projection is { } given
                    ? ToGlProjection(given, request.Camera.Near, request.Camera.Far)
                    : GlPerspective(request.Camera.VerticalFovRadians, aspect, request.Camera.Near, request.Camera.Far);
                var view = request.View ?? request.Camera.GetViewMatrix();
                var pixels = NativeStorm.Render(_storm, request.Width, request.Height, view, projection, request.TimeCode, request.ClearColor, request.Selection ?? [], request.Environment);
                _stormFailure = null;
                return new StormFrame(request.Width, request.Height, pixels);
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Returns an OpenGL-convention perspective matrix (clip z in [-1, 1]) in the row-vector layout Storm expects.</summary>
    /// <param name="fovY">The vertical field of view in radians.</param>
    /// <param name="aspect">Width / height.</param>
    /// <param name="near">Near plane.</param>
    /// <param name="far">Far plane.</param>
    /// <returns>The matrix.</returns>
    public static Matrix4x4 GlPerspective(float fovY, float aspect, float near, float far)
    {
        var f = 1f / MathF.Tan(fovY * 0.5f);
        return new Matrix4x4(
            f / aspect, 0, 0, 0,
            0, f, 0, 0,
            0, 0, (far + near) / (near - far), -1,
            0, 0, 2 * far * near / (near - far), 0);
    }

    /// <summary>
    /// Converts a right-handed perspective projection of any depth convention (e.g. <see cref="ReverseZProjection"/>) into the
    /// OpenGL convention Storm expects: the x/y terms (field of view, aspect and off-axis shift) are kept, and the depth rows
    /// map <paramref name="near"/>..<paramref name="far"/> to clip z in [-1, 1] (an infinite far plane is supported).
    /// </summary>
    /// <param name="projection">The projection (row vectors, −Z forward).</param>
    /// <param name="near">The near plane.</param>
    /// <param name="far">The far plane (may be +∞).</param>
    /// <returns>The OpenGL projection.</returns>
    public static Matrix4x4 ToGlProjection(Matrix4x4 projection, float near, float far)
    {
        if (!(near > 0f) || !float.IsFinite(near) || !(far > near))
        {
            throw new ArgumentOutOfRangeException(nameof(near), "The clipping range must satisfy 0 < near < far.");
        }

        var m = default(Matrix4x4);
        m.M11 = projection.M11;
        m.M22 = projection.M22;
        m.M31 = projection.M31;
        m.M32 = projection.M32;
        m.M34 = -1f;
        if (float.IsPositiveInfinity(far))
        {
            m.M33 = -1f;
            m.M43 = -2f * near;
        }
        else
        {
            m.M33 = (far + near) / (near - far);
            m.M43 = 2f * far * near / (near - far);
        }

        return m;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Disposal
    // -----------------------------------------------------------------------------------------------------------------

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_stage is not null && !_engine.Worker.IsDisposed)
        {
            try
            {
                await _engine.Worker.InvokeAsync(_ => CloseNativeOnWorker()).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // The engine shut down first; the process-wide engine closes stages on exit.
            }
        }

        TryDeleteDirectory(_tempFolder);
        TryDeleteDirectory(_sourceCopyFolder);
        _engine.Unregister(this);
    }

    /// <summary>Closes the native stage (engine shutdown; worker thread).</summary>
    internal void CloseNativeOnWorker()
    {
        NativeStorm.Destroy(_storm);
        _storm = 0;
        _applied.Clear();
        _stage?.Dispose();
        _stage = null;
        _builder = null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Worker-side implementation
    // -----------------------------------------------------------------------------------------------------------------

    private (Scene3DEdit Applied, bool ForkedNow) ApplyOnWorker(Scene3DEdit edit)
    {
        var forkedNow = false;
        if (_policy == Scene3DEditMode.ForkOnFirstEdit && !_forked)
        {
            if (_import is not null)
            {
                ConvertImportOnWorker();
            }

            _forked = true;
            forkedNow = true;
        }

        var stage = RequireStage();
        Scene3DEdit applied;
        ulong token;
        try
        {
            switch (edit)
            {
                case SetTransformEdit e:
                    token = stage.SetTransform(e.Path, _time, e.After);
                    applied = e with { };
                    break;
                case SetPivotEdit e:
                    token = stage.SetTransform(e.Path, _time, e.After);
                    applied = e with { };
                    break;
                case ResetPivotEdit e:
                    token = stage.SetTransform(e.Path, _time, e.After);
                    applied = e with { };
                    break;
                case SetVisibilityEdit e:
                    token = stage.SetVisibility(e.Path, e.After == PrimVisibility.Invisible);
                    applied = e with { };
                    break;
                case SetMaterialInputEdit e:
                    token = stage.SetMaterialChannel(e.MaterialPath, e.Channel, e.After);
                    applied = e with { };
                    break;
                case DuplicatePrimEdit e:
                    var newPath = stage.Duplicate(e.SourcePath, e.NewPath, out token);
                    applied = new DuplicatePrimEdit(e.SourcePath, newPath);
                    break;
                case AddCameraEdit e:
                    token = stage.AddCamera(e.Camera, e.CameraToWorld);
                    applied = e with { };
                    break;
                case RemoveCameraEdit e:
                    token = stage.RemoveCamera(e.Camera.Path);
                    applied = e with { };
                    break;
                case SetCameraEdit e:
                    token = stage.SetCamera(e.After);
                    applied = e with { };
                    break;
                case ReorientStageEdit e:
                    token = stage.SetUpAxis(e.After);
                    applied = e with { };
                    break;
                default:
                    throw new NotSupportedException($"Unsupported 3D edit {edit.GetType().Name}.");
            }
        }
        catch
        {
            if (forkedNow)
            {
                // Nothing was edited, so the document is still what is on the disk and does not become an "Edited copy".
                _forked = false;
                Refresh(SceneChangeKind.Stage | SceneChangeKind.Topology, [], rebuild: true);
            }

            throw;
        }

        _applied.Add(new AppliedEntry(applied, token));
        Refresh(applied.ChangeKind | (forkedNow ? SceneChangeKind.Stage : 0), applied.AffectedPaths, rebuild: forkedNow);
        return (applied, forkedNow);
    }

    private void Refresh(SceneChangeKind kind, IReadOnlyList<string> paths, bool rebuild)
    {
        var builder = RequireBuilder();
        if (rebuild || (kind & (SceneChangeKind.Topology | SceneChangeKind.Cameras | SceneChangeKind.Stage)) != 0)
        {
            builder.Rebuild(_time, reuseGeometry: true);
        }
        else
        {
            if ((kind & SceneChangeKind.Material) != 0)
            {
                builder.RefreshContent(_time);
            }

            if ((kind & (SceneChangeKind.Visibility | SceneChangeKind.Transform)) != 0)
            {
                builder.RefreshPrims(paths, _time);
            }

            if ((kind & SceneChangeKind.Transform) != 0)
            {
                builder.UpdateTransforms(_time);
            }
        }

        _hasGaussianSplats |= builder.HasGaussianSplats;
        Publish(builder.CreateSnapshot(_format, SessionWarnings(), ++_revision));
        RaiseChanged(new SceneChange(_revision, paths, kind));
    }

    private void ConvertImportOnWorker()
    {
        var scene = _import ?? throw new InvalidOperationException("The document is not an import.");
        var folder = CreateTempSubfolder("stage");
        var stage = ImportConversion.ToStage(scene, folder);
        NativeStorm.Destroy(_storm);
        _storm = 0;
        _stage = stage;
        _builder = new NativeSceneBuilder(stage, _engine.Options.Budget, _assetCache) { RefineLevel = _engine.Options.RefineLevel };
        _builder.Rebuild(_time, reuseGeometry: false);
        _importTextureFolder = Path.Combine(folder, "textures").Replace('\\', '/');
        foreach (var warning in scene.Warnings)
        {
            AddWarning(warning);
        }

        _import = null;
    }

    /// <summary>Writes the stage and returns what the user should know about the result (missing files that were left out).</summary>
    private static IReadOnlyList<string> WriteUsd(NativeStage stage, string path, UsdFileFormat format, uint flags, string? importTextureFolder)
    {
        var known = stage.GetWarnings().Count;
        WriteUsdCore(stage, path, format, flags, importTextureFolder);

        // The engine appends to the stage's warnings; the ones that start with "Export: " are technical details.
        return [.. stage.GetWarnings().Skip(known).Where(static w => !w.StartsWith("Export: ", StringComparison.Ordinal))];
    }

    private static void WriteUsdCore(NativeStage stage, string path, UsdFileFormat format, uint flags, string? importTextureFolder)
    {
        var code = format switch
        {
            UsdFileFormat.Usda => Pv3d.FormatUsda,
            UsdFileFormat.Usdc => Pv3d.FormatUsdc,
            UsdFileFormat.Usdz => Pv3d.FormatUsdz,
            _ => Pv3d.FormatUsd,
        };
        var textureDirectory = importTextureFolder?.Replace('/', Path.DirectorySeparatorChar);
        if (format == UsdFileFormat.Usdz || textureDirectory is null || !Directory.Exists(textureDirectory) || !Directory.EnumerateFiles(textureDirectory).Any())
        {
            stage.Export(path, code, flags);
            return;
        }

        // Imported textures live in the session's temporary folder: copy them next to the target and re-anchor their
        // asset paths through a flattened USDA (re-exported to the requested encoding when it is binary).
        var directory = Path.GetDirectoryName(path)!;
        var stem = Path.GetFileNameWithoutExtension(path);
        var texturesName = stem + "_textures";
        var texturesTarget = Path.Combine(directory, texturesName);
        Directory.CreateDirectory(texturesTarget);
        foreach (var file in Directory.EnumerateFiles(textureDirectory))
        {
            File.Copy(file, Path.Combine(texturesTarget, Path.GetFileName(file)), overwrite: true);
        }

        var interim = Path.Combine(directory, $".{stem}.{Guid.NewGuid():N}.usda");
        try
        {
            stage.Export(interim, Pv3d.FormatUsda, flags | Pv3d.ExportFlatten);

            // The export writes asset paths relative to the file (or absolute across drives): every one that resolves into
            // the temporary texture folder is re-anchored to the copied folder.
            var textureRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(textureDirectory)) + Path.DirectorySeparatorChar;
            var text = AssetPathPattern().Replace(File.ReadAllText(interim), match =>
            {
                string full;
                try
                {
                    full = Path.GetFullPath(Path.Combine(directory, match.Groups[1].Value));
                }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
                {
                    return match.Value;
                }

                return full.StartsWith(textureRoot, StringComparison.OrdinalIgnoreCase)
                    ? $"@./{texturesName}/{Path.GetRelativePath(textureRoot, full).Replace('\\', '/')}@"
                    : match.Value;
            });
            File.WriteAllText(interim, text);
            if (format == UsdFileFormat.Usda || (format == UsdFileFormat.Usd && (flags & Pv3d.ExportAscii) != 0))
            {
                File.Move(interim, path, overwrite: true);
            }
            else
            {
                using var reopened = NativeStage.Open(interim);
                reopened.Export(path, code, flags | Pv3d.ExportFlatten);
            }
        }
        finally
        {
            if (File.Exists(interim))
            {
                File.Delete(interim);
            }
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Helpers
    // -----------------------------------------------------------------------------------------------------------------

    private static void CheckExtension(string path, UsdFileFormat format)
    {
        var expected = format switch
        {
            UsdFileFormat.Usda => ".usda",
            UsdFileFormat.Usdc => ".usdc",
            UsdFileFormat.Usdz => ".usdz",
            _ => ".usd",
        };
        if (!string.Equals(Path.GetExtension(path), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException($"A {format} file must have the {expected} extension.", nameof(path));
        }
    }

    private static SceneSnapshot EmptySnapshot(Format3D format)
        => new(new SceneStageInfo(UpAxis.Y, 0.01, 0, 0, 24, null, false, 1, format), [], [], [], [], [], [], [], StaticSceneTransforms.Identity, 0);

    private NativeStage RequireStage() => _stage ?? throw new InvalidOperationException("The scene has no native stage (it is closed or view-only).");

    private NativeSceneBuilder RequireBuilder() => _builder ?? throw new InvalidOperationException("The scene has no native stage.");

    private void Publish(SceneSnapshot snapshot) => Volatile.Write(ref _snapshot, snapshot);

    private void RaiseChanged(SceneChange change)
    {
        var handlers = Changed;
        if (handlers is null)
        {
            return;
        }

        foreach (var handler in handlers.GetInvocationList().Cast<EventHandler<SceneChange>>())
        {
            try
            {
                handler(this, change);
            }
            catch (Exception ex)
            {
                _engine.Logger.LogError(ex, "A 3D scene Changed handler failed.");
            }
        }
    }

    private string[] SessionWarnings()
    {
        lock (_sessionWarnings)
        {
            return [.. _sessionWarnings];
        }
    }

    private void AddWarnings(IEnumerable<string> warnings)
    {
        foreach (var warning in warnings)
        {
            AddWarning(warning);
        }
    }

    private void AddWarning(string warning)
    {
        lock (_sessionWarnings)
        {
            if (!_sessionWarnings.Contains(warning))
            {
                _sessionWarnings.Add(warning);
            }
        }
    }

    private void UpdateDocument(string? savedPath = null, bool multiLayer = false)
    {
        if (_document is null || !_document.TryGetTarget(out var document) || document.IsDisposed)
        {
            return;
        }

        document.PersistenceMode = Scene3DEditPolicy.GetPersistenceMode(_policy, _forked, document.PersistenceMode == PersistenceMode.AutoSaveWithLocalSnapshots ? PersistenceMode.AutoSaveWithLocalSnapshots : PersistenceMode.ExplicitSave);
        if (savedPath is not null && document.Payload is Scene3DState state)
        {
            state.SourceFormat = _format;
            state.IsMultiLayerUsd = multiLayer;
            document.FilePath = savedPath;
        }
    }

    private async Task SnapshotVersionAsync(string path, string reason, CancellationToken ct)
    {
        if (_engine.VersionStore is not { } store || !File.Exists(path))
        {
            return;
        }

        try
        {
            await store.SnapshotAsync(new VersionSnapshotRequest(path, reason, VersionMark.None, SkipIfUnchanged: true, DocumentKind.Scene3D), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _engine.Logger.LogWarning(ex, "Could not record a version of {Path}.", path);
        }
    }

    /// <summary>Returns the layers and textures on disk that were read besides the document at <paramref name="path"/> (worker thread).</summary>
    private string[] CollectExternalFiles(NativeStage stage, string path)
    {
        var root = Path.GetFullPath(path);
        return [.. stage.GetLayers().Concat(_assetCache.Keys)
            .Select(FileOf)
            .OfType<string>()
            .Where(f => !string.Equals(f, root, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)];

        // "C:/a.usdz[b.png]" and "C:/a.usda:SDF_FORMAT_ARGS:…" name the file C:/a.usdz and C:/a.usda; anonymous layers have no file.
        static string? FileOf(string identifier)
        {
            var end = identifier.IndexOf('[', StringComparison.Ordinal);
            var arguments = identifier.IndexOf(":SDF_FORMAT_ARGS:", StringComparison.Ordinal);
            end = end < 0 ? arguments : arguments < 0 ? end : Math.Min(end, arguments);
            var file = end < 0 ? identifier : identifier[..end];
            return Path.IsPathFullyQualified(file) ? Path.GetFullPath(file) : null;
        }
    }

    /// <summary>Makes the session delete the temporary copy of a document that came from a stream.</summary>
    internal void OwnSourceCopy(string? folder) => _sourceCopyFolder = folder;

    private string CreateTempSubfolder(string name)
    {
        _tempFolder ??= Scene3DTempFolders.Create();
        var folder = Path.Combine(_tempFolder, name + "-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        return folder;
    }

    internal static void TryDeleteDirectory(string? folder)
    {
        if (folder is null)
        {
            return;
        }

        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

    /// <summary>
    /// Finds an applied edit: the entry of the same instance, or, for an edit produced by <see cref="Scene3DCommand"/>
    /// merging (same target, the first edit's Before and the last edit's After), the start of the trailing run it covers.
    /// </summary>
    /// <param name="edit">The edit to revert.</param>
    /// <returns>The index of the entry (or of the first entry of the run), or -1.</returns>
    private int FindApplied(Scene3DEdit edit)
    {
        for (var i = _applied.Count - 1; i >= 0; i--)
        {
            if (ReferenceEquals(_applied[i].Edit, edit))
            {
                return i;
            }
        }

        if (_applied.Count == 0 || !SameTarget(_applied[^1].Edit, edit) || !Equals(AfterOf(_applied[^1].Edit), AfterOf(edit)))
        {
            return -1;
        }

        for (var i = _applied.Count - 1; i >= 0 && SameTarget(_applied[i].Edit, edit); i--)
        {
            if (Equals(BeforeOf(_applied[i].Edit), BeforeOf(edit)))
            {
                return i;
            }
        }

        return -1;

        static bool SameTarget(Scene3DEdit a, Scene3DEdit b) => (a, b) switch
        {
            (SetTransformEdit x, SetTransformEdit y) => x.Path == y.Path,
            (SetMaterialInputEdit x, SetMaterialInputEdit y) => x.MaterialPath == y.MaterialPath && x.Channel == y.Channel,
            (SetCameraEdit x, SetCameraEdit y) => x.Before.Path == y.Before.Path,
            _ => false,
        };

        static object? BeforeOf(Scene3DEdit e) => e switch
        {
            SetTransformEdit x => x.Before,
            SetMaterialInputEdit x => x.Before,
            SetCameraEdit x => x.Before,
            _ => null,
        };

        static object? AfterOf(Scene3DEdit e) => e switch
        {
            SetTransformEdit x => x.After,
            SetMaterialInputEdit x => x.After,
            SetCameraEdit x => x.After,
            _ => null,
        };
    }

    /// <summary>Matches a single-line USDA asset path (<c>@path@</c>).</summary>
    [GeneratedRegex(@"@([^@\r\n]+)@", RegexOptions.CultureInvariant)]
    private static partial Regex AssetPathPattern();

    /// <summary>Where Save writes after Save As, and how that file looked after the last save.</summary>
    private sealed record SaveTarget(string Path, UsdFileFormat Format, uint Flags, FileStamp? Stamp)
    {
        /// <summary>Returns whether another program changed the file (a deleted file is simply written again).</summary>
        public bool HasChanged() => FileStamp.Of(Path) is { } now && now != Stamp;
    }

    private readonly record struct FileStamp(long Length, DateTime LastWriteUtc, DateTime CreationUtc)
    {
        public static FileStamp? Of(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new FileStamp(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc) : null;
        }
    }

    private sealed record AppliedEntry(Scene3DEdit Edit, ulong Token);
}
