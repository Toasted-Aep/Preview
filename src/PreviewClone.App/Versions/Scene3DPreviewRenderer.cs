using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.App.Scene3D;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.App.Versions;

/// <summary>How the Version History browser draws 3D scenes: the live document's exposure, gamma, environment and grid.</summary>
/// <param name="Settings">The appearance (Photoreal is always off for previews).</param>
/// <param name="Environment">The lighting environment.</param>
/// <param name="ShowGrid">Whether the ground grid is drawn.</param>
internal sealed record Scene3DPreviewLook(Viewport3DSettings Settings, EnvironmentPreset Environment, bool ShowGrid)
{
    /// <summary>Gets the look used without a live 3D view: default appearance, Studio lighting, grid on.</summary>
    public static Scene3DPreviewLook Default { get; } = new(Viewport3DSettings.Default, EnvironmentPreset.Studio, true);

    /// <summary>Returns the look of a live 3D document's view (or <see cref="Default"/>).</summary>
    /// <param name="document">The live document.</param>
    /// <returns>The look.</returns>
    public static Scene3DPreviewLook For(PreviewDocument document)
        => Scene3DDocumentView.Existing(document) is { } view
            ? new Scene3DPreviewLook(view.Appearance with { PhotorealRendering = false }, view.Environment, view.ShowGrid)
            : Default;
}

/// <summary>
/// Draws 3D scenes offline for the Version History browser with the Direct3D 12 renderer on the app's shared device: the scene
/// is framed from an elevated three-quarter view (as a newly opened document) at a 4:3 aspect. One renderer serves both panes;
/// renders are serialised because the renderer holds one scene at a time. Used on the UI thread.
/// </summary>
internal sealed class Scene3DPreviewRenderer : IDisposable
{
    /// <summary>The width-to-height ratio of previews.</summary>
    public const double Aspect = 4.0 / 3.0;

    private const int MinWidth = 64;
    private const int MaxWidth = 2048;
    private const double InitialYawDegrees = 35;
    private const double InitialPitchDegrees = 22;

    private readonly IScene3DRendererFactory _factory;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private IScene3DRenderer? _renderer;
    private bool _disposed;

    private Scene3DPreviewRenderer(IScene3DRendererFactory factory, ILogger logger)
    {
        _factory = factory;
        _logger = logger;
    }

    /// <summary>The 3D document-type glyph (Segoe Fluent Icons "View 3D") shown when no preview can be drawn.</summary>
    public const string DocumentGlyph = "\uF158";

    /// <summary>
    /// Gets or sets a reason that makes <see cref="GetUnavailableReason"/> report previews as unavailable although the engine
    /// and renderer work (test switch <c>--3d-preview-unavailable</c>, so the placeholder can be checked on a PC that has both).
    /// Set once at start-up, before any window opens.
    /// </summary>
    public static string? SimulatedUnavailableReason { get; set; }

    /// <summary>
    /// Creates the renderer, or returns <see langword="null"/> with the reason when 3D previews cannot be drawn on this PC (no
    /// native 3D engine, as on ARM64, or no Direct3D 12 renderer).
    /// </summary>
    /// <param name="engines">The engine services.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="reason">Why previews are unavailable, or <see langword="null"/>.</param>
    /// <returns>The renderer, or <see langword="null"/>.</returns>
    public static Scene3DPreviewRenderer? TryCreate(EngineServices engines, ILogger logger, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(engines);
        ArgumentNullException.ThrowIfNull(logger);
        reason = GetUnavailableReason(engines);
        return reason is null ? new Scene3DPreviewRenderer(engines.Scene3DRendererFactory!, logger) : null;
    }

