namespace PreviewClone.Core.Documents;

/// <summary>The 3D renderer backends (Milestone 4).</summary>
public enum RendererBackend3D
{
    /// <summary>Direct3D 12 physically based renderer (default).</summary>
    Direct3D12Pbr,

    /// <summary>OpenUSD Hydra Storm + D3D12 compute Gaussian-splat rasterizer.</summary>
    OpenUsdStorm,

    /// <summary>DXR / Embree raytracer.</summary>
    Raytracer,
}

/// <summary>3D source formats (Milestone 4).</summary>
public enum Format3D
{
    /// <summary>OpenUSD (any encoding, <c>.usd</c>).</summary>
    Usd,

    /// <summary>OpenUSD ASCII.</summary>
    Usda,

    /// <summary>OpenUSD binary crate.</summary>
    Usdc,

    /// <summary>OpenUSD zip package.</summary>
    Usdz,

    /// <summary>Stanford PLY (meshes and 3D Gaussian splats).</summary>
    Ply,

    /// <summary>STL mesh.</summary>
    Stl,

    /// <summary>OpenVDB volume.</summary>
    Vdb,

    /// <summary>glTF 2.0 (optional).</summary>
    Gltf,
}

/// <summary>The active transform gizmo of the 3D viewport.</summary>
public enum TransformGizmoMode
{
    /// <summary>No gizmo.</summary>
    None,

    /// <summary>Move gizmo.</summary>
    Translate,

    /// <summary>Rotate gizmo.</summary>
    Rotate,

    /// <summary>Scale gizmo.</summary>
    Scale,
}

/// <summary>The up axis of a USD stage.</summary>
public enum UpAxis
{
    /// <summary>+Y is up (USD default).</summary>
    Y,

    /// <summary>+Z is up.</summary>
    Z,
}

/// <summary>The kind of a user camera prim.</summary>
public enum CameraKind
{
    /// <summary>A standard perspective camera.</summary>
    Standard,

    /// <summary>A stereo camera for spatial/immersive output.</summary>
    Immersive,
}

/// <summary>3D viewport appearance settings (Appearance popover, Milestone 4).</summary>
/// <param name="Exposure">Exposure compensation in EV stops.</param>
/// <param name="Gamma">Display gamma.</param>
/// <param name="PhotorealRendering">Photoreal toggle; when on, the renderer and environment controls are disabled.</param>
/// <param name="ShadowDistance">Raytracer shadow distance in metres.</param>
public sealed record Viewport3DSettings(double Exposure, double Gamma, bool PhotorealRendering, double ShadowDistance)
{
    /// <summary>Gets the default settings (0 EV, gamma 2.2, photoreal off, 1 m shadow distance).</summary>
    public static Viewport3DSettings Default { get; } = new(0.0, 2.2, false, 1.0);

    /// <summary>Gets a value indicating whether the renderer selector is enabled (photoreal disables it).</summary>
    public bool IsRendererSelectable => !PhotorealRendering;

    /// <summary>Returns whether the Shadow Distance slider is enabled: Raytracer only, with Photoreal off.</summary>
    /// <param name="renderer">The active renderer.</param>
    /// <returns>Whether the slider is enabled.</returns>
    public bool IsShadowDistanceEnabled(RendererBackend3D renderer)
        => renderer == RendererBackend3D.Raytracer && !PhotorealRendering;
}

/// <summary>A user-defined camera prim (Cameras sidebar, Milestone 4).</summary>
/// <param name="Path">The USD prim path.</param>
/// <param name="Kind">Standard or immersive.</param>
/// <param name="FocalLengthMm">Focal length in millimetres.</param>
/// <param name="VerticalAperture">Vertical aperture in millimetres.</param>
/// <param name="ResolutionWidth">Output width in pixels.</param>
/// <param name="ResolutionHeight">Output height in pixels.</param>
/// <param name="Ipd">Inter-pupillary distance in millimetres (immersive).</param>
/// <param name="ConvergenceDistance">Stereo convergence distance in metres (immersive).</param>
/// <param name="IsLocked">Whether the camera is locked against viewport navigation.</param>
public sealed record CameraPrimSpec(
    string Path,
    CameraKind Kind,
    double FocalLengthMm,
    double VerticalAperture,
    int ResolutionWidth,
    int ResolutionHeight,
    double Ipd,
    double ConvergenceDistance,
    bool IsLocked);

/// <summary>Animation scrubber state (Milestone 4). Times are in stage time codes.</summary>
/// <param name="CurrentTime">The current time.</param>
/// <param name="StartTime">The first time code.</param>
/// <param name="EndTime">The last time code.</param>
/// <param name="IsPlaying">Whether playback is running.</param>
/// <param name="PlayOnce">Whether playback stops at the end (Alt-click Play) instead of looping.</param>
public sealed record AnimationPlayback(double CurrentTime, double StartTime, double EndTime, bool IsPlaying, bool PlayOnce)
{
    /// <summary>Gets a stopped, empty timeline.</summary>
    public static AnimationPlayback Stopped { get; } = new(0, 0, 0, false, false);

    /// <summary>Gets a value indicating whether the stage has an animated range.</summary>
    public bool HasAnimation => EndTime > StartTime;
}
