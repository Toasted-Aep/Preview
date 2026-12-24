using System.Numerics;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D;

namespace PreviewClone.App.Scene3D;

/// <summary>
/// The editing side of the 3D document view (M4-DESIGN §7/§8): transform targets of the selection, local TRS reads, live
/// gizmo previews applied straight to the session (outside the undo stack) and the multi-edit <see cref="Scene3DCommand"/>
/// committed on release, the Adjust Pivot state and material channel reads for the Inspector.
/// </summary>
internal sealed partial class Scene3DDocumentView
{
    private static readonly HashSet<string> s_untransformableTypes = new(StringComparer.Ordinal)
    {
        "Material", "Shader", "NodeGraph", "GeomSubset", "Scope", "GeomSubsetFamily",
    };

    private readonly Dictionary<string, Vector3> _pivots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pivotLoads = new(StringComparer.Ordinal);
    private bool _adjustingPivot;
    private bool _constrainProportions;

    /// <summary>Gets or sets the size of the viewport that last rendered this document, in physical pixels (export defaults).</summary>
    public Core.Geometry.SizeD ViewportPixels { get; set; } = new(1920, 1080);

    /// <summary>Gets a value indicating whether the document accepts edits (it is not view-only).</summary>
    public bool CanEdit => Session.EditPolicy != Scene3DEditMode.ViewOnly;

    /// <summary>Gets why the document is view-only (shown when an edit is attempted), or <see langword="null"/>.</summary>
    public string? ViewOnlyReason => CanEdit
        ? null
        : _engine.Capabilities.Reason is { Length: > 0 } reason
            ? $"This 3D document is view only: {reason.TrimEnd('.')}."
            : Session is Scene3DSession { ViewOnlyReason: { Length: > 0 } sessionReason }
                ? $"This 3D document is view only: {sessionReason.TrimEnd('.')}."
                : "This 3D document is view only.";

