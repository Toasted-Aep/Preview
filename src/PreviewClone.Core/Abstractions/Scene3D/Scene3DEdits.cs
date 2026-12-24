using System.Numerics;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>A value of a material input (Inspector Material tab).</summary>
public abstract record MaterialInputValue
{
    /// <summary>Returns the authored (untextured) value of a channel of a material, in the form the Inspector edits it.</summary>
    /// <param name="material">The material.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>A colour (Diffuse, Emissive, Specular in the specular workflow), the metallic/roughness pair (Specular in the
    /// metallic workflow) or a scalar (Opacity).</returns>
    public static MaterialInputValue FromMaterial(ScenePbrMaterial material, MaterialChannel channel)
    {
        ArgumentNullException.ThrowIfNull(material);
        return channel switch
        {
            MaterialChannel.Diffuse => new MaterialColorValue(material.BaseColor),
            MaterialChannel.Emissive => new MaterialColorValue(material.Emissive),
            MaterialChannel.Specular when material.UseSpecularWorkflow => new MaterialColorValue(material.SpecularColor),
            MaterialChannel.Specular => new MaterialMetallicRoughnessValue(material.Metallic, material.Roughness),
            _ => new MaterialScalarValue(material.Opacity),
        };
    }
}

/// <summary>A linear colour value (Diffuse, Emissive, Specular in the specular workflow).</summary>
/// <param name="Linear">The linear RGB colour (non-negative).</param>
public sealed record MaterialColorValue(Vector3 Linear) : MaterialInputValue;

/// <summary>A scalar value (Opacity).</summary>
/// <param name="Value">The value in [0, 1].</param>
public sealed record MaterialScalarValue(float Value) : MaterialInputValue;

/// <summary>The metallic/roughness pair shown for Specular in the metallic workflow.</summary>
/// <param name="Metallic">The metalness in [0, 1].</param>
/// <param name="Roughness">The roughness in [0, 1].</param>
public sealed record MaterialMetallicRoughnessValue(float Metallic, float Roughness) : MaterialInputValue;

/// <summary>A texture connection of the input (the undo value of Reset Value).</summary>
/// <param name="SourcePath">The connected shader output path (<c>/Mat/Tex.outputs:rgb</c>).</param>
/// <param name="TextureAssetPath">The texture asset path shown by the Inspector.</param>
public sealed record MaterialTextureConnection(string SourcePath, string TextureAssetPath) : MaterialInputValue;

/// <summary>
/// Reset Value: disconnects the texture of the input so its constant value (kept by the engine) becomes editable. The undo
/// of an edit to this value reconnects the previous <see cref="MaterialTextureConnection"/>.
/// </summary>
public sealed record MaterialDetachTexture : MaterialInputValue
{
    /// <summary>Gets the single instance.</summary>
    public static MaterialDetachTexture Instance { get; } = new();

    private MaterialDetachTexture()
    {
    }
}

/// <summary>
/// One undoable edit of a 3D scene (M4-DESIGN §1). Every case carries its before and after state, so the session can revert
/// it exactly; the session returns the applied edit from <see cref="IScene3DSession.ApplyAsync"/> with engine-resolved
/// values (for example the unique path of a duplicate).
/// </summary>
public abstract record Scene3DEdit
{
    /// <summary>Gets the user-facing description used for "Undo {Description}".</summary>
    public abstract string Description { get; }

    /// <summary>Gets what the edit changes, for the session's <c>SceneChange</c>.</summary>
    public abstract SceneChangeKind ChangeKind { get; }

    /// <summary>Gets the prims the edit touches.</summary>
    public abstract IReadOnlyList<string> AffectedPaths { get; }

    /// <summary>Validates a prim path argument.</summary>
    /// <param name="path">The path.</param>
    /// <param name="name">The parameter name.</param>
    /// <returns>The path.</returns>
    protected static string RequirePath(string path, string name) => ScenePath.Validate(path, name);
}

/// <summary>Sets a prim's common transform (Move / Rotate / Scale gizmos, Inspector Object tab).</summary>
public sealed record SetTransformEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="path">The prim path.</param>
    /// <param name="before">The transform before.</param>
    /// <param name="after">The transform after.</param>
    /// <param name="description">The description (default "Transform").</param>
    public SetTransformEdit(string path, TransformTrs before, TransformTrs after, string description = "Transform")
    {
        Path = RequirePath(path, nameof(path));
        Before = before;
        After = after;
        ArgumentException.ThrowIfNullOrWhiteSpace(description);
        Label = description;
    }

    /// <summary>Gets the prim path.</summary>
    public string Path { get; }

    /// <summary>Gets the transform before.</summary>
    public TransformTrs Before { get; }

    /// <summary>Gets the transform after.</summary>
    public TransformTrs After { get; init; }

    /// <summary>Gets the description given at construction ("Move", "Rotate", "Scale", …).</summary>
    public string Label { get; }

    /// <inheritdoc />
    public override string Description => Label;

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Transform;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Path];
}

