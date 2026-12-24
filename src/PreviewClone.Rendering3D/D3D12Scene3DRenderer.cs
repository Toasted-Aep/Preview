using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D.Internal;
using PreviewClone.Rendering3D.Raytracing;
using SharpGen.Runtime;

namespace PreviewClone.Rendering3D;

/// <summary>
/// The Direct3D 12 3D renderer of one viewport (M4-DESIGN §5) on the app's shared device: forward PBR with image-based
/// lighting and cascaded shadows, Gaussian splats, volumes, OpenUSD Storm frames supplied through
/// <see cref="SetExternalFrameProvider"/>, the DXR 1.1 path tracer (<see cref="RendererBackend3D.Raytracer"/> and Photoreal
/// mode, progressive), the selection outline, the gizmo overlay and ID-buffer picking. Interactive frames are recorded into
/// the shared FP16 canvas (<see cref="CanvasContent"/>); <see cref="RenderToImageAsync"/> renders offline (raytraced exports
/// use the <see cref="RaytraceQuality"/> presets, and the managed CPU path tracer when DXR is unavailable).
/// </summary>
/// <remarks>
/// Members may be called from any thread (the canvas records frames on its render thread); GPU work is serialised by an
/// internal lock. Scene objects (<see cref="SceneMesh"/>, <see cref="SceneSplatCloud"/>, <see cref="SceneVolume"/>) are
/// uploaded once per instance: a snapshot that reuses unchanged objects only uploads the new ones, so
/// <see cref="ApplyChange"/> is incremental. Picking returns the geometry prim under the cursor; resolving the model-level
/// group for <see cref="PickMode.Group"/> (and drilling down) is the caller's.
/// </remarks>
public sealed class D3D12Scene3DRenderer : IScene3DRenderer, ICanvasContentSource
{
    private readonly object _gate = new();
    private readonly D3D12DeviceProvider _provider;
    private readonly TextureDecoder _decoder;
    private readonly ILogger _logger;
    private readonly Func<string?> _stormReason;
    private readonly ConcurrentDictionary<object, byte> _preparedObjects = new(ReferenceEqualityComparer.Instance);
    private SceneRenderer? _scene;
    private SceneSnapshot? _snapshot;
    private long _version;
    private Task<PreparedScene>? _preparing;
    private CancellationTokenSource? _prepareCts;
    private Scene3DFrameRequest? _request;
    private (int Width, int Height) _lastFrameSize;
    private ExternalFrameProvider? _externalProvider;
    private string? _externalReason;
    private ExternalFrameData? _externalFrame;
    private Task? _externalTask;
    private Scene3DFrameRequest? _externalPending;
    private CancellationTokenSource? _externalCts;
    private long _externalSerial;
    private bool _disposed;

    /// <summary>Creates a renderer on the shared device.</summary>
    /// <param name="provider">The app's device provider.</param>
    /// <param name="codecs">The image codecs used to decode material textures, or <see langword="null"/> (textures ignored).</param>
    /// <param name="logger">The logger, or <see langword="null"/>.</param>
    /// <param name="backend">The initial backend.</param>
    public D3D12Scene3DRenderer(D3D12DeviceProvider provider, IImageCodecRegistry? codecs = null, ILogger<D3D12Scene3DRenderer>? logger = null, RendererBackend3D backend = RendererBackend3D.Direct3D12Pbr)
        : this(provider, codecs, logger, backend, static () => null)
    {
    }

