using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Scene3D;

/// <summary>Stage-level information of an opened scene (M4-DESIGN §1).</summary>
public sealed record SceneStageInfo
{
    /// <summary>Initializes the stage information.</summary>
    /// <param name="upAxis">The stage up axis.</param>
    /// <param name="metersPerUnit">Metres per stage unit (USD default 0.01).</param>
    /// <param name="startTimeCode">The first time code.</param>
    /// <param name="endTimeCode">The last time code (equal to the start for a static stage).</param>
    /// <param name="timeCodesPerSecond">Time codes per second (USD default 24).</param>
    /// <param name="defaultPrimPath">The default prim path, or <see langword="null"/>.</param>
    /// <param name="isMultiLayer">Whether the stage composes more than one layer (sublayers, references, payloads).</param>
    /// <param name="layerCount">The number of layers in the layer stack and referenced layers (at least 1).</param>
    /// <param name="sourceFormat">The source format.</param>
    /// <param name="warnings">Stage warnings (skipped external references, budgets), never <see langword="null"/>.</param>
    /// <exception cref="ArgumentException">A value is out of range or the time range is reversed.</exception>
    public SceneStageInfo(
        UpAxis upAxis,
        double metersPerUnit,
        double startTimeCode,
        double endTimeCode,
        double timeCodesPerSecond,
        string? defaultPrimPath,
        bool isMultiLayer,
        int layerCount,
        Format3D sourceFormat,
        IReadOnlyList<string>? warnings = null)
    {
        UpAxis = upAxis;
        MetersPerUnit = metersPerUnit;
        StartTimeCode = double.IsFinite(startTimeCode) ? startTimeCode : throw new ArgumentOutOfRangeException(nameof(startTimeCode));
        EndTimeCode = double.IsFinite(endTimeCode) && endTimeCode >= startTimeCode
            ? endTimeCode
            : throw new ArgumentOutOfRangeException(nameof(endTimeCode), endTimeCode, "The end time code must be finite and not before the start.");
        TimeCodesPerSecond = timeCodesPerSecond;
        DefaultPrimPath = defaultPrimPath is null ? null : ScenePath.Validate(defaultPrimPath, nameof(defaultPrimPath));
        IsMultiLayer = isMultiLayer;
        LayerCount = layerCount;
        SourceFormat = sourceFormat;
        Warnings = warnings ?? [];
    }

    /// <summary>Gets the stage up axis.</summary>
    public UpAxis UpAxis { get; init => field = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(value)); }

    /// <summary>Gets the metres per stage unit (positive, finite).</summary>
    public double MetersPerUnit
    {
        get;
        init => field = value > 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Metres per unit must be positive and finite.");
    }

    /// <summary>Gets the first time code.</summary>
    public double StartTimeCode { get; init; }

    /// <summary>Gets the last time code.</summary>
    public double EndTimeCode { get; init; }

    /// <summary>Gets the playback rate in time codes per second (positive, finite).</summary>
    public double TimeCodesPerSecond
    {
        get;
        init => field = value > 0 && double.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "Time codes per second must be positive and finite.");
    }

    /// <summary>Gets the default prim path, or <see langword="null"/>.</summary>
    public string? DefaultPrimPath { get; init; }

    /// <summary>Gets a value indicating whether the stage composes several layers (edits fork, M4-DESIGN §1 edit policy).</summary>
    public bool IsMultiLayer { get; init; }

    /// <summary>Gets the number of layers (at least 1).</summary>
    public int LayerCount { get; init => field = value >= 1 ? value : throw new ArgumentOutOfRangeException(nameof(value), value, "A stage has at least one layer."); }

    /// <summary>Gets the source format.</summary>
    public Format3D SourceFormat { get; init; }

    /// <summary>Gets the stage warnings.</summary>
    public IReadOnlyList<string> Warnings { get; init => field = value ?? []; }

    /// <summary>Gets a value indicating whether the stage has an animated time range (the scrubber is shown).</summary>
    public bool HasTimeRange => EndTimeCode > StartTimeCode;
}

/// <summary>The authored visibility of a prim (USD <c>visibility</c> token).</summary>
public enum PrimVisibility
{
    /// <summary>Visible unless an ancestor is invisible (<c>inherited</c>).</summary>
    Inherited,

    /// <summary>Invisible together with its descendants (<c>invisible</c>).</summary>
    Invisible,
}