    /// <summary>Gets or sets a value indicating whether the pivot handle is shown and draggable (Adjust Pivot).</summary>
    public bool IsAdjustingPivot
    {
        get => _adjustingPivot;
        set
        {
            if (SetProperty(ref _adjustingPivot, value))
            {
                Invalidate();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether scale edits keep the proportions (Inspector › Object; axis handles too).</summary>
    public bool ConstrainProportions
    {
        get => _constrainProportions;
        set => SetProperty(ref _constrainProportions, value);
    }

    /// <summary>Gets the prim the gizmo and the Object tab act on: the last selected transformable prim, or <see langword="null"/>.</summary>
    public string? PrimaryTransformTarget
    {
        get
        {
            var targets = TransformTargets;
            return targets.Count == 0 ? null : targets[^1];
        }
    }

    /// <summary>Gets the selected transformable prims, without prims whose ancestor is also selected (in selection order).</summary>
    public IReadOnlyList<string> TransformTargets
    {
        get
        {
            var snapshot = Snapshot;
            var candidates = Selection.Where(p => IsTransformable(snapshot, p)).ToList();
            return candidates.Where(p => !candidates.Any(o => o != p && ScenePath.IsDescendantOf(p, o))).ToList();
        }
    }

    /// <summary>Returns whether a prim can be moved by the gizmo (an xformable prim of the scene, not a material or subset).</summary>
    /// <param name="snapshot">The snapshot.</param>
    /// <param name="path">The prim path.</param>
    /// <returns>Whether it is transformable.</returns>
    public static bool IsTransformable(SceneSnapshot snapshot, string path)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return path != ScenePath.Root
            && snapshot.FindPrim(path) is { IsInstanceProxy: false } prim
            && !s_untransformableTypes.Contains(prim.TypeName)
            && snapshot.FindMaterial(path) is null;
    }

    /// <summary>Returns the parent's world matrix of a prim at the current time.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>The matrix (identity under the pseudo-root).</returns>
    public Matrix4x4 ParentWorldOf(string primPath)
        => ScenePath.GetParent(primPath) is { } parent && parent != ScenePath.Root ? WorldOf(parent) : Matrix4x4.Identity;

    /// <summary>Reads a prim's local transform as TRS + pivot (falls back to decomposing the matrices without a pivot).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>The local transform.</returns>
    public async Task<TransformTrs> GetLocalTransformAsync(string primPath)
    {
        if (Session is { } session)
        {
            try
            {
                return await session.GetTransformAsync(primPath).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Reading the transform of {Path} failed; decomposing the world matrix.", primPath);
            }
        }

        var parent = ParentWorldOf(primPath);
        var local = Matrix4x4.Invert(parent, out var inverse) ? WorldOf(primPath) * inverse : WorldOf(primPath);
        return TransformTrs.FromMatrix(local);
    }

    /// <summary>Returns the world position of a prim's pivot for a local transform.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="local">The prim's local transform.</param>
    /// <returns>The world pivot.</returns>
    public Vector3 WorldPivotOf(string primPath, TransformTrs local) => local.WorldPivot(ParentWorldOf(primPath));

    /// <summary>Returns the cached local pivot of a prim (zero until the authored pivot has been read; the read is started here).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>The local pivot.</returns>
    public Vector3 CachedPivotOf(string primPath)
    {
        if (_pivots.TryGetValue(primPath, out var pivot))
        {
            return pivot;
        }

        if (_pivotLoads.Add(primPath))
        {
            _ = LoadPivotAsync(primPath);
        }

        return Vector3.Zero;
    }

    /// <summary>Records a prim's local pivot after a pivot edit (the gizmo follows at once).</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="pivot">The local pivot.</param>
    public void RememberPivot(string primPath, Vector3 pivot) => _pivots[primPath] = pivot;

    /// <summary>Reads a material channel: its value, or its texture connection when it is texture-bound.</summary>
    /// <param name="materialPath">The material path.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>The value.</returns>
    public async Task<MaterialInputValue> GetMaterialChannelAsync(string materialPath, MaterialChannel channel)
    {
        if (Session is { } session)
        {
            try
            {
                return await session.GetMaterialChannelAsync(materialPath, channel).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                _logger.LogDebug(ex, "Reading {Channel} of {Path} failed; using the snapshot.", channel, materialPath);
            }
        }

        var material = Snapshot.FindMaterial(materialPath) ?? throw new ArgumentException($"{materialPath} is not a material.", nameof(materialPath));
        if (material.GetTexture(channel) is { } texture)
        {
            return new MaterialTextureConnection(texture.Key, texture.AssetPath);
        }

        return MaterialValueOf(material, channel);
    }

    /// <summary>Returns the authored (untextured) value of a channel from the snapshot material.</summary>
    /// <param name="material">The material.</param>
    /// <param name="channel">The channel.</param>
    /// <returns>The value.</returns>
    public static MaterialInputValue MaterialValueOf(ScenePbrMaterial material, MaterialChannel channel)
        => MaterialInputValue.FromMaterial(material, channel);

    /// <summary>Applies an edit straight to the session as a live preview (not on the undo stack; commit or restore after).</summary>
    /// <param name="edit">The edit.</param>
    /// <returns>The applied edit (revert it to undo the preview).</returns>
    /// <exception cref="InvalidOperationException">The document is view-only.</exception>
    public async Task<Scene3DEdit> PreviewAsync(Scene3DEdit edit)
    {
        ArgumentNullException.ThrowIfNull(edit);
        if (!CanEdit)
        {
            throw new InvalidOperationException(ViewOnlyReason);
        }

        var applied = await Session.ApplyAsync(edit).ConfigureAwait(true);
        CheckForked();
        return applied;
    }

    /// <summary>Reverts an applied preview edit.</summary>
    /// <param name="applied">The edit <see cref="PreviewAsync"/> returned.</param>
    /// <returns>A task.</returns>
    public Task RevertPreviewAsync(Scene3DEdit applied) => Session.RevertAsync(applied);

    /// <summary>Runs several edits as one command (one undo step) on the document's undo stack.</summary>
    /// <param name="edits">The edits, applied in order.</param>
    /// <param name="description">The undo description, or <see langword="null"/> for the first edit's.</param>
    /// <param name="mergeKey">Successive commands with the same key merge within the merge window (Inspector scrubbing).</param>
    /// <returns>The command (its <see cref="Scene3DCommand.AppliedEdits"/> hold the engine-resolved edits).</returns>
    /// <exception cref="InvalidOperationException">The document is view-only.</exception>
    public async Task<Scene3DCommand> ExecuteAsync(IReadOnlyList<Scene3DEdit> edits, string? description, object? mergeKey = null)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (!CanEdit)
        {
            throw new InvalidOperationException(ViewOnlyReason);
        }

        var command = new Scene3DCommand(Session, edits, description, mergeKey);
        await Document.UndoStack.ExecuteAsync(command).ConfigureAwait(true);
        CheckForked();
        return command;
    }

    /// <summary>Resets the pivot of a prim to its origin (Reset Pivot) as one undoable edit.</summary>
    /// <param name="primPath">The prim path.</param>
    /// <returns>A task.</returns>
    public async Task ResetPivotAsync(string primPath)
    {
        var before = await GetLocalTransformAsync(primPath).ConfigureAwait(true);
        if (before.Pivot != Vector3.Zero)
        {
            await ExecuteAsync(new ResetPivotEdit(primPath, before)).ConfigureAwait(true);
        }
    }

    /// <summary>Duplicates the selected objects (one undo step) and selects the copies.</summary>
    /// <returns>A task.</returns>
    public async Task DuplicateSelectionAsync()
    {
        var targets = TransformTargets;
        if (targets.Count == 0)
        {
            return;
        }

        var command = await ExecuteAsync(targets.Select(t => (Scene3DEdit)new DuplicatePrimEdit(t)).ToArray(), "Duplicate").ConfigureAwait(true);
        var copies = command.AppliedEdits?.OfType<DuplicatePrimEdit>().Select(e => e.NewPath).OfType<string>().ToArray() ?? [];
        if (copies.Length > 0)
        {
            Select(copies);
        }
    }

    /// <summary>Returns a free sibling path for a copy of <paramref name="sourcePath"/> (<c>name_copy</c>, <c>name_copy2</c>, …).</summary>
    /// <param name="sourcePath">The prim to copy.</param>
    /// <param name="reserved">Paths already promised to other copies of the same gesture.</param>
    /// <returns>The new path.</returns>
    public string MakeCopyPath(string sourcePath, ICollection<string> reserved)
    {
        ArgumentNullException.ThrowIfNull(reserved);
        var parent = ScenePath.GetParent(sourcePath) ?? ScenePath.Root;
        var siblings = Snapshot.Prims.Where(p => p.ParentPath == parent).Select(p => p.Name)
            .Concat(reserved.Where(r => ScenePath.GetParent(r) == parent).Select(ScenePath.GetName));
        var path = ScenePath.Append(parent, ScenePath.MakeUniqueSiblingName(ScenePath.GetName(sourcePath), siblings));
        reserved.Add(path);
        return path;
    }

    private async Task LoadPivotAsync(string primPath)
    {
        try
        {
            var trs = await GetLocalTransformAsync(primPath).ConfigureAwait(true);
            var known = _pivots.TryGetValue(primPath, out var previous);
            _pivots[primPath] = trs.Pivot;
            if (trs.Pivot != (known ? previous : Vector3.Zero))
            {
                Invalidate();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Reading the pivot of {Path} failed.", primPath);
        }
        finally
        {
            _pivotLoads.Remove(primPath);
        }
    }

    private void ForgetPivots(SceneChange change)
    {
        if (change.Has(SceneChangeKind.Stage) || change.Has(SceneChangeKind.Topology) || (change.Has(SceneChangeKind.Transform) && change.ChangedPrims.Count == 0))
        {
            _pivots.Clear();
        }
        else if (change.Has(SceneChangeKind.Transform))
        {
            foreach (var path in change.ChangedPrims)
            {
                _pivots.Remove(path);
            }
        }
    }
}
