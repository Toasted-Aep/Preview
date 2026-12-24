using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Import;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D;

/// <summary>Options of the 3D scene engine.</summary>
public sealed record Scene3DEngineOptions
{
    /// <summary>Gets the default options.</summary>
    public static Scene3DEngineOptions Default { get; } = new();

    /// <summary>
    /// Gets the folder holding <c>Preview3DEngine.dll</c> (tests point it at <c>native/Preview3DEngine/bin/win-x64</c>), or
    /// <see langword="null"/> to search <c>&lt;app&gt;/3d/</c> and the app folder (debug builds try the folder in the
    /// <c>PREVIEWCLONE_PV3D_DIR</c> environment variable first).
    /// </summary>
    public string? NativeDirectory { get; init; }

    /// <summary>
    /// Gets how long the check of a USD or VDB document in its own process may take before the document counts as damaged, or
    /// <see langword="null"/> for a limit that grows with the file size (two minutes for small files).
    /// </summary>
    public TimeSpan? DocumentCheckTimeLimit { get; init => field = value is null || value > TimeSpan.Zero ? value : throw new ArgumentOutOfRangeException(nameof(value)); }

    /// <summary>Gets the resource budgets (M4-DESIGN §0).</summary>
    public SceneBudget Budget { get; init; } = SceneBudget.Default;

    /// <summary>
    /// Gets whether the engine behaves as on ARM64, where no native engine ships: the DLL is never loaded, USD/USDZ/VDB
    /// report <see cref="Scene3DEngineCapabilities.Arm64Reason"/> and PLY/STL/glTF open view-only. This exists so that the
    /// x64 build can verify the ARM64 behaviour (App switch <c>--3d-simulate-arm64</c>); it is off by default.
    /// </summary>
    public bool SimulateArm64 { get; init; }

    /// <summary>Gets the OpenSubdiv refine level used for subdivision surfaces (0–4).</summary>
    public int RefineLevel { get; init => field = value is >= 0 and <= Pv3d.MaxRefineLevel ? value : throw new ArgumentOutOfRangeException(nameof(value)); } = 1;
}

/// <summary>
/// The Milestone 4 3D document engine (M4-DESIGN §4): USD/USDA/USDC/USDZ and VDB through the native
/// <c>Preview3DEngine.dll</c> (x64), PLY/STL/glTF/GLB through managed importers. All native calls of every session run on one
/// dedicated <see cref="UsdWorker"/> thread owned by the engine. On ARM64 (no native engine) imports open view-only and
/// USD/VDB report <see cref="Scene3DEngineCapabilities.Arm64Reason"/>.
/// </summary>
public sealed partial class Scene3DEngine : IScene3DEngine, IDisposable
{
    private static readonly string[] Extensions = [".usd", ".usda", ".usdc", ".usdz", ".ply", ".stl", ".vdb", ".gltf", ".glb"];
    private readonly object _gate = new();
    private readonly HashSet<Scene3DSession> _sessions = [];
    private UsdWorker? _worker;
    private Scene3DEngineCapabilities? _capabilities;
    private Task<Scene3DEngineCapabilities>? _stormProbe;
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="Scene3DEngine"/> class.</summary>
    /// <param name="options">The options, or <see langword="null"/> for <see cref="Scene3DEngineOptions.Default"/>.</param>
    /// <param name="versionStore">The version store (single-file USD saves record versions), or <see langword="null"/>.</param>
    /// <param name="logger">The logger.</param>
    public Scene3DEngine(Scene3DEngineOptions? options = null, IVersionStore? versionStore = null, ILogger<Scene3DEngine>? logger = null)
    {
        Options = options ?? Scene3DEngineOptions.Default;
        VersionStore = versionStore;
        Logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public DocumentKind Kind => DocumentKind.Scene3D;

    /// <inheritdoc />
    public IReadOnlyCollection<string> SupportedExtensions => Extensions;

    /// <summary>Gets the options.</summary>
    public Scene3DEngineOptions Options { get; }

    /// <summary>
    /// Gets what the engine can do here. The native DLL is loaded on first access; Storm stays unavailable until
    /// <see cref="ProbeStormAsync"/> ran.
    /// </summary>
    public Scene3DEngineCapabilities Capabilities
    {
        get
        {
            lock (_gate)
            {
                if (_capabilities is null && Options.SimulateArm64)
                {
                    _capabilities = Scene3DEngineCapabilities.None(Scene3DEngineCapabilities.Arm64Reason);
                    Logger.LogInformation("Native 3D engine unavailable (simulated ARM64): {Reason}", _capabilities.Reason);
                }

                if (_capabilities is null)
                {
                    if (Pv3dLibrary.TryInitialize(Options.NativeDirectory, out var reason))
                    {
                        var caps = Pv3dLibrary.Capabilities;
                        _capabilities = new Scene3DEngineCapabilities(
                            (caps & Pv3d.CapUsd) != 0,
                            (caps & Pv3d.CapOpenVdb) != 0,
                            false,
                            (caps & Pv3d.CapStormBuilt) != 0 ? null : "OpenUSD Storm is not built into the 3D engine.");
                    }
                    else
                    {
                        _capabilities = Scene3DEngineCapabilities.None(reason ?? "The 3D engine is not available.");
                        Logger.LogInformation("Native 3D engine unavailable: {Reason}", _capabilities.Reason);
                    }
                }

                return _capabilities;
            }
        }
    }

    /// <summary>Gets the version store, or <see langword="null"/>.</summary>
    internal IVersionStore? VersionStore { get; }

    /// <summary>Gets the logger.</summary>
    internal ILogger Logger { get; }

    /// <summary>Gets the native worker thread (created on first use).</summary>
    internal UsdWorker Worker
    {
        get
        {
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                return _worker ??= new UsdWorker();
            }
        }
    }