/// <summary>Shows or hides a prim (Object Hierarchy eye toggle, Inspector Visible).</summary>
public sealed record SetVisibilityEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="path">The prim path.</param>
    /// <param name="before">The visibility before.</param>
    /// <param name="after">The visibility after.</param>
    public SetVisibilityEdit(string path, PrimVisibility before, PrimVisibility after)
    {
        Path = RequirePath(path, nameof(path));
        Before = before;
        After = after;
    }

    /// <summary>Gets the prim path.</summary>
    public string Path { get; }

    /// <summary>Gets the visibility before.</summary>
    public PrimVisibility Before { get; }

    /// <summary>Gets the visibility after.</summary>
    public PrimVisibility After { get; }

    /// <inheritdoc />
    public override string Description => After == PrimVisibility.Invisible ? "Hide" : "Show";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Visibility;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Path];
}

/// <summary>Sets one material input (or detaches its texture: Reset Value).</summary>
public sealed record SetMaterialInputEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="materialPath">The material prim path.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="before">The value before (a <see cref="MaterialTextureConnection"/> when detaching).</param>
    /// <param name="after">The value after (<see cref="MaterialDetachTexture.Instance"/> for Reset Value).</param>
    public SetMaterialInputEdit(string materialPath, MaterialChannel channel, MaterialInputValue before, MaterialInputValue after)
    {
        MaterialPath = RequirePath(materialPath, nameof(materialPath));
        Channel = Enum.IsDefined(channel) ? channel : throw new ArgumentOutOfRangeException(nameof(channel));
        Before = before ?? throw new ArgumentNullException(nameof(before));
        After = after ?? throw new ArgumentNullException(nameof(after));
    }

    /// <summary>Gets the material path.</summary>
    public string MaterialPath { get; }

    /// <summary>Gets the channel.</summary>
    public MaterialChannel Channel { get; }

    /// <summary>Gets the value before.</summary>
    public MaterialInputValue Before { get; }

    /// <summary>Gets the value after.</summary>
    public MaterialInputValue After { get; init; }

    /// <summary>Gets a value indicating whether this is Reset Value (detach texture).</summary>
    public bool IsResetValue => After is MaterialDetachTexture;

    /// <inheritdoc />
    public override string Description => IsResetValue ? "Reset Value" : $"Change {Channel}";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Material;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [MaterialPath];
}

/// <summary>Duplicates a prim (Alt+Drag) under the same parent with a unique sibling name.</summary>
public sealed record DuplicatePrimEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="sourcePath">The prim to copy.</param>
    /// <param name="newPath">The path of the copy, or <see langword="null"/> to let the engine choose <c>&lt;name&gt;_copy…</c>.</param>
    public DuplicatePrimEdit(string sourcePath, string? newPath = null)
    {
        SourcePath = RequirePath(sourcePath, nameof(sourcePath));
        if (newPath is not null && ScenePath.GetParent(RequirePath(newPath, nameof(newPath))) != ScenePath.GetParent(SourcePath))
        {
            throw new ArgumentException("A duplicate is created next to its source.", nameof(newPath));
        }

        NewPath = newPath;
    }

    /// <summary>Gets the source path.</summary>
    public string SourcePath { get; }

    /// <summary>Gets the path of the copy (set by the engine when applied).</summary>
    public string? NewPath { get; }

    /// <inheritdoc />
    public override string Description => "Duplicate";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Topology;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => NewPath is null ? [SourcePath] : [SourcePath, NewPath];
}

/// <summary>Adds a camera prim at a world placement (Cameras sidebar "+").</summary>
public sealed record AddCameraEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="camera">The camera (its path must be free).</param>
    /// <param name="cameraToWorld">The camera's world matrix (the current viewpoint).</param>
    public AddCameraEdit(SceneCamera camera, Matrix4x4 cameraToWorld)
    {
        Camera = camera ?? throw new ArgumentNullException(nameof(camera));
        CameraToWorld = cameraToWorld;
    }

    /// <summary>Gets the camera.</summary>
    public SceneCamera Camera { get; }

    /// <summary>Gets the camera's world matrix.</summary>
    public Matrix4x4 CameraToWorld { get; }

    /// <inheritdoc />
    public override string Description => Camera.Kind == CameraKind.Immersive ? "Add Immersive Camera" : "Add Camera";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Cameras | SceneChangeKind.Topology;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Camera.Path];
}

