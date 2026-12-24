using System.Numerics;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>The USD file encodings for save and export.</summary>
public enum UsdFileFormat
{
    /// <summary><c>.usd</c> (binary crate unless <see cref="UsdExportOptions.AsciiForUsd"/>).</summary>
    Usd,

    /// <summary><c>.usda</c> (ASCII).</summary>
    Usda,

    /// <summary><c>.usdc</c> (binary crate).</summary>
    Usdc,

    /// <summary><c>.usdz</c> (zip package, 64-byte aligned).</summary>
    Usdz,
}

/// <summary>Options of Save As for a 3D document.</summary>
/// <param name="Format">The target encoding.</param>
/// <param name="Flatten">Whether the composed stage is flattened into one layer (always for imports).</param>
public sealed record UsdSaveOptions(UsdFileFormat Format, bool Flatten = false);

/// <summary>Options of USD export (Export dialog, M4-DESIGN §9).</summary>
/// <param name="Format">The target encoding.</param>
/// <param name="Flatten">Whether the composed stage is flattened into one layer.</param>
/// <param name="CompressTextures">Whether textures without alpha are re-encoded as JPEG q90, capped at 4096 px.</param>
/// <param name="CompressGeometry">Whether a binary crate is written with redundant authoring data stripped.</param>
/// <param name="AsciiForUsd">For <see cref="UsdFileFormat.Usd"/>: write ASCII instead of binary.</param>
/// <param name="UnpackToFolder">For <see cref="UsdFileFormat.Usdz"/>: also unpack the package into a folder next to it.</param>
public sealed record UsdExportOptions(
    UsdFileFormat Format,
    bool Flatten = true,
    bool CompressTextures = false,
    bool CompressGeometry = false,
    bool AsciiForUsd = false,
    bool UnpackToFolder = false);

/// <summary>
/// Thrown by <see cref="IScene3DSession.SaveAsync(CancellationToken)"/> when another program (a sync client, another editor)
/// changed or replaced the document's file since it was opened or last saved. Nothing was written: the caller offers Save As,
/// or saves again with <see cref="IScene3DSession.SaveAsync(bool, CancellationToken)"/> after the user chose to overwrite.
/// </summary>
public sealed class Scene3DSaveConflictException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="Scene3DSaveConflictException"/> class.</summary>
    /// <param name="path">The file.</param>
    /// <param name="innerException">The engine error, or <see langword="null"/>.</param>
    public Scene3DSaveConflictException(string path, Exception? innerException = null)
        : base($"\"{System.IO.Path.GetFileName(path)}\" was changed by another program since it was opened. Save your version under another name, or overwrite the changed file.", innerException)
    {
        Path = path;
    }

    /// <summary>Gets the file that changed.</summary>
    public string Path { get; }
}

/// <summary>
/// One open 3D document (M4-DESIGN §1): the current snapshot, lazy hierarchy queries, time, undoable edits with auto-fork,
/// and persistence. Native work runs on the engine's worker thread; members may be called from any thread and
/// <see cref="Changed"/> is raised on the worker thread.
/// </summary>
public interface IScene3DSession : IAsyncDisposable
{
    /// <summary>Gets the current snapshot (replaced on every change).</summary>
    SceneSnapshot Snapshot { get; }

    /// <summary>Raised after the snapshot changed (edit, undo, time change, fork).</summary>
    event EventHandler<SceneChange>? Changed;

    /// <summary>Gets the current time code.</summary>
    double TimeCode { get; }

    /// <summary>Gets how the document may be edited.</summary>
    Scene3DEditMode EditPolicy { get; }

    /// <summary>Gets a value indicating whether the document has forked into an in-memory copy.</summary>
    bool IsForked { get; }

    /// <summary>Gets the warnings of the stage and of later operations (skipped external references, budgets, conversions).</summary>
    IReadOnlyList<string> Warnings { get; }

    /// <summary>
    /// Gets the full paths of the files besides the document's own that the scene was read from when it was opened: layers
    /// and textures on disk, each once. Files the engine did not find or refused are not listed. The default implementation
    /// returns an empty list.
    /// </summary>
    IReadOnlyList<string> ExternalFiles => [];

    /// <summary>Returns the composed children of a prim (lazy Object Hierarchy expansion).</summary>
    /// <param name="primPath">The prim path (<see cref="ScenePath.Root"/> for top-level prims).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The children.</returns>
    Task<IReadOnlyList<ScenePrimInfo>> GetPrimChildrenAsync(string primPath, CancellationToken ct = default);

    /// <summary>Returns the attributes of a prim at the current time code (Inspector "More").</summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The properties.</returns>
    Task<IReadOnlyList<ScenePrimProperty>> GetPrimPropertiesAsync(string primPath, CancellationToken ct = default);

    /// <summary>Moves to a time code: time-varying transforms and skinned meshes are re-extracted.</summary>
    /// <param name="timeCode">The time code.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the snapshot reflects the time.</returns>
    Task SetTimeAsync(double timeCode, CancellationToken ct = default);

    /// <summary>
    /// Applies an edit (forking first when the policy says so) and returns it as applied, with engine-resolved values such
    /// as the path of a duplicate. Pass that applied edit to <see cref="RevertAsync"/>.
    /// </summary>
    /// <param name="edit">The edit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The applied edit.</returns>
    /// <exception cref="InvalidOperationException">The document is view-only.</exception>
    Task<Scene3DEdit> ApplyAsync(Scene3DEdit edit, CancellationToken ct = default);

