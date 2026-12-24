using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// One row of the Object Hierarchy sidebar (M4-DESIGN §8): a prim with its Segoe Fluent type icon, an eye toggle, the star of a
/// file reference root and a lazily loaded child list.
/// </summary>
public sealed partial class PrimRow : ObservableObject
{
    private bool _isExpanded;
    private bool _isSelected;
    private bool _isHidden;
    private bool _isEffectivelyVisible = true;

    /// <summary>Initializes a new instance of the <see cref="PrimRow"/> class.</summary>
    /// <param name="prim">The prim.</param>
    /// <param name="depth">The nesting depth (0 = top level).</param>
    /// <param name="secondary">Secondary text (the parent path of a search result), or <see langword="null"/>.</param>
    public PrimRow(ScenePrimInfo prim, int depth, string? secondary = null)
    {
        ArgumentNullException.ThrowIfNull(prim);
        Path = prim.Path;
        Name = prim.Name;
        TypeName = string.IsNullOrEmpty(prim.TypeName) ? "Prim" : prim.TypeName;
        Depth = depth;
        HasChildren = prim.ChildCount > 0 && secondary is null;
        IsFileReferenceRoot = prim.IsFileReferenceRoot;
        IsActive = prim.IsActive;
        CanToggleVisibility = prim is { IsImageable: true, IsActive: true, IsInstanceProxy: false };
        _isHidden = prim.Visibility == PrimVisibility.Invisible;
        Secondary = secondary;
        Glyph = GlyphFor(TypeName);
    }

    /// <summary>Gets the prim path.</summary>
    public string Path { get; }

    /// <summary>Gets the prim name.</summary>
    public string Name { get; }

    /// <summary>Gets the USD type name.</summary>
    public string TypeName { get; }

    /// <summary>Gets the nesting depth.</summary>
    public int Depth { get; }

    /// <summary>Gets the indentation in DIPs.</summary>
    public double IndentWidth => Depth * 14;

    /// <summary>Gets a value indicating whether the prim has children.</summary>
    public bool HasChildren { get; }

    /// <summary>Gets a value indicating whether the prim brings in an external file (star).</summary>
    public bool IsFileReferenceRoot { get; }

    /// <summary>Gets a value indicating whether the prim is active.</summary>
    public bool IsActive { get; }

    /// <summary>Gets a value indicating whether the row has an eye toggle: materials, shaders and prims inside instances have none.</summary>
    public bool CanToggleVisibility { get; }

    /// <summary>Gets the secondary text (search results show the parent path), or <see langword="null"/>.</summary>
    public string? Secondary { get; }

    /// <summary>Gets a value indicating whether a secondary line is shown.</summary>
    public bool HasSecondary => Secondary is not null;

    /// <summary>Gets the Segoe Fluent Icons glyph of the prim type.</summary>
    public string Glyph { get; }

    /// <summary>Gets the tooltip of the row.</summary>
    public string ToolTip => IsFileReferenceRoot ? $"{TypeName} — file reference root" : TypeName;

    /// <summary>Gets or sets the loaded children, or <see langword="null"/> before they were loaded.</summary>
    public IReadOnlyList<PrimRow>? Children { get; set; }