/// <summary>Removes a camera prim (keeps its data and placement for undo).</summary>
public sealed record RemoveCameraEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="camera">The camera being removed.</param>
    /// <param name="cameraToWorld">Its world matrix (restored on undo).</param>
    public RemoveCameraEdit(SceneCamera camera, Matrix4x4 cameraToWorld)
    {
        Camera = camera ?? throw new ArgumentNullException(nameof(camera));
        CameraToWorld = cameraToWorld;
    }

    /// <summary>Gets the camera.</summary>
    public SceneCamera Camera { get; }

    /// <summary>Gets the camera's world matrix.</summary>
    public Matrix4x4 CameraToWorld { get; }

    /// <inheritdoc />
    public override string Description => "Remove Camera";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Cameras | SceneChangeKind.Topology;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Camera.Path];
}

/// <summary>Changes a camera's attributes (Inspector Camera tab, lock toggle).</summary>
public sealed record SetCameraEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="before">The camera before.</param>
    /// <param name="after">The camera after (same path).</param>
    public SetCameraEdit(SceneCamera before, SceneCamera after)
    {
        Before = before ?? throw new ArgumentNullException(nameof(before));
        After = after ?? throw new ArgumentNullException(nameof(after));
        if (before.Path != after.Path)
        {
            throw new ArgumentException("A camera edit cannot change the camera's path.", nameof(after));
        }
    }

    /// <summary>Gets the camera before.</summary>
    public SceneCamera Before { get; }

    /// <summary>Gets the camera after.</summary>
    public SceneCamera After { get; init; }

    /// <inheritdoc />
    public override string Description => Before.IsLocked != After.IsLocked ? (After.IsLocked ? "Lock Camera" : "Unlock Camera") : "Change Camera";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Cameras;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Before.Path];
}

/// <summary>Moves a prim's pivot without moving the prim (Adjust Pivot): the translation compensates.</summary>
public sealed record SetPivotEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="path">The prim path.</param>
    /// <param name="before">The transform before.</param>
    /// <param name="newPivot">The new pivot (local space).</param>
    public SetPivotEdit(string path, TransformTrs before, Vector3 newPivot)
    {
        Path = RequirePath(path, nameof(path));
        Before = before;
        After = before.WithPivotPreservingPlacement(newPivot);
    }

    /// <summary>Gets the prim path.</summary>
    public string Path { get; }

    /// <summary>Gets the transform before.</summary>
    public TransformTrs Before { get; }

    /// <summary>Gets the transform after (same placement, new pivot).</summary>
    public TransformTrs After { get; }

    /// <inheritdoc />
    public override string Description => "Adjust Pivot";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Transform;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Path];
}

/// <summary>Resets a prim's pivot to its local origin without moving the prim (Reset Pivot).</summary>
public sealed record ResetPivotEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="path">The prim path.</param>
    /// <param name="before">The transform before.</param>
    public ResetPivotEdit(string path, TransformTrs before)
    {
        Path = RequirePath(path, nameof(path));
        Before = before;
        After = before.WithPivotPreservingPlacement(Vector3.Zero);
    }

    /// <summary>Gets the prim path.</summary>
    public string Path { get; }

    /// <summary>Gets the transform before.</summary>
    public TransformTrs Before { get; }

    /// <summary>Gets the transform after (pivot at the origin).</summary>
    public TransformTrs After { get; }

    /// <inheritdoc />
    public override string Description => "Reset Pivot";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Transform;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [Path];
}

/// <summary>Changes the stage up axis, applying the reorientation on a root xform (Inspector General: Y-up / Z-up).</summary>
public sealed record ReorientStageEdit : Scene3DEdit
{
    /// <summary>Initializes the edit.</summary>
    /// <param name="before">The up axis before.</param>
    /// <param name="after">The up axis after.</param>
    public ReorientStageEdit(UpAxis before, UpAxis after)
    {
        Before = Enum.IsDefined(before) ? before : throw new ArgumentOutOfRangeException(nameof(before));
        After = Enum.IsDefined(after) ? after : throw new ArgumentOutOfRangeException(nameof(after));
    }

    /// <summary>Gets the up axis before.</summary>
    public UpAxis Before { get; }

    /// <summary>Gets the up axis after.</summary>
    public UpAxis After { get; }

    /// <inheritdoc />
    public override string Description => After == UpAxis.Z ? "Reorient to Z-up" : "Reorient to Y-up";

    /// <inheritdoc />
    public override SceneChangeKind ChangeKind => SceneChangeKind.Stage | SceneChangeKind.Transform;

    /// <inheritdoc />
    public override IReadOnlyList<string> AffectedPaths => [];
}