/// <summary>One prim of the composed stage, as shown by the Object Hierarchy.</summary>
public sealed record ScenePrimInfo
{
    /// <summary>Initializes the prim information.</summary>
    /// <param name="path">The absolute prim path.</param>
    /// <param name="typeName">The schema type name (<c>Mesh</c>, <c>Xform</c>, <c>Camera</c>, …; empty for typeless prims).</param>
    /// <param name="kind">The model kind (<c>component</c>, <c>assembly</c>, <c>group</c>, …; empty when none).</param>
    /// <param name="childCount">The number of (composed, active-or-not) children.</param>
    /// <param name="visibility">The authored visibility.</param>
    /// <param name="isActive">Whether the prim is active.</param>
    /// <param name="isInstanceProxy">Whether the prim is an instance proxy (read-only).</param>
    /// <param name="isFileReferenceRoot">Whether the prim brings in an external file through a reference or payload (star).</param>
    /// <param name="materialBindingPath">The bound material path, or <see langword="null"/>.</param>
    /// <param name="localBounds">The local bounds, or <see langword="null"/> when unknown.</param>
    public ScenePrimInfo(
        string path,
        string typeName,
        string kind,
        int childCount,
        PrimVisibility visibility,
        bool isActive,
        bool isInstanceProxy,
        bool isFileReferenceRoot,
        string? materialBindingPath = null,
        BoundingBox3D? localBounds = null)
    {
        Path = ScenePath.Validate(path, nameof(path));
        TypeName = typeName ?? string.Empty;
        Kind = kind ?? string.Empty;
        ChildCount = childCount >= 0 ? childCount : throw new ArgumentOutOfRangeException(nameof(childCount));
        Visibility = visibility;
        IsActive = isActive;
        IsInstanceProxy = isInstanceProxy;
        IsFileReferenceRoot = isFileReferenceRoot;
        MaterialBindingPath = materialBindingPath is null ? null : ScenePath.Validate(materialBindingPath, nameof(materialBindingPath));
        LocalBounds = localBounds;
    }

    /// <summary>Gets the prim path.</summary>
    public string Path { get; }

    /// <summary>Gets the prim name (last path element).</summary>
    public string Name => ScenePath.GetName(Path);

    /// <summary>Gets the parent path (<c>/</c> for top-level prims).</summary>
    public string ParentPath => ScenePath.GetParent(Path)!;

    /// <summary>Gets the schema type name.</summary>
    public string TypeName { get; }

    /// <summary>Gets the model kind.</summary>
    public string Kind { get; }

    /// <summary>Gets the number of children.</summary>
    public int ChildCount { get; }

    /// <summary>Gets the authored visibility.</summary>
    public PrimVisibility Visibility { get; init; }

    /// <summary>Gets a value indicating whether the prim is active.</summary>
    public bool IsActive { get; }

    /// <summary>Gets a value indicating whether the prim is an instance proxy.</summary>
    public bool IsInstanceProxy { get; }

    /// <summary>Gets a value indicating whether the prim is a file reference root (Object Hierarchy star).</summary>
    public bool IsFileReferenceRoot { get; }

    /// <summary>
    /// Gets a value indicating whether the prim can be shown and hidden (UsdGeomImageable). Materials, shaders and other
    /// non-geometry prims cannot: the Object Hierarchy shows no eye toggle for them. Default <see langword="true"/>.
    /// </summary>
    public bool IsImageable { get; init; } = true;

    /// <summary>Gets the bound material path, or <see langword="null"/>.</summary>
    public string? MaterialBindingPath { get; }

    /// <summary>Gets the local bounds, or <see langword="null"/>.</summary>
    public BoundingBox3D? LocalBounds { get; }
}

/// <summary>One authored or composed attribute of a prim (Inspector "More" view).</summary>
/// <param name="Name">The attribute name (<c>xformOp:translate</c>).</param>
/// <param name="TypeName">The value type name (<c>double3</c>, <c>token</c>, …).</param>
/// <param name="ValueText">The value at the current time code, formatted invariantly (arrays may be abbreviated).</param>
/// <param name="IsTimeVarying">Whether the attribute has more than one time sample.</param>
/// <param name="IsCustom">Whether the attribute is custom (not defined by a schema).</param>
public sealed record ScenePrimProperty(string Name, string TypeName, string ValueText, bool IsTimeVarying, bool IsCustom);