    /// <summary>Gets or sets a value indicating whether the row is expanded.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetProperty(ref _isExpanded, value))
            {
                OnPropertyChanged(nameof(ChevronAutomationName));
            }
        }
    }

    /// <summary>Gets the accessible name of the expand button ("Expand Table").</summary>
    public string ChevronAutomationName => $"{(_isExpanded ? "Collapse" : "Expand")} {Name}";

    /// <summary>Gets or sets a value indicating whether the row is selected.</summary>
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    /// <summary>Gets or sets a value indicating whether the prim's own visibility is Invisible (eye off).</summary>
    public bool IsHidden
    {
        get => _isHidden;
        set
        {
            if (SetProperty(ref _isHidden, value))
            {
                OnPropertyChanged(nameof(EyeGlyph));
                OnPropertyChanged(nameof(EyeToolTip));
                OnPropertyChanged(nameof(EyeAutomationName));
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the prim is drawn (no invisible ancestor).</summary>
    public bool IsEffectivelyVisible
    {
        get => _isEffectivelyVisible;
        set
        {
            if (SetProperty(ref _isEffectivelyVisible, value))
            {
                OnPropertyChanged(nameof(ContentOpacity));
            }
        }
    }

    /// <summary>Gets the opacity of the name and icon (dimmed while hidden or inactive).</summary>
    public double ContentOpacity => _isEffectivelyVisible && IsActive ? 1.0 : 0.45;

    /// <summary>Gets the eye glyph.</summary>
    public string EyeGlyph => _isHidden ? "\uED1A" : "\uE890";

    /// <summary>Gets the eye tooltip.</summary>
    public string EyeToolTip => _isHidden ? "Show" : "Hide";

    /// <summary>Gets the accessible name of the eye toggle ("Hide Ball"), so that screen readers and UI Automation can tell rows apart.</summary>
    public string EyeAutomationName => $"{EyeToolTip} {Name}";

    /// <summary>Returns the row's accessible name (the list item announces it).</summary>
    /// <returns>The name and type.</returns>
    public override string ToString() => $"{Name}, {TypeName}";

    /// <summary>Returns the Segoe Fluent Icons glyph of a USD prim type.</summary>
    /// <param name="typeName">The type name.</param>
    /// <returns>The glyph.</returns>
    public static string GlyphFor(string typeName) => typeName switch
    {
        "Mesh" or "Cube" or "Sphere" or "Cylinder" or "Cone" or "Capsule" or "Plane" or "NurbsPatch" or "BasisCurves" or "NurbsCurves" => "\uE7B8",
        "Xform" or "Scope" => "\uE8B7",
        "Camera" => "\uE722",
        "DistantLight" => "\uE706",
        "SphereLight" or "RectLight" or "DiskLight" or "CylinderLight" or "DomeLight" or "PortalLight" or "GeometryLight" => "\uEA80",
        "Material" or "Shader" or "NodeGraph" => "\uE790",
        "Volume" or "OpenVDBAsset" or "Field3DAsset" => "\uE753",
        "Points" or "ParticleField3DGaussianSplat" or "ParticleField" => "\uECA5",
        "PointInstancer" => "\uE8C8",
        "SkelRoot" or "Skeleton" or "SkelAnimation" => "\uE77B",
        "GeomSubset" => "\uE8FD",
        _ => "\uE71D",
    };
}

/// <summary>One card of the Cameras sidebar (M4-DESIGN §8): a live thumbnail, the camera kind and a lock toggle.</summary>
public sealed partial class CameraCard : ObservableObject
{
    private ImageSource? _image;
    private bool _isLocked;
    private bool _isActive;

    /// <summary>Initializes a new instance of the <see cref="CameraCard"/> class.</summary>
    /// <param name="camera">The camera.</param>
    public CameraCard(SceneCamera camera)
    {
        ArgumentNullException.ThrowIfNull(camera);
        Camera = camera;
        _isLocked = camera.IsLocked;
    }

    /// <summary>Gets or sets the camera (updated after edits).</summary>
    public SceneCamera Camera { get; set; }

    /// <summary>Gets the camera path.</summary>
    public string Path => Camera.Path;

    /// <summary>Gets the camera name.</summary>
    public string Name => ScenePath.GetName(Camera.Path);

    /// <summary>Gets the kind caption ("Standard · 50 mm" / "Immersive · 63 mm IPD").</summary>
    public string Caption => Camera.Kind == Core.Documents.CameraKind.Immersive
        ? string.Format(System.Globalization.CultureInfo.CurrentCulture, "Immersive · {0:0} mm · IPD {1:0} mm", Camera.FocalLengthMm, Camera.IpdMm)
        : string.Format(System.Globalization.CultureInfo.CurrentCulture, "Standard · {0:0} mm", Camera.FocalLengthMm);

    /// <summary>Gets the thumbnail height for the sidebar width (film aspect).</summary>
    public double ThumbAspect => Camera.ResolutionWidth / (double)Math.Max(1, Camera.ResolutionHeight);

    /// <summary>Gets or sets the live thumbnail.</summary>
    public ImageSource? Image { get => _image; set => SetProperty(ref _image, value); }

    /// <summary>Gets or sets the stamp of the last rendered thumbnail (scene revision, time, appearance).</summary>
    public string? RenderedStamp { get; set; }

    /// <summary>Gets or sets a value indicating whether the camera is locked.</summary>
    public bool IsLocked
    {
        get => _isLocked;
        set
        {
            if (SetProperty(ref _isLocked, value))
            {
                OnPropertyChanged(nameof(LockGlyph));
                OnPropertyChanged(nameof(LockToolTip));
                OnPropertyChanged(nameof(LockAutomationName));
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the viewport looks through this camera.</summary>
    public bool IsActive { get => _isActive; set => SetProperty(ref _isActive, value); }

    /// <summary>Gets the lock glyph.</summary>
    public string LockGlyph => _isLocked ? "\uE72E" : "\uE785";

    /// <summary>Gets the lock tooltip.</summary>
    public string LockToolTip => _isLocked ? "Unlock camera" : "Lock camera";

    /// <summary>Gets the accessible name of the lock toggle ("Lock camera Hero").</summary>
    public string LockAutomationName => $"{LockToolTip} {Name}";

    /// <summary>Returns the accessible name of the list item.</summary>
    /// <returns>The name.</returns>
    public override string ToString() => $"{Name}, {Caption}";

    /// <summary>Refreshes the bindings after <see cref="Camera"/> changed.</summary>
    public void NotifyCameraChanged()
    {
        IsLocked = Camera.IsLocked;
        OnPropertyChanged(nameof(Caption));
        OnPropertyChanged(nameof(ThumbAspect));
    }
}
