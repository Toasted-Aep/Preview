using System.Numerics;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>The procedurally generated HDR lighting environments (no downloaded HDRIs).</summary>
public enum EnvironmentPreset
{
    /// <summary>A soft studio with key and fill areas (default).</summary>
    Studio,

    /// <summary>A uniform neutral grey environment.</summary>
    Neutral,

    /// <summary>A sky with a sun and a ground plane.</summary>
    Outdoor,

    /// <summary>Only the stage's own lights (dark environment).</summary>
    StageLights,
}

/// <summary>Raytracer quality presets for offline export.</summary>
public enum RaytraceQuality
{
    /// <summary>16 samples per pixel, 4 bounces.</summary>
    Draft,

    /// <summary>128 samples per pixel, 8 bounces.</summary>
    Good,

    /// <summary>1024 samples per pixel, 12 bounces.</summary>
    Best,
}

/// <summary>The sample and bounce counts of a <see cref="RaytraceQuality"/>.</summary>
/// <param name="SamplesPerPixel">Samples per pixel.</param>
/// <param name="MaxBounces">Maximum path length in bounces.</param>
public readonly record struct RaytraceQualitySettings(int SamplesPerPixel, int MaxBounces)
{
    /// <summary>Returns the settings of a preset (Draft 16/4, Good 128/8, Best 1024/12).</summary>
    /// <param name="quality">The preset.</param>
    /// <returns>The settings.</returns>
    public static RaytraceQualitySettings For(RaytraceQuality quality) => quality switch
    {
        RaytraceQuality.Draft => new(16, 4),
        RaytraceQuality.Good => new(128, 8),
        RaytraceQuality.Best => new(1024, 12),
        _ => throw new ArgumentOutOfRangeException(nameof(quality)),
    };
}

/// <summary>How a viewport pick resolves the object under the cursor (M4-DESIGN §7).</summary>
public enum PickMode
{
    /// <summary>Click: the mesh or group (model-level ancestor).</summary>
    Group,

    /// <summary>Alt-click: the exact mesh prim or GeomSubset.</summary>
    SubMesh,

    /// <summary>Alt+Shift-click: the bound material.</summary>
    Material,
}

/// <summary>The result of a viewport pick.</summary>
/// <param name="PrimPath">The picked geometry prim (mesh, points, volume).</param>
/// <param name="SubsetPath">The GeomSubset under the cursor, or <see langword="null"/>.</param>
/// <param name="MaterialPath">The bound material, or <see langword="null"/>.</param>
/// <param name="WorldPosition">The world position of the hit.</param>
/// <param name="WorldNormal">The unit world normal at the hit.</param>
public sealed record ScenePickResult(string PrimPath, string? SubsetPath, string? MaterialPath, Vector3 WorldPosition, Vector3 WorldNormal);

/// <summary>What the gizmo overlay pass draws on top of the frame.</summary>
/// <param name="Mode">The gizmo mode.</param>
/// <param name="Pivot">The world pivot.</param>
/// <param name="Orientation">The gizmo axes (rows 1–3 = X, Y, Z directions).</param>
/// <param name="Layout">The screen-space layout.</param>
/// <param name="HoveredHandle">The highlighted handle.</param>
/// <param name="ActiveHandle">The handle being dragged.</param>
/// <param name="ShowPivotHandle">Whether the pivot handle is shown (Adjust Pivot).</param>
public sealed record GizmoOverlay(
    TransformGizmoMode Mode,
    Vector3 Pivot,
    Matrix4x4 Orientation,
    GizmoLayout Layout,
    GizmoHandleKind HoveredHandle = GizmoHandleKind.None,
    GizmoHandleKind ActiveHandle = GizmoHandleKind.None,
    bool ShowPivotHandle = false);

/// <summary>One interactive frame of a 3D viewport.</summary>
/// <param name="Camera">The viewing camera.</param>
/// <param name="ViewportPixels">The viewport size in physical pixels.</param>
/// <param name="TimeCode">The time code.</param>
/// <param name="Settings">Exposure, gamma, photoreal, shadow distance.</param>
/// <param name="Environment">The lighting environment.</param>
/// <param name="Backend">The renderer backend.</param>
/// <param name="SelectionPaths">The selected prims (outlined).</param>
/// <param name="Gizmo">The gizmo overlay, or <see langword="null"/>.</param>
/// <param name="Progressive">Whether the raytracer accumulates progressively.</param>
public sealed record Scene3DFrameRequest(
    CameraState Camera,
    SizeD ViewportPixels,
    double TimeCode,
    Viewport3DSettings Settings,
    EnvironmentPreset Environment,
    RendererBackend3D Backend,
    IReadOnlyList<string> SelectionPaths,
    GizmoOverlay? Gizmo = null,
    bool Progressive = true)
{
    /// <summary>Gets a value indicating whether the infinite ground grid is drawn (<c>Scene3DShowGrid</c>).</summary>
    public bool ShowGrid { get; init; } = true;
}

