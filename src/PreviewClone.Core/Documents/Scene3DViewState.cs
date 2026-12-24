using System.Collections.ObjectModel;

namespace PreviewClone.Core.Documents;

/// <summary>Ephemeral view state of a 3D scene (Milestone 4).</summary>
public sealed class Scene3DViewState : DocumentViewState
{
    /// <summary>The path of the built-in free viewport camera.</summary>
    public const string ViewportPerspectiveCameraPath = "/__ViewportPerspective__";

    private string _activeCameraPath = ViewportPerspectiveCameraPath;
    private RendererBackend3D _activeRenderer = RendererBackend3D.Direct3D12Pbr;
    private Viewport3DSettings _appearance = Viewport3DSettings.Default;
    private AnimationPlayback _animation = AnimationPlayback.Stopped;
    private TransformGizmoMode _gizmoMode = TransformGizmoMode.None;

    /// <inheritdoc />
    public override DocumentKind Kind => DocumentKind.Scene3D;

    /// <summary>Gets or sets the prim path of the active camera.</summary>
    public string ActiveCameraPath
    {
        get => _activeCameraPath;
        set => SetProperty(ref _activeCameraPath, string.IsNullOrWhiteSpace(value)
            ? throw new ArgumentException("The camera path must not be empty.", nameof(value))
            : value);
    }

    /// <summary>Gets or sets the active renderer.</summary>
    public RendererBackend3D ActiveRenderer
    {
        get => _activeRenderer;
        set => SetProperty(ref _activeRenderer, value);
    }

    /// <summary>Gets or sets the appearance settings.</summary>
    public Viewport3DSettings Appearance
    {
        get => _appearance;
        set => SetProperty(ref _appearance, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the animation playback state.</summary>
    public AnimationPlayback Animation
    {
        get => _animation;
        set => SetProperty(ref _animation, value ?? throw new ArgumentNullException(nameof(value)));
    }

    /// <summary>Gets or sets the active gizmo.</summary>
    public TransformGizmoMode GizmoMode
    {
        get => _gizmoMode;
        set => SetProperty(ref _gizmoMode, value);
    }

    /// <summary>Gets the selected prim paths.</summary>
    public ObservableCollection<string> SelectedPrimPaths { get; } = [];

    /// <summary>Gets a value indicating whether the free viewport camera is active.</summary>
    public bool IsViewportCameraActive => _activeCameraPath == ViewportPerspectiveCameraPath;
}
