using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>How a 3D document may be edited (M4-DESIGN §1 edit policy).</summary>
public enum Scene3DEditMode
{
    /// <summary>Edits change the opened file (single-layer usd/usda/usdc/usdz; USDZ is re-packaged on save).</summary>
    EditInPlace,

    /// <summary>The first edit forks an in-memory copy (multi-layer stages and imports); Save becomes Save As.</summary>
    ForkOnFirstEdit,

    /// <summary>No edits (no native engine, e.g. ARM64).</summary>
    ViewOnly,
}

/// <summary>Pure rules for editing and saving 3D documents (M4-DESIGN §1).</summary>
public static class Scene3DEditPolicy
{
    /// <summary>The subtitle of a forked document.</summary>
    public const string ForkedSubtitle = "Edited copy";

    /// <summary>The subtitle of a view-only document.</summary>
    public const string ViewOnlySubtitle = "View only";

    /// <summary>The notice shown on the first edit of a fork-on-edit document.</summary>
    public const string ForkNotice = "Editing a copy — Save will ask where to save it.";

    /// <summary>The warning shown when PLY Gaussian splats are converted to USD.</summary>
    public const string NonStandardSplatConversionWarning =
        "Gaussian splats have no standard USD representation; they are written with Preview Clone's points convention and other apps may not show them as splats.";

    /// <summary>Decides how a document may be edited.</summary>
    /// <param name="sourceFormat">The source format.</param>
    /// <param name="isMultiLayer">Whether the stage composes several layers.</param>
    /// <param name="nativeAvailable">Whether the native engine is available.</param>
    /// <returns>The edit mode.</returns>
    public static Scene3DEditMode Decide(Format3D sourceFormat, bool isMultiLayer, bool nativeAvailable)
    {
        if (!Enum.IsDefined(sourceFormat))
        {
            throw new ArgumentOutOfRangeException(nameof(sourceFormat));
        }

        if (!nativeAvailable)
        {
            return Scene3DEditMode.ViewOnly;
        }

        return IsUsd(sourceFormat) && !isMultiLayer ? Scene3DEditMode.EditInPlace : Scene3DEditMode.ForkOnFirstEdit;
    }

    /// <summary>Returns whether a format is OpenUSD (usd, usda, usdc, usdz).</summary>
    /// <param name="format">The format.</param>
    /// <returns>Whether it is USD.</returns>
    public static bool IsUsd(Format3D format) => format is Format3D.Usd or Format3D.Usda or Format3D.Usdc or Format3D.Usdz;

    /// <summary>Returns the persistence mode of a 3D document.</summary>
    /// <param name="mode">The edit mode.</param>
    /// <param name="isForked">Whether the document has forked.</param>
    /// <param name="defaultSaveBehavior">The user's default save behaviour for in-place documents.</param>
    /// <returns>The persistence mode.</returns>
    public static PersistenceMode GetPersistenceMode(Scene3DEditMode mode, bool isForked, PersistenceMode defaultSaveBehavior = PersistenceMode.ExplicitSave) => mode switch
    {
        Scene3DEditMode.ViewOnly => PersistenceMode.ReadOnly,
        Scene3DEditMode.ForkOnFirstEdit when isForked => PersistenceMode.CopyOnEditForked,
        _ => defaultSaveBehavior is PersistenceMode.AutoSaveWithLocalSnapshots && mode == Scene3DEditMode.EditInPlace
            ? PersistenceMode.AutoSaveWithLocalSnapshots
            : PersistenceMode.ExplicitSave,
    };

    /// <summary>Returns whether Save must ask for a location (a forked document).</summary>
    /// <param name="mode">The edit mode.</param>
    /// <param name="isForked">Whether the document has forked.</param>
    /// <returns>Whether Save becomes Save As.</returns>
    public static bool SaveRequiresSaveAs(Scene3DEditMode mode, bool isForked) => mode == Scene3DEditMode.ForkOnFirstEdit && isForked;

    /// <summary>
    /// Returns the default extension (with the dot) offered by Save As for a forked document: <c>.usdz</c> for imports, the
    /// original USD extension for multi-layer stages.
    /// </summary>
    /// <param name="sourceFormat">The source format.</param>
    /// <returns>The extension.</returns>
    public static string DefaultSaveAsExtension(Format3D sourceFormat) => sourceFormat switch
    {
        Format3D.Usd => ".usd",
        Format3D.Usda => ".usda",
        Format3D.Usdc => ".usdc",
        _ => ".usdz",
    };

    /// <summary>Returns whether exporting to USD must show <see cref="NonStandardSplatConversionWarning"/>.</summary>
    /// <param name="sourceFormat">The source format.</param>
    /// <param name="hasGaussianSplats">Whether the scene has splats.</param>
    /// <returns>Whether to warn.</returns>
    public static bool RequiresNonStandardConversionWarning(Format3D sourceFormat, bool hasGaussianSplats)
        => sourceFormat == Format3D.Ply && hasGaussianSplats;

    /// <summary>Returns the status subtitle of a document ("View only", "Edited copy" or <see langword="null"/>).</summary>
    /// <param name="mode">The edit mode.</param>
    /// <param name="isForked">Whether the document has forked.</param>
    /// <returns>The subtitle.</returns>
    public static string? GetSubtitle(Scene3DEditMode mode, bool isForked)
        => mode == Scene3DEditMode.ViewOnly ? ViewOnlySubtitle : isForked ? ForkedSubtitle : null;

    /// <summary>
    /// Maps a file extension (with or without the dot, any case) to a 3D format; <c>.glb</c> maps to
    /// <see cref="Format3D.Gltf"/>.
    /// </summary>
    /// <param name="extension">The extension.</param>
    /// <returns>The format, or <see langword="null"/> when it is not a 3D extension.</returns>
    public static Format3D? FormatFromExtension(string? extension)
    {
        if (string.IsNullOrWhiteSpace(extension))
        {
            return null;
        }

        return extension.TrimStart('.').ToLowerInvariant() switch
        {
            "usd" => Format3D.Usd,
            "usda" => Format3D.Usda,
            "usdc" => Format3D.Usdc,
            "usdz" => Format3D.Usdz,
            "ply" => Format3D.Ply,
            "stl" => Format3D.Stl,
            "vdb" => Format3D.Vdb,
            "gltf" or "glb" => Format3D.Gltf,
            _ => null,
        };
    }
}