/// <summary>An offline render (export, thumbnails).</summary>
/// <param name="Camera">The viewing camera.</param>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="TimeCode">The time code.</param>
/// <param name="Settings">Exposure, gamma, photoreal, shadow distance.</param>
/// <param name="Environment">The lighting environment.</param>
/// <param name="Backend">The renderer backend.</param>
/// <param name="Quality">The raytracer quality (ignored by rasterisers).</param>
/// <param name="TransparentBackground">Whether the background is transparent instead of the environment.</param>
/// <param name="OutputFormat"><see cref="PixelFormatKind.Rgba16Float"/> (scene-referred) or <see cref="PixelFormatKind.Bgra8Premultiplied"/> (tone-mapped sRGB).</param>
public sealed record Scene3DOfflineRequest(
    CameraState Camera,
    int Width,
    int Height,
    double TimeCode,
    Viewport3DSettings Settings,
    EnvironmentPreset Environment,
    RendererBackend3D Backend,
    RaytraceQuality Quality = RaytraceQuality.Good,
    bool TransparentBackground = false,
    PixelFormatKind OutputFormat = PixelFormatKind.Bgra8Premultiplied)
{
    /// <summary>Gets the view matrix to use instead of the camera's (a stereo eye), or <see langword="null"/>.</summary>
    public Matrix4x4? ViewOverride { get; init; }

    /// <summary>Gets the reverse-Z projection to use instead of the camera's (an off-axis stereo eye), or <see langword="null"/>.</summary>
    public Matrix4x4? ProjectionOverride { get; init; }

    /// <summary>Gets a value indicating whether the ground grid is drawn (off by default for exports).</summary>
    public bool ShowGrid { get; init; }
}

/// <summary>
/// A 3D renderer for one viewport (M4-DESIGN §1, §5). Interactive frames are drawn into the window's shared FP16 canvas
/// through <see cref="CanvasContent"/>: <see cref="Render"/> stores the request and asks the canvas for a redraw; the
/// pixels land in the canvas texture the next time the canvas renderer records a frame, so the M2 glass pass samples them
/// like any other content. Call members from the UI thread.
/// </summary>
public interface IScene3DRenderer : IDisposable
{
    /// <summary>Gets the backend of the last requested frame (<see cref="Scene3DFrameRequest.Backend"/> switches it).</summary>
    RendererBackend3D Backend { get; }

    /// <summary>Gets the canvas content to attach with <see cref="ICanvasRenderer.SetContent"/>.</summary>
    ICanvasContent CanvasContent { get; }

    /// <summary>Returns whether a backend can be used, with the reason when it cannot (Appearance popover).</summary>
    /// <param name="backend">The backend.</param>
    /// <param name="reason">The reason, or <see langword="null"/>.</param>
    /// <returns>Whether the backend is available.</returns>
    bool IsAvailable(RendererBackend3D backend, out string? reason);

    /// <summary>Replaces the scene (uploads everything).</summary>
    /// <param name="snapshot">The snapshot.</param>
    void SetScene(SceneSnapshot snapshot);

    /// <summary>Applies an incremental change (only the affected GPU data is updated).</summary>
    /// <param name="change">The change.</param>
    /// <param name="snapshot">The snapshot after the change.</param>
    void ApplyChange(SceneChange change, SceneSnapshot snapshot);

    /// <summary>Requests a frame; it is drawn into the canvas on the canvas renderer's next frame.</summary>
    /// <param name="request">The frame request.</param>
    void Render(Scene3DFrameRequest request);

    /// <summary>Picks the object under a viewport pixel from the last frame's ID buffer.</summary>
    /// <param name="pixel">The pixel (physical, top-left origin).</param>
    /// <param name="mode">The pick mode.</param>
    /// <returns>The hit, or <see langword="null"/> for the background.</returns>
    ScenePickResult? Pick(PointD pixel, PickMode mode);

    /// <summary>Renders an image offline (export); the raytracer falls back to the CPU tracer when DXR is unavailable.</summary>
    /// <param name="request">The request.</param>
    /// <param name="progress">Progress in [0, 1], or <see langword="null"/>.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The image.</returns>
    Task<ImageFrameBuffer> RenderToImageAsync(Scene3DOfflineRequest request, IProgress<double>? progress = null, CancellationToken ct = default);
}

/// <summary>Creates 3D renderers on the app's shared GPU device (<see cref="IGpuDeviceProvider"/>).</summary>
public interface IScene3DRendererFactory
{
    /// <summary>Returns whether a backend can be used on this machine, with the reason when it cannot.</summary>
    /// <param name="backend">The backend.</param>
    /// <param name="reason">The reason, or <see langword="null"/>.</param>
    /// <returns>Whether the backend is available.</returns>
    bool IsAvailable(RendererBackend3D backend, out string? reason);

    /// <summary>Creates a renderer for one viewport.</summary>
    /// <param name="backend">The initial backend (falls back to <see cref="RendererBackend3D.Direct3D12Pbr"/> when unavailable).</param>
    /// <returns>The renderer.</returns>
    IScene3DRenderer Create(RendererBackend3D backend = RendererBackend3D.Direct3D12Pbr);
}