    internal D3D12Scene3DRenderer(D3D12DeviceProvider provider, IImageCodecRegistry? codecs, ILogger? logger, RendererBackend3D backend, Func<string?> stormReason)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _logger = logger ?? NullLogger.Instance;
        _stormReason = stormReason;
        _decoder = new TextureDecoder(codecs, _logger);
        _decoder.Decoded += (_, _) => RaiseRedraw();
        _provider.DeviceRemoving += OnDeviceRemoving;
        Backend = backend;
    }

    /// <inheritdoc />
    public event EventHandler? RedrawRequested;

    /// <inheritdoc />
    public RendererBackend3D Backend { get; private set; }

    /// <inheritdoc />
    public ICanvasContent CanvasContent => this;

    /// <summary>Gets or sets the selection outline colour (linear scRGB; defaults to the Windows accent blue #0078D4).</summary>
    public Vector3 SelectionColor { get; set; } = new(0f, 0.188f, 0.680f);

    /// <summary>
    /// Gets or sets the environment of Photoreal mode ("stage lights plus the default environment"): the app sets it from
    /// <c>PreviewPreferences.Default3DEnvironment</c>. Defaults to <see cref="EnvironmentPreset.Studio"/>.
    /// </summary>
    public EnvironmentPreset PhotorealEnvironment { get; set; } = EnvironmentPreset.Studio;

    /// <summary>Gets or sets whether raytraced exports use the managed CPU path tracer even when DXR is available (tests).</summary>
    internal bool ForceCpuPathTracer { get; set; }

    /// <summary>
    /// Gets or sets the start value of the random numbers of raytraced exports, or <see langword="null"/> for a new one each time.
    /// Two pictures with the same value have the same noise, so tests can compare them exactly.
    /// </summary>
    internal uint? RaytraceSeed { get; set; }

    /// <summary>Gets the GPU scene of the current device generation, or <see langword="null"/> (tests and diagnostics).</summary>
    internal SceneRenderer? GpuScene
    {
        get
        {
            lock (_gate)
            {
                return _scene;
            }
        }
    }

    /// <inheritdoc />
    public bool IsAvailable(RendererBackend3D backend, out string? reason)
    {
        switch (backend)
        {
            case RendererBackend3D.Direct3D12Pbr:
                reason = null;
                return true;
            case RendererBackend3D.OpenUsdStorm:
                lock (_gate)
                {
                    reason = _externalProvider is null ? _externalReason ?? _stormReason() ?? "OpenUSD Storm frames are not connected for this document." : null;
                    return _externalProvider is not null;
                }

            case RendererBackend3D.Raytracer:
                reason = RaytracingSupport.UnavailableReason(_provider);
                return reason is null;
            default:
                throw new ArgumentOutOfRangeException(nameof(backend), backend, null);
        }
    }

    /// <summary>
    /// Connects (or disconnects) the OpenUSD Storm frame source of this viewport. Until a frame arrives, Storm frames are
    /// drawn with the PBR renderer.
    /// </summary>
    /// <param name="provider">The provider, or <see langword="null"/>.</param>
    /// <param name="unavailableReason">Why Storm is unavailable when <paramref name="provider"/> is <see langword="null"/>.</param>
    public void SetExternalFrameProvider(ExternalFrameProvider? provider, string? unavailableReason = null)
    {
        lock (_gate)
        {
            _externalProvider = provider;
            _externalReason = unavailableReason;
            _externalCts?.Cancel();
            _externalFrame = null;
        }

        RaiseRedraw();
    }

    /// <inheritdoc />
    public void SetScene(SceneSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        UseSnapshot(snapshot);
    }

    /// <inheritdoc />
    public void ApplyChange(SceneChange change, SceneSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(snapshot);

        // GPU objects are cached per scene object instance: transform and visibility changes upload nothing, material
        // changes rebuild the (small) material table, topology changes upload only the new meshes.
        UseSnapshot(snapshot);
    }

    /// <inheritdoc />
    public void Render(Scene3DFrameRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _request = request;
            Backend = request.Backend;
            if (request.Backend == RendererBackend3D.OpenUsdStorm && !request.Settings.PhotorealRendering && _externalProvider is not null)
            {
                RequestExternalFrame(request);
            }
        }

        RaiseRedraw();
    }

    /// <inheritdoc />
    public ScenePickResult? Pick(PointD pixel, PickMode mode)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_request is not { } request || _snapshot is not { } snapshot)
            {
                return null;
            }

            var viewport = request.ViewportPixels;
            var (width, height) = _lastFrameSize.Width > 0 ? _lastFrameSize : ((int)Math.Max(1, Math.Round(viewport.Width)), (int)Math.Max(1, Math.Round(viewport.Height)));
            var x = (int)Math.Floor(pixel.X * width / Math.Max(1.0, viewport.Width));
            var y = (int)Math.Floor(pixel.Y * height / Math.Max(1.0, viewport.Height));
            if (x < 0 || y < 0 || x >= width || y >= height)
            {
                return null;
            }

            var scene = EnsureScene(_provider.SharedDevice);
            SyncScene(scene);
            var sample = scene.PickPixel(BuildInputs(request, width, height, null), x, y);
            var ray = request.Camera.GetRay(pixel, viewport);
            var forward = request.Camera.Forward;
            var position = ray.Origin + (ray.Direction * (sample.ViewDepth / MathF.Max(Vector3.Dot(ray.Direction, forward), 1e-6f)));
            var (draw, cloud) = scene.ResolveId(sample.Id);
            if (draw is not null)
            {
                var normal = sample.Normal.LengthSquared() > 1e-12f ? Vector3.Normalize(sample.Normal) : -forward;
                return new ScenePickResult(draw.Mesh.PrimPath, mode == PickMode.Group ? null : draw.Part.SubsetPath, draw.MaterialPath, position, normal);
            }

            if (cloud is not null)
            {
                return new ScenePickResult(cloud.PrimPath, null, snapshot.FindPrim(cloud.PrimPath)?.MaterialBindingPath, position, -forward);
            }

            return PickVolume(snapshot, scene.VisibleVolumes, ray, request.TimeCode);
        }
    }

    /// <inheritdoc />
    public async Task<ImageFrameBuffer> RenderToImageAsync(Scene3DOfflineRequest request, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(request.Height);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Width, 16384);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(request.Height, 16384);

        Task<PreparedScene>? preparing;
        SceneSnapshot? snapshot;
        ExternalFrameProvider? external;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            preparing = _preparing;
            snapshot = _snapshot;
            external = request.Backend == RendererBackend3D.OpenUsdStorm && !request.Settings.PhotorealRendering ? _externalProvider : null;
        }

        // Raytracer backend or Photoreal: path traced with the quality preset (CPU fallback without DXR).
        var photoreal = request.Settings.PhotorealRendering;
        var trace = request.Backend == RendererBackend3D.Raytracer || photoreal
            ? PathTraceOptions.Export(request.Settings, request.Quality, ForceCpuPathTracer || RaytracingSupport.UnavailableReason(_provider) is not null) with { Seed = RaytraceSeed }
            : null;
        var environment = photoreal ? PhotorealEnvironment : request.Environment;

        if (preparing is not null)
        {
            try
            {
                await preparing.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Superseded by a newer snapshot: the GPU path prepares synchronously.
            }
        }

        if (snapshot is not null)
        {
            await Task.WhenAll(MaterialSlots.All(snapshot).Select(t => _decoder.Start(t.Texture, t.Srgb))).WaitAsync(ct).ConfigureAwait(false);
        }

        var aspect = request.Width / (float)request.Height;
        var view = request.ViewOverride ?? request.Camera.GetViewMatrix();
        var projection = request.ProjectionOverride ?? request.Camera.GetProjectionMatrix(aspect);
        ExternalFrameData? externalFrame = null;
        if (external is not null)
        {
            var frame = await external(new ExternalFrameRequest(request.Width, request.Height, request.Camera, view, projection, request.TimeCode, request.Settings, request.Environment), ct).ConfigureAwait(false);
            externalFrame = ToData(frame, Interlocked.Increment(ref _externalSerial));
        }

        return await Task.Run(
            () =>
            {
                ImageFrameBuffer linear;
                lock (_gate)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    var scene = EnsureScene(_provider.SharedDevice);
                    SyncScene(scene);
                    var frameView = new FrameView(view, projection, request.Width, request.Height);
                    var inputs = new FrameInputs
                    {
                        View = frameView,
                        CascadeView = frameView,
                        TimeCode = request.TimeCode,
                        Settings = request.Settings,
                        Environment = environment,
                        TransparentBackground = request.TransparentBackground,
                        ShowGrid = request.ShowGrid,
                        Camera = request.Camera,
                        External = externalFrame,
                        PathTrace = trace,
                    };
                    linear = scene.RenderOffline(inputs, request.Width, request.Height, progress, ct);
                }

                return ConvertOutput(linear, request.OutputFormat);
            },
            ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    void ICanvasContentSource.RecordCanvasContent(in CanvasContentContext context)
    {
        lock (_gate)
        {
            if (_disposed || _request is not { } request)
            {
                return;
            }

            var scene = EnsureScene(context.Device, context.DirectQueue, context.DeviceGeneration);
            var timeline = scene.Context.Timeline;
            timeline.BeginCanvasFrame(context.FrameSerial, context.CompletedFrameSerial);
            try
            {
                SyncScene(scene);
                var external = request.Backend == RendererBackend3D.OpenUsdStorm && !request.Settings.PhotorealRendering ? _externalFrame : null;
                var inputs = BuildInputs(request, context.Width, context.Height, external);
                var targets = scene.Targets(context.Width, context.Height);
                scene.Record(context.CommandList, inputs, targets, context.CanvasRtv, blendOutput: true, overlays: true);
                _lastFrameSize = (context.Width, context.Height);
                if (inputs.PathTrace is not null && !scene.PathTraceConverged)
                {
                    // Progressive accumulation: ask for the next frame (outside the canvas's recording call).
                    ThreadPool.QueueUserWorkItem(static self => self.RaiseRedraw(), this, preferLocal: false);
                }
            }
            finally
            {
                timeline.EndCanvasFrame();
            }
        }
    }

    /// <inheritdoc />
    void ICanvasContentSource.ReleaseDeviceResources()
    {
        lock (_gate)
        {
            ReleaseScene();
        }
    }

    /// <summary>
    /// Releases the GPU resources. Detach <see cref="CanvasContent"/> from the canvas first
    /// (<c>D3D12CanvasRenderer.SetContent(null)</c> waits for the GPU), because a canvas frame that has been recorded but not
    /// yet submitted may still reference them.
    /// </summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _prepareCts?.Cancel();
            _externalCts?.Cancel();
            ReleaseScene();
        }

        _provider.DeviceRemoving -= OnDeviceRemoving;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Converts the linear premultiplied RGBA16F render to the requested output format.</summary>
    internal static ImageFrameBuffer ConvertOutput(ImageFrameBuffer linear, PixelFormatKind format)
    {
        if (format == PixelFormatKind.Rgba16Float)
        {
            return linear;
        }

        var result = ImageFrameBuffer.Create(linear.Width, linear.Height, format);
        Parallel.For(0, linear.Height, y =>
        {
            var source = MemoryMarshal.Cast<byte, Half>(linear.GetRowReadOnly(y));
            var target = result.GetRow(y);
            for (var x = 0; x < linear.Width; x++)
            {
                float r = (float)source[x * 4], g = (float)source[(x * 4) + 1], b = (float)source[(x * 4) + 2], a = Math.Clamp((float)source[(x * 4) + 3], 0f, 1f);
                if (format == PixelFormatKind.Rgba32Float)
                {
                    var f = MemoryMarshal.Cast<byte, float>(target.Slice(x * 16, 16));
                    (f[0], f[1], f[2], f[3]) = (r, g, b, a);
                    continue;
                }

                // SDR: the present pass's tone map at headroom 1 is a clamp to [0, 1]; then sRGB encoding.
                var inv = a > 1e-6f ? 1f / a : 0f;
                var sr = Encode(r * inv);
                var sg = Encode(g * inv);
                var sb = Encode(b * inv);
                switch (format)
                {
                    case PixelFormatKind.Gray8:
                        target[x] = ToByte(((0.2126f * sr) + (0.7152f * sg) + (0.0722f * sb)) * a);
                        break;
                    case PixelFormatKind.Bgra8Straight:
                        (target[x * 4], target[(x * 4) + 1], target[(x * 4) + 2], target[(x * 4) + 3]) = (ToByte(sb), ToByte(sg), ToByte(sr), ToByte(a));
                        break;
                    default:
                        (target[x * 4], target[(x * 4) + 1], target[(x * 4) + 2], target[(x * 4) + 3]) = (ToByte(sb * a), ToByte(sg * a), ToByte(sr * a), ToByte(a));
                        break;
                }
            }
        });
        return result;

        static float Encode(float v)
        {
            v = float.IsNaN(v) ? 0f : Math.Clamp(v, 0f, 1f);
            return v <= 0.0031308f ? v * 12.92f : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
        }

        static byte ToByte(float v) => (byte)Math.Clamp(MathF.Round(v * 255f), 0f, 255f);
    }

    private static ExternalFrameData? ToData(ExternalFrame? frame, long serial)
        => frame is null ? null : new ExternalFrameData(serial, frame.Width, frame.Height, frame.Pixels, frame.SharedTextureHandle);

    private static ScenePickResult? PickVolume(SceneSnapshot snapshot, IReadOnlyList<SceneVolume> volumes, Ray3D ray, double time)
    {
        ScenePickResult? best = null;
        var bestT = float.PositiveInfinity;
        foreach (var volume in volumes)
        {
            var world = volume.WorldFromIndex * snapshot.Transforms.GetWorld(volume.PrimPath, time);
            if (!Matrix4x4.Invert(world, out var inverse))
            {
                continue;
            }

            var origin = Vector3.Transform(ray.Origin, inverse);
            var direction = Vector3.TransformNormal(ray.Direction, inverse);
            var max = new Vector3(volume.Dimensions.X, volume.Dimensions.Y, volume.Dimensions.Z);
            var tMin = 0f;
            var tMax = float.PositiveInfinity;
            var axis = -1;
            var hit = true;
            for (var i = 0; i < 3 && hit; i++)
            {
                var o = origin[i];
                var d = direction[i];
                if (MathF.Abs(d) < 1e-12f)
                {
                    hit = o >= 0f && o <= max[i];
                    continue;
                }

                var t0 = -o / d;
                var t1 = (max[i] - o) / d;
                if (t0 > t1)
                {
                    (t0, t1) = (t1, t0);
                }

                if (t0 > tMin)
                {
                    tMin = t0;
                    axis = i;
                }

                tMax = MathF.Min(tMax, t1);
                hit = tMax >= tMin;
            }

            if (hit && tMin < bestT)
            {
                bestT = tMin;
                var localNormal = Vector3.Zero;
                if (axis >= 0)
                {
                    localNormal[axis] = direction[axis] > 0f ? -1f : 1f;
                }

                var worldNormal = axis >= 0 ? Vector3.Normalize(Vector3.TransformNormal(localNormal, Matrix4x4.Transpose(inverse))) : -ray.Direction;
                best = new ScenePickResult(volume.PrimPath, null, snapshot.FindPrim(volume.PrimPath)?.MaterialBindingPath, ray.Origin + (ray.Direction * tMin), worldNormal);
            }
        }

        return best;
    }

    private FrameInputs BuildInputs(Scene3DFrameRequest request, int width, int height, ExternalFrameData? external)
    {
        var view = new FrameView(request.Camera.GetViewMatrix(), request.Camera.GetProjectionMatrix(width / (float)height), width, height);

        // Raytracer backend or Photoreal mode: progressive DXR path tracing (the PBR renderer when DXR is unavailable).
        var photoreal = request.Settings.PhotorealRendering;
        var trace = (request.Backend == RendererBackend3D.Raytracer || photoreal) && RaytracingSupport.UnavailableReason(_provider) is null
            ? PathTraceOptions.Interactive(request.Settings, request.Progressive)
            : null;
        return new FrameInputs
        {
            View = view,
            CascadeView = view,
            TimeCode = request.TimeCode,
            Settings = request.Settings,
            Environment = photoreal ? PhotorealEnvironment : request.Environment,
            PathTrace = trace,
            ShowGrid = request.ShowGrid,
            Selection = request.SelectionPaths,
            Gizmo = request.Gizmo,
            Camera = request.Camera,
            GizmoViewport = request.ViewportPixels.Width > 0 && request.ViewportPixels.Height > 0 ? request.ViewportPixels : new SizeD(width, height),
            External = external,
            SelectionColor = new Vector4(SelectionColor, 1f),
        };
    }

    private void UseSnapshot(SceneSnapshot snapshot)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _snapshot = snapshot;
            _version++;
            _prepareCts?.Cancel();
            var cts = new CancellationTokenSource();
            _prepareCts = cts;
            var alive = new HashSet<object>(ReferenceEqualityComparer.Instance);
            alive.UnionWith(snapshot.Meshes);
            alive.UnionWith(snapshot.SplatClouds);
            alive.UnionWith(snapshot.Volumes);
            foreach (var key in _preparedObjects.Keys)
            {
                if (!alive.Contains(key))
                {
                    _preparedObjects.TryRemove(key, out _);
                }
            }

            _preparing = Task.Run(() => PreparedScene.Prepare(snapshot, o => !_preparedObjects.TryAdd(o, 0), cts.Token), cts.Token);
            _preparing.ContinueWith(_ => RaiseRedraw(), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
        }

        RaiseRedraw();
    }

    private void SyncScene(SceneRenderer scene)
    {
        var prepared = _preparing is { IsCompletedSuccessfully: true } task ? task.Result : null;
        scene.UseScene(_snapshot, _version, prepared);
    }

    private SceneRenderer EnsureScene(D3D12SharedDevice shared) => EnsureScene(shared.Device, shared.DirectQueue, shared.Generation);

    private SceneRenderer EnsureScene(Vortice.Direct3D12.ID3D12Device device, Vortice.Direct3D12.ID3D12CommandQueue queue, long generation)
    {
        if (_scene is { } existing && existing.Context.Generation == generation && existing.Context.Device.NativePointer == device.NativePointer)
        {
            return existing;
        }

        ReleaseScene();
        _scene = new SceneRenderer(new GpuContext(device, queue, generation, _provider.IsWarp), _decoder, _logger);
        _preparedObjects.Clear();
        return _scene;
    }

    private void ReleaseScene()
    {
        if (_scene is not { } scene)
        {
            return;
        }

        _scene = null;
        try
        {
            scene.Context.Timeline.WaitIdle();
        }
        catch (SharpGenException)
        {
            // Device removed: nothing is executing.
        }

        scene.Dispose();
        scene.Context.Dispose();
    }

    private void OnDeviceRemoving(object? sender, EventArgs e)
    {
        lock (_gate)
        {
            ReleaseScene();
        }
    }

    private void RequestExternalFrame(Scene3DFrameRequest request)
    {
        if (_externalTask is { IsCompleted: false })
        {
            _externalPending = request;
            return;
        }

        var provider = _externalProvider!;
        var (width, height) = _lastFrameSize.Width > 0 ? _lastFrameSize : ((int)Math.Max(1, request.ViewportPixels.Width), (int)Math.Max(1, request.ViewportPixels.Height));
        var camera = request.Camera;
        var frameRequest = new ExternalFrameRequest(width, height, camera, camera.GetViewMatrix(), camera.GetProjectionMatrix(width / (float)height), request.TimeCode, request.Settings, request.Environment);
        _externalCts?.Dispose();
        var cts = new CancellationTokenSource();
        _externalCts = cts;
        _externalTask = Task.Run(async () =>
        {
            try
            {
                var frame = await provider(frameRequest, cts.Token).ConfigureAwait(false);
                lock (_gate)
                {
                    if (!cts.IsCancellationRequested && ReferenceEquals(provider, _externalProvider))
                    {
                        _externalFrame = ToData(frame, Interlocked.Increment(ref _externalSerial)) ?? _externalFrame;
                    }

                    if (_externalPending is { } pending && !_disposed)
                    {
                        _externalPending = null;
                        _externalTask = null;
                        RequestExternalFrame(pending);
                    }
                }

                RaiseRedraw();
            }
            catch (OperationCanceledException) when (cts.IsCancellationRequested)
            {
                // Superseded by a scene/time change or a new provider: the pending request (if any) renders the current state.
                _logger.LogDebug("An external (OpenUSD Storm) frame was superseded before it finished.");
                ContinueWithPendingExternalFrame();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "The external (OpenUSD Storm) frame could not be rendered.");
                ContinueWithPendingExternalFrame();
            }
        });
    }

    /// <summary>Starts the request queued while a failed or cancelled external frame was running (otherwise it would be lost).</summary>
    private void ContinueWithPendingExternalFrame()
    {
        var redraw = false;
        lock (_gate)
        {
            if (_externalPending is { } pending && !_disposed)
            {
                _externalPending = null;
                _externalTask = null;
                RequestExternalFrame(pending);
                redraw = true;
            }
        }

        if (redraw)
        {
            RaiseRedraw();
        }
    }

    private void RaiseRedraw() => RedrawRequested?.Invoke(this, EventArgs.Empty);
}