    /// <inheritdoc />
    public bool CanOpen(string extension, ReadOnlySpan<byte> header)
    {
        var ext = (extension ?? string.Empty).ToLowerInvariant();
        if (ext.Length > 0 && !ext.StartsWith('.'))
        {
            ext = "." + ext;
        }

        if (Scene3DEditPolicy.FormatFromExtension(ext) is { } format)
        {
            return Scene3DFormatSniffer.Matches(format, ext, header);
        }

        return ext.Length == 0 && Scene3DFormatSniffer.Sniff(header) is not null;
    }

    /// <inheritdoc />
    public async Task<PreviewDocument> OpenAsync(DocumentSource source, DocumentOpenOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(source);
        options ??= DocumentOpenOptions.Default;
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (options.RelativeAssetFolder is not null && options.PersistenceOverride != PersistenceMode.ReadOnly)
        {
            throw new ArgumentException("A document whose references are looked up in another folder can only be opened read-only.", nameof(options));
        }

        string? filePath = null;
        byte[]? data = null;
        long fileSize;
        switch (source)
        {
            case FileDocumentSource file:
                filePath = Path.GetFullPath(file.Path);
                fileSize = new FileInfo(filePath).Length;
                break;
            case StreamDocumentSource stream:
                data = await ImportHelpers.ReadAllAsync(stream.Stream, ct).ConfigureAwait(false);
                fileSize = data.LongLength;
                break;
            default:
                throw new NotSupportedException($"The 3D engine cannot open a {source.GetType().Name}.");
        }

        var format = Scene3DEditPolicy.FormatFromExtension(source.Extension) ?? await SniffAsync(filePath, data, ct).ConfigureAwait(false)
            ?? throw new InvalidDataException($"\"{source.DisplayName}\" is not a supported 3D file.");

        Scene3DSession session;
        if (Scene3DEditPolicy.IsUsd(format) || format == Format3D.Vdb)
        {
            var capabilities = Capabilities;
            if (!capabilities.NativeUsdAvailable || (format == Format3D.Vdb && !capabilities.VolumesAvailable))
            {
                throw new NotSupportedException(capabilities.Reason ?? "This 3D file needs the native 3D engine.");
            }

            // A stream's content needs a file; the copy belongs to the session and is deleted with it.
            var copyFolder = filePath is null ? Scene3DTempFolders.Create() : null;
            try
            {
                var path = filePath ?? Path.Combine(copyFolder!, "document" + (source.Extension is { Length: > 0 } extension ? extension : "." + format.ToString().ToLowerInvariant()));
                if (copyFolder is not null)
                {
                    await File.WriteAllBytesAsync(path, data!, ct).ConfigureAwait(false);
                }

                if (options.RelativeAssetFolder is { } assetFolder && filePath is not null && Scene3DEditPolicy.IsUsd(format))
                {
                    session = await OpenWithAssetFolderAsync(path, format, assetFolder, fileSize, ct).ConfigureAwait(false);
                }
                else
                {
                    session = await OpenCheckedAsync(path, format, fileSize, saveInPlace: filePath is not null, ct).ConfigureAwait(false);
                    session.OwnSourceCopy(copyFolder);
                }
            }
            catch
            {
                Scene3DSession.TryDeleteDirectory(copyFolder);
                throw;
            }
        }
        else
        {
            if (filePath is not null)
            {
                if (fileSize > ImportHelpers.MaxFileBytes)
                {
                    throw new InvalidDataException($"\"{source.DisplayName}\" is too large to import.");
                }

                data = await File.ReadAllBytesAsync(filePath, ct).ConfigureAwait(false);
            }

            var bytes = data!;
            var name = source.DisplayName;
            var folder = filePath is null ? null : Path.GetDirectoryName(filePath);
            var scene = await Task.Run(() => Import(format, bytes, name, folder, ct), ct).ConfigureAwait(false);
            session = Scene3DSession.FromImport(this, scene);
        }

        Register(session);
        try
        {
            return CreateDocument(session, source, filePath, fileSize, options);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public IScene3DSession GetSession(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        if (document.EngineHandle is Scene3DSession session && IsRegistered(session))
        {
            session.Attach(document);
            return session;
        }

        throw new ArgumentException($"\"{document.DisplayName}\" was not opened by the 3D engine.", nameof(document));
    }

    /// <summary>
    /// Probes OpenUSD Storm once (on the worker thread) and returns the updated capabilities (M4-DESIGN §3: failures are
    /// reported as unavailable with a reason, never a crash).
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The capabilities.</returns>
    public Task<Scene3DEngineCapabilities> ProbeStormAsync(CancellationToken ct = default)
    {
        var capabilities = Capabilities;
        if (!capabilities.NativeUsdAvailable)
        {
            return Task.FromResult(capabilities);
        }

        lock (_gate)
        {
            _stormProbe ??= Worker.InvokeAsync(
                _ =>
                {
                    string reason;
                    Pv3dStormCaps caps;
                    try
                    {
                        reason = NativeStorm.Probe(out caps);
                    }
                    catch (Exception ex) when (ex is Scene3DNativeException or NotSupportedException or InvalidOperationException)
                    {
                        caps = default;
                        reason = ex.Message;
                    }

                    lock (_gate)
                    {
                        var current = _capabilities!;
                        _capabilities = caps.available != 0
                            ? current with { StormAvailable = true, Reason = null }
                            : current with { StormAvailable = false, Reason = string.IsNullOrWhiteSpace(reason) ? "OpenUSD Storm is not available (needs OpenGL 4.5)." : reason };
                        Logger.LogInformation("OpenUSD Storm probe: available={Available} ({Detail})", caps.available != 0, reason);
                        return _capabilities;
                    }
                },
                CancellationToken.None);
            return _stormProbe.WaitAsync(ct);
        }
    }

    /// <summary>Writes a .vdb file with one dense float grid through the native helper (fixtures, SampleGen).</summary>
    /// <param name="path">The file.</param>
    /// <param name="dimensions">The grid size.</param>
    /// <param name="density">The voxels (x fastest); values ≤ 0 stay inactive.</param>
    /// <param name="voxelSize">The voxel size in world units.</param>
    /// <param name="origin">The world position of voxel (0, 0, 0).</param>
    /// <param name="gridName">The grid name.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when written.</returns>
    public Task WriteDenseVdbAsync(string path, VolumeDimensions dimensions, float[] density, double voxelSize, System.Numerics.Vector3 origin, string gridName = "density", CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(density);
        if (!Capabilities.VolumesAvailable)
        {
            throw new NotSupportedException(Capabilities.Reason ?? "OpenVDB is not available.");
        }

        var full = Path.GetFullPath(path);
        return Worker.InvokeAsync(_ => NativeStage.WriteDenseVdb(full, gridName, dimensions, density, voxelSize, origin), ct);
    }

    /// <summary>Closes every session and stops the worker thread.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Scene3DSession[] sessions;
        UsdWorker? worker;
        lock (_gate)
        {
            sessions = [.. _sessions];
            _sessions.Clear();
            worker = _worker;
        }

        if (worker is not null)
        {
            try
            {
                worker.InvokeAsync(_ =>
                {
                    foreach (var session in sessions)
                    {
                        session.CloseNativeOnWorker();
                    }
                }).Wait(TimeSpan.FromSeconds(30));
            }
            catch (AggregateException ex)
            {
                Logger.LogWarning(ex, "Closing 3D stages failed.");
            }

            worker.Dispose();
        }
    }

    /// <summary>Imports a managed format (PLY, STL, glTF/GLB).</summary>
    /// <param name="format">The format.</param>
    /// <param name="data">The bytes.</param>
    /// <param name="name">The document name.</param>
    /// <param name="folder">The folder of the file (relative glTF URIs), or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The scene.</returns>
    internal ImportedScene Import(Format3D format, byte[] data, string name, string? folder, CancellationToken ct = default) => format switch
    {
        Format3D.Ply => PlyImporter.Import(data, name, Options.Budget, ct),
        Format3D.Stl => StlImporter.Import(data, name, Options.Budget, ct),
        Format3D.Gltf => GltfImporter.Import(data, name, folder, Options.Budget, ct),
        _ => throw new NotSupportedException($"{format} is not a managed import format."),
    };

    /// <summary>Removes a disposed session.</summary>
    /// <param name="session">The session.</param>
    internal void Unregister(Scene3DSession session)
    {
        lock (_gate)
        {
            _sessions.Remove(session);
        }
    }

    private void Register(Scene3DSession session)
    {
        lock (_gate)
        {
            _sessions.Add(session);
        }
    }

    private bool IsRegistered(Scene3DSession session)
    {
        lock (_gate)
        {
            return _sessions.Contains(session);
        }
    }

    private PreviewDocument CreateDocument(Scene3DSession session, DocumentSource source, string? filePath, long fileSize, DocumentOpenOptions options)
    {
        var snapshot = session.Snapshot;
        var state = new Scene3DState
        {
            SourceFormat = session.SourceFormat,
            IsMultiLayerUsd = snapshot.StageInfo.IsMultiLayer,
            HasGaussianSplats = session.HasGaussianSplats,
            HasVolumetrics = snapshot.Volumes.Count > 0,
            StageUpAxis = snapshot.StageInfo.UpAxis,
            MetersPerUnit = snapshot.StageInfo.MetersPerUnit,
        };
        var document = new PreviewDocument(state, filePath)
        {
            Capabilities = DocumentCapabilities.Scene3D,
            PersistenceMode = options.PersistenceOverride ?? Scene3DEditPolicy.GetPersistenceMode(session.EditPolicy, session.IsForked),
        };
        if (filePath is null)
        {
            document.DisplayName = source.DisplayName;
        }

        document.Metadata.FileSizeBytes = fileSize;
        var view = document.GetViewState<Scene3DViewState>();
        if (snapshot.StageInfo.HasTimeRange)
        {
            view.Animation = new AnimationPlayback(snapshot.StageInfo.StartTimeCode, snapshot.StageInfo.StartTimeCode, snapshot.StageInfo.EndTimeCode, false, false);
        }

        document.EngineHandle = session;
        session.Attach(document);
        return document;
    }

    private static async Task<Format3D?> SniffAsync(string? path, byte[]? data, CancellationToken ct)
    {
        if (data is not null)
        {
            return Scene3DFormatSniffer.Sniff(data.AsSpan(0, Math.Min(data.Length, Scene3DFormatSniffer.HeaderBytes)), data.LongLength);
        }

        var header = new byte[Scene3DFormatSniffer.HeaderBytes];
        await using var stream = new FileStream(path!, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, useAsync: true);
        var read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        return Scene3DFormatSniffer.Sniff(header.AsSpan(0, read), stream.Length);
    }

    /// <summary>Returns whether this process can load the native engine at all (x64 only).</summary>
    internal static bool IsNativeArchitecture => RuntimeInformation.ProcessArchitecture == Architecture.X64;
}