    /// <summary>Reverts an edit previously returned by <see cref="ApplyAsync"/>.</summary>
    /// <param name="appliedEdit">The applied edit.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the edit is reverted.</returns>
    Task RevertAsync(Scene3DEdit appliedEdit, CancellationToken ct = default);

    /// <summary>Saves an in-place document (a USDZ is re-packaged atomically).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when saved.</returns>
    /// <exception cref="InvalidOperationException">The document is forked or view-only (use <see cref="SaveAsAsync"/>).</exception>
    /// <exception cref="Scene3DSaveConflictException">Another program changed the file; nothing was written.</exception>
    Task SaveAsync(CancellationToken ct = default);

    /// <summary>
    /// Saves an in-place document and, when the user agreed to it, replaces a file that another program changed meanwhile (the
    /// Version Store keeps that program's version). The default implementation ignores <paramref name="overwriteChangedFile"/>.
    /// </summary>
    /// <param name="overwriteChangedFile">Whether a changed file is overwritten instead of refused.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when saved.</returns>
    /// <exception cref="InvalidOperationException">The document is forked or view-only (use <see cref="SaveAsAsync"/>).</exception>
    /// <exception cref="Scene3DSaveConflictException">The file changed and <paramref name="overwriteChangedFile"/> is <see langword="false"/>.</exception>
    Task SaveAsync(bool overwriteChangedFile, CancellationToken ct = default) => SaveAsync(ct);

    /// <summary>Returns whether another program changed the document's file since it was opened or last saved.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Whether <see cref="SaveAsync(CancellationToken)"/> would refuse to write.</returns>
    Task<bool> HasFileChangedAsync(CancellationToken ct = default) => Task.FromResult(false);

    /// <summary>
    /// Gets a value indicating whether <see cref="ReloadFromDiskAsync"/> can read the document's file again: a single-file
    /// USD document that is edited in place (not forked, not an import, not view-only). The default implementation returns
    /// <see langword="false"/>.
    /// </summary>
    bool CanReloadFromDisk => false;

    /// <summary>
    /// Reads the document's file again and replaces the scene with it (a restored version, Revert To). Edits that are not in
    /// the file are discarded, and so are the engine's undo records: the caller clears the document's undo history. The time
    /// code is kept when the file's time range still contains it, the file-changed-by-another-program check starts again from
    /// the file as it is now, and <see cref="Changed"/> reports a change of every kind. The file is checked before the open
    /// scene is released, so a file that cannot be opened leaves the session as it was.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the snapshot reflects the file.</returns>
    /// <exception cref="NotSupportedException"><see cref="CanReloadFromDisk"/> is <see langword="false"/>.</exception>
    /// <exception cref="InvalidDataException">The file cannot be opened; the session is unchanged.</exception>
    Task ReloadFromDiskAsync(CancellationToken ct = default)
        => throw new NotSupportedException("This 3D document cannot be read again from its file.");

    /// <summary>Saves to a new file; the session then edits that file in place.</summary>
    /// <param name="path">The target path.</param>
    /// <param name="options">The options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when saved.</returns>
    Task SaveAsAsync(string path, UsdSaveOptions options, CancellationToken ct = default);

    /// <summary>Exports the current stage to a USD file without changing the session's file.</summary>
    /// <param name="path">The target path.</param>
    /// <param name="options">The options.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when exported.</returns>
    Task ExportUsdAsync(string path, UsdExportOptions options, CancellationToken ct = default);

    /// <summary>
    /// Reads a prim's local transform as common TRS + pivot (the Inspector Object tab and gizmo drags). The default
    /// implementation decomposes the snapshot's world matrices, so it reports no pivot and a canonical rotation; native
    /// sessions read the authored <c>xformOp</c> stack.
    /// </summary>
    /// <param name="primPath">The prim path.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The local transform at <see cref="TimeCode"/>.</returns>
    /// <exception cref="ArgumentException"><paramref name="primPath"/> is not a valid prim path.</exception>
    Task<TransformTrs> GetTransformAsync(string primPath, CancellationToken ct = default)
    {
        ScenePath.Validate(primPath, nameof(primPath));
        ct.ThrowIfCancellationRequested();
        var snapshot = Snapshot;
        var world = snapshot.Transforms.GetWorld(primPath, TimeCode);
        var parentPath = ScenePath.GetParent(primPath);
        var parent = parentPath is not null && parentPath != ScenePath.Root ? snapshot.Transforms.GetWorld(parentPath, TimeCode) : Matrix4x4.Identity;
        var local = Matrix4x4.Invert(parent, out var inverse) ? world * inverse : world;
        return Task.FromResult(TransformTrs.FromMatrix(local));
    }

    /// <summary>
    /// Reads one channel of a material: its authored value, or its texture connection when the channel is texture-bound
    /// (needed to build the undo value of Reset Value). The default implementation reads the snapshot material.
    /// </summary>
    /// <param name="materialPath">The material prim path.</param>
    /// <param name="channel">The channel.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The value or texture connection.</returns>
    /// <exception cref="ArgumentException"><paramref name="materialPath"/> is not a material of the snapshot.</exception>
    Task<MaterialInputValue> GetMaterialChannelAsync(string materialPath, MaterialChannel channel, CancellationToken ct = default)
    {
        ScenePath.Validate(materialPath, nameof(materialPath));
        ct.ThrowIfCancellationRequested();
        var material = Snapshot.FindMaterial(materialPath) ?? throw new ArgumentException($"{materialPath} is not a material.", nameof(materialPath));
        return Task.FromResult(material.GetTexture(channel) is { } texture
            ? new MaterialTextureConnection(texture.Key, texture.AssetPath)
            : MaterialInputValue.FromMaterial(material, channel));
    }
}