    /// <summary>Returns why 3D previews cannot be drawn here, or <see langword="null"/> when they can.</summary>
    /// <param name="engines">The engine services.</param>
    /// <returns>The reason, or <see langword="null"/>.</returns>
    public static string? GetUnavailableReason(EngineServices engines)
    {
        ArgumentNullException.ThrowIfNull(engines);
        if (SimulatedUnavailableReason is { Length: > 0 } simulated)
        {
            return simulated;
        }

        if (engines.Scene3DEngine is not { } engine)
        {
            return "The 3D engine is not installed in this build.";
        }

        if (!engine.Capabilities.NativeUsdAvailable)
        {
            return engine.Capabilities.Reason ?? "The 3D engine is not available on this PC.";
        }

        if (engines.Scene3DRendererFactory is not { } factory)
        {
            return "The 3D renderer is not installed in this build.";
        }

        return factory.IsAvailable(RendererBackend3D.Direct3D12Pbr, out var why)
            ? null
            : why ?? "The Direct3D 12 renderer is not available on this PC.";
    }

    /// <summary>Returns the pixel size of a preview about <paramref name="pixelWidth"/> pixels wide.</summary>
    /// <param name="pixelWidth">The wanted width.</param>
    /// <returns>The width and height.</returns>
    public static (int Width, int Height) SizeFor(int pixelWidth)
    {
        var width = Math.Clamp(pixelWidth, MinWidth, MaxWidth);
        return (width, Math.Max(MinWidth * 3 / 4, (int)Math.Round(width / Aspect)));
    }

    /// <summary>Returns the camera that frames the whole visible scene from the three-quarter view of a newly opened document.</summary>
    /// <param name="snapshot">The scene.</param>
    /// <param name="timeCode">The time code.</param>
    /// <param name="aspect">The image aspect ratio.</param>
    /// <returns>The camera.</returns>
    public static CameraState FrameCamera(SceneSnapshot snapshot, double timeCode, double aspect)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var orbit = new OrbitCameraController(snapshot.StageInfo.UpAxis);
        BoundingBox3D bounds;
        try
        {
            bounds = snapshot.ComputeWorldBounds(timeCode);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            bounds = BoundingBox3D.Empty;
        }

        if (bounds.IsFinite)
        {
            orbit.SetSceneBounds(bounds);
            orbit.Orbit(-InitialYawDegrees * Math.PI / 180.0 / orbit.OrbitRadiansPerPixel, InitialPitchDegrees * Math.PI / 180.0 / orbit.OrbitRadiansPerPixel);
            orbit.FrameBounds(bounds, aspect);
        }

        return orbit.Camera;
    }

    /// <summary>Draws a scene about <paramref name="pixelWidth"/> pixels wide (BGRA8, premultiplied).</summary>
    /// <param name="snapshot">The scene.</param>
    /// <param name="timeCode">The time code (<see cref="double.NaN"/> for a scene without animation).</param>
    /// <param name="pixelWidth">The wanted width in pixels.</param>
    /// <param name="look">The appearance.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The image.</returns>
    public async Task<ImageFrameBuffer> RenderAsync(SceneSnapshot snapshot, double timeCode, int pixelWidth, Scene3DPreviewLook look, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(look);
        ObjectDisposedException.ThrowIf(_disposed, this);
        var (width, height) = SizeFor(pixelWidth);
        var time = double.IsFinite(timeCode) ? timeCode : snapshot.StageInfo.StartTimeCode;
        var camera = FrameCamera(snapshot, time, width / (double)height);
        await _gate.WaitAsync(ct).ConfigureAwait(true);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var renderer = _renderer ??= _factory.Create(RendererBackend3D.Direct3D12Pbr);
            renderer.SetScene(snapshot);
            var request = new Scene3DOfflineRequest(
                camera,
                width,
                height,
                time,
                look.Settings with { PhotorealRendering = false },
                look.Environment,
                RendererBackend3D.Direct3D12Pbr,
                RaytraceQuality.Draft,
                TransparentBackground: false,
                PixelFormatKind.Bgra8Premultiplied)
            {
                ShowGrid = look.ShowGrid,
            };
            return await renderer.RenderToImageAsync(request, null, ct).ConfigureAwait(true);
        }
        finally
        {
            if (_disposed)
            {
                DisposeRenderer(); // the browser closed while this render ran
            }

            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_gate.Wait(0))
        {
            try
            {
                DisposeRenderer();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    private void DisposeRenderer()
    {
        try
        {
            _renderer?.Dispose();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Releasing the version preview renderer failed.");
        }

        _renderer = null;
    }
}
