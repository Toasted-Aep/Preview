using PreviewClone.Core.Abstractions.Scene3D;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// The selection and placement rules of a composed scene (M4-DESIGN §7/§8): what a click with modifiers selects, which prim
/// is the scene's enclosing root (a click never selects it) and where new cameras are created.
/// </summary>
public static class SceneSelection
{
    private const string CamerasGroupName = "Cameras";

    /// <summary>Returns the pick mode of a click: plain = group, Alt = exact sub-mesh, Alt+Shift = bound material.</summary>
    /// <param name="modifiers">The modifiers held at the press.</param>
    /// <returns>The pick mode.</returns>
    public static PickMode GetPickMode(ViewportModifiers modifiers) => (modifiers & (ViewportModifiers.Alt | ViewportModifiers.Shift)) switch
    {
        ViewportModifiers.Alt | ViewportModifiers.Shift => PickMode.Material,
        ViewportModifiers.Alt => PickMode.SubMesh,
        _ => PickMode.Group,
    };

    /// <summary>Returns whether a click adds to (or removes from) the selection: Shift without Alt.</summary>
    /// <param name="modifiers">The modifiers held at the press.</param>
    /// <returns>Whether the click toggles the object.</returns>
    public static bool AddsToSelection(ViewportModifiers modifiers)
        => (modifiers & (ViewportModifiers.Alt | ViewportModifiers.Shift)) == ViewportModifiers.Shift;

    /// <summary>
    /// Finds the prim that encloses the whole scene: the default prim, or without one the only root prim that holds
    /// geometry. Other root prims (cameras, materials) do not change the answer.
    /// </summary>
    /// <param name="snapshot">The scene.</param>
    /// <returns>The path, or <see langword="null"/> when several root prims hold geometry.</returns>
    public static string? FindEnclosingRoot(SceneSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.StageInfo.DefaultPrimPath is { } defaultPrim && defaultPrim != ScenePath.Root && snapshot.FindPrim(defaultPrim) is not null)
        {
            return defaultPrim;
        }

        string? only = null;
        var geometry = snapshot.Meshes.Select(static m => m.PrimPath)
            .Concat(snapshot.SplatClouds.Select(static c => c.PrimPath))
            .Concat(snapshot.Volumes.Select(static v => v.PrimPath));
        foreach (var path in geometry)
        {
            var second = path.IndexOf('/', 1);
            var root = second < 0 ? path : path[..second];
            if (only is not null && only != root)
            {
                return null;
            }

            only = root;
        }

        return only;
    }

    /// <summary>
    /// Resolves a plain click to the prim to select: the top-most ancestor of the picked prim below the enclosing root; a
    /// second click on the selected object drills down one level.
    /// </summary>
    /// <param name="pickedPath">The picked geometry prim.</param>
    /// <param name="enclosingRoot">The result of <see cref="FindEnclosingRoot"/>.</param>
    /// <param name="selection">The current selection.</param>
    /// <param name="drillDown">Whether an earlier click made the selection (only then a click goes one level deeper).</param>
    /// <returns>The prim to select.</returns>
    public static string ResolveClick(string pickedPath, string? enclosingRoot, IReadOnlyList<string> selection, bool drillDown)
    {
        ArgumentNullException.ThrowIfNull(pickedPath);
        ArgumentNullException.ThrowIfNull(selection);
        var chain = new List<string>();
        for (var p = pickedPath; p is not null && p != ScenePath.Root; p = ScenePath.GetParent(p))
        {
            chain.Insert(0, p);
        }

        if (chain.Count == 0)
        {
            return pickedPath;
        }

        var start = enclosingRoot is null ? 0 : Math.Min(chain.IndexOf(enclosingRoot) + 1, chain.Count - 1);
        if (!drillDown || selection.Count != 1)
        {
            return chain[start];
        }

        var index = chain.IndexOf(selection[0]);
        return index < start ? chain[start] : chain[Math.Min(index + 1, chain.Count - 1)];
    }

    /// <summary>
    /// Chooses the parent of a new camera: an existing <c>Cameras</c> group of the enclosing root, else that root, so that
    /// scenes referencing this file include the camera. The stage root is used when there is no such group prim, or when it is
    /// an instance (its children are read-only).
    /// </summary>
    /// <param name="snapshot">The scene.</param>
    /// <returns>The parent path (<see cref="ScenePath.Root"/> for the stage root).</returns>
    public static string FindCameraParent(SceneSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (FindEnclosingRoot(snapshot) is not { } root || !AcceptsChildren(snapshot, root))
        {
            return ScenePath.Root;
        }

        var group = ScenePath.Append(root, CamerasGroupName);
        return AcceptsChildren(snapshot, group) ? group : root;
    }

    /// <summary>Returns a free path for a new camera (<c>Camera1</c>, <c>ImmersiveCamera2</c>, …) under <see cref="FindCameraParent"/>.</summary>
    /// <param name="snapshot">The scene.</param>
    /// <param name="baseName">The name without its number.</param>
    /// <returns>The path.</returns>
    public static string MakeCameraPath(SceneSnapshot snapshot, string baseName)
    {
        var parent = FindCameraParent(snapshot);
        for (var n = 1; ; n++)
        {
            var path = ScenePath.Append(parent, baseName + n.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (snapshot.FindPrim(path) is null)
            {
                return path;
            }
        }
    }

    private static bool AcceptsChildren(SceneSnapshot snapshot, string path)
        => snapshot.FindPrim(path) is { IsActive: true, IsInstanceProxy: false } prim
           && prim.TypeName is "Xform" or "Scope" or ""
           && !snapshot.Prims.Any(p => p.IsInstanceProxy && p.ParentPath == path);
}
