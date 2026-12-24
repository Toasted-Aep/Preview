using System.Globalization;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Scene3D.Import;

/// <summary>
/// The result of a managed importer (PLY, STL, glTF/GLB): a prim hierarchy of Xform nodes whose leaves (Mesh, Camera,
/// splat prims) carry identity local transforms, plus the render data. It becomes a <see cref="SceneSnapshot"/> directly
/// (view-only and before the first edit) and a native stage through the authoring helpers on x64 (fork, save, export).
/// </summary>
internal sealed class ImportedScene
{
    /// <summary>The prim type name used for Gaussian-splat clouds.</summary>
    public const string SplatTypeName = "ParticleField3DGaussianSplat";

    /// <summary>Initializes a new instance of the <see cref="ImportedScene"/> class.</summary>
    /// <param name="format">The source format.</param>
    /// <param name="upAxis">The up axis.</param>
    /// <param name="metersPerUnit">Metres per unit.</param>
    public ImportedScene(Format3D format, UpAxis upAxis, double metersPerUnit)
    {
        Format = format;
        UpAxis = upAxis;
        MetersPerUnit = metersPerUnit;
    }

    /// <summary>Gets the source format.</summary>
    public Format3D Format { get; }

    /// <summary>Gets the up axis.</summary>
    public UpAxis UpAxis { get; }

    /// <summary>Gets metres per unit.</summary>
    public double MetersPerUnit { get; }

    /// <summary>Gets or sets the start time code.</summary>
    public double StartTimeCode { get; set; }

    /// <summary>Gets or sets the end time code (greater than the start when animated).</summary>
    public double EndTimeCode { get; set; }

    /// <summary>Gets or sets the time codes per second.</summary>
    public double TimeCodesPerSecond { get; set; } = 24;

    /// <summary>Gets the nodes in parent-before-child order (the first one is the default prim).</summary>
    public List<ImportedNode> Nodes { get; } = [];

    /// <summary>Gets the meshes (their prim paths are Mesh nodes).</summary>
    public List<SceneMesh> Meshes { get; } = [];

    /// <summary>Gets the materials.</summary>
    public List<ScenePbrMaterial> Materials { get; } = [];

    /// <summary>Gets the cameras (their paths are Camera nodes).</summary>
    public List<SceneCamera> Cameras { get; } = [];

    /// <summary>Gets the splat clouds (their paths are splat nodes).</summary>
    public List<SceneSplatCloud> SplatClouds { get; } = [];

    /// <summary>Gets the warnings.</summary>
    public List<string> Warnings { get; } = [];

    /// <summary>Gets the default prim path.</summary>
    public string? DefaultPrimPath => Nodes.Count > 0 ? Nodes[0].Path : null;

    /// <summary>Gets or sets a value indicating whether the scene holds real 3D Gaussian splats (not a plain point cloud).</summary>
    public bool HasGaussianSplats { get; set; }

    /// <summary>Adds a node, making its name unique among its siblings.</summary>
    /// <param name="parentPath">The parent path ("/" for a root prim).</param>
    /// <param name="name">The preferred name (sanitized).</param>
    /// <param name="typeName">The USD type name.</param>
    /// <param name="local">The local matrix.</param>
    /// <param name="animation">Sampled animation, or <see langword="null"/>.</param>
    /// <returns>The node.</returns>
    public ImportedNode AddNode(string parentPath, string? name, string typeName, Matrix4x4 local, NodeAnimation? animation = null)
    {
        var baseName = SanitizeName(name, typeName);
        var siblings = _children.TryGetValue(parentPath, out var list) ? list : _children[parentPath] = new HashSet<string>(StringComparer.Ordinal);
        var unique = baseName;
        for (var n = 1; siblings.Contains(unique); n++)
        {
            unique = baseName + "_" + n.ToString(CultureInfo.InvariantCulture);
        }

        siblings.Add(unique);
        var node = new ImportedNode(ScenePath.Append(parentPath, unique), typeName, local, animation);
        Nodes.Add(node);
        return node;
    }

    /// <summary>Returns a unique material path under <c>&lt;root&gt;/Looks</c>.</summary>
    /// <param name="name">The preferred name.</param>
    /// <returns>The path.</returns>
    public string AllocateMaterialPath(string? name)
    {
        var root = DefaultPrimPath ?? throw new InvalidOperationException("Add the root node first.");
        _looks ??= AddNode(root, "Looks", "Scope", Matrix4x4.Identity);
        return AddNode(_looks.Path, name ?? "Material", "Material", Matrix4x4.Identity).Path;
    }

    /// <summary>Turns arbitrary text into an ASCII USD identifier.</summary>
    /// <param name="name">The text.</param>
    /// <param name="fallback">The name used when nothing usable remains.</param>
    /// <returns>The identifier.</returns>
    public static string SanitizeName(string? name, string fallback)
    {
        var builder = new StringBuilder();
        foreach (var c in name ?? string.Empty)
        {
            if (builder.Length >= 64)
            {
                break;
            }

            builder.Append(c is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '_' ? c : '_');
        }

        if (builder.Length == 0 || builder.ToString().Trim('_').Length == 0)
        {
            builder.Clear().Append(SanitizeFallback(fallback));
        }

        if (char.IsAsciiDigit(builder[0]))
        {
            builder.Insert(0, '_');
        }

        return builder.ToString();
    }

    private static string SanitizeFallback(string fallback)
    {
        var builder = new StringBuilder();
        foreach (var c in fallback)
        {
            if (char.IsAsciiLetterOrDigit(c) || c == '_')
            {
                builder.Append(c);
            }
        }

        return builder.Length == 0 ? "Prim" : builder.ToString();
    }

    private readonly Dictionary<string, HashSet<string>> _children = new(StringComparer.Ordinal);
    private ImportedNode? _looks;
}

/// <summary>One prim of an imported scene.</summary>
/// <param name="Path">The prim path.</param>
/// <param name="TypeName">The USD type name (Xform, Mesh, Camera, Scope, Material, ParticleField3DGaussianSplat).</param>
/// <param name="Local">The local matrix at rest.</param>
/// <param name="Animation">Sampled local matrices, or <see langword="null"/>.</param>
internal sealed record ImportedNode(string Path, string TypeName, Matrix4x4 Local, NodeAnimation? Animation = null);

/// <summary>Local matrices sampled at increasing time codes (glTF TRS animation, M4-DESIGN §4).</summary>
internal sealed class NodeAnimation
{
    /// <summary>Initializes a new instance of the <see cref="NodeAnimation"/> class.</summary>
    /// <param name="timeCodes">Increasing time codes.</param>
    /// <param name="locals">The local matrix per time code.</param>
    public NodeAnimation(double[] timeCodes, Matrix4x4[] locals)
    {
        if (timeCodes.Length == 0 || timeCodes.Length != locals.Length)
        {
            throw new ArgumentException("An animation needs one matrix per time code.", nameof(locals));
        }

        TimeCodes = timeCodes;
        Locals = locals;
    }

    /// <summary>Gets the time codes.</summary>
    public double[] TimeCodes { get; }

    /// <summary>Gets the local matrices.</summary>
    public Matrix4x4[] Locals { get; }

    /// <summary>Evaluates the local matrix (held before the first and after the last sample, linear in between).</summary>
    /// <param name="timeCode">The time code.</param>
    /// <returns>The matrix.</returns>
    public Matrix4x4 Evaluate(double timeCode)
    {
        if (double.IsNaN(timeCode) || timeCode <= TimeCodes[0])
        {
            return Locals[0];
        }

        if (timeCode >= TimeCodes[^1])
        {
            return Locals[^1];
        }

        var i = Array.BinarySearch(TimeCodes, timeCode);
        if (i >= 0)
        {
            return Locals[i];
        }

        i = ~i;
        var t0 = TimeCodes[i - 1];
        var t1 = TimeCodes[i];
        var f = (float)((timeCode - t0) / (t1 - t0));
        return Matrix4x4.Lerp(Locals[i - 1], Locals[i], f);
    }
}

/// <summary>
/// World transforms of an imported scene: static nodes are pre-composed; animated nodes (and their descendants) are
/// evaluated at the requested time code. Thread-safe (immutable).
/// </summary>
internal sealed class ImportedSceneTransforms : ISceneTransforms
{
    private readonly Dictionary<string, ImportedNode> _nodes;
    private readonly Dictionary<string, Matrix4x4> _static;
    private readonly HashSet<string> _varying;

    /// <summary>Initializes a new instance of the <see cref="ImportedSceneTransforms"/> class.</summary>
    /// <param name="nodes">The nodes (parents before children).</param>
    public ImportedSceneTransforms(IReadOnlyList<ImportedNode> nodes)
    {
        _nodes = new Dictionary<string, ImportedNode>(nodes.Count, StringComparer.Ordinal);
        _static = new Dictionary<string, Matrix4x4>(nodes.Count, StringComparer.Ordinal);
        _varying = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            _nodes[node.Path] = node;
            var parent = ScenePath.GetParent(node.Path);
            var parentVarying = parent is not null && _varying.Contains(parent);
            if (node.Animation is not null || parentVarying)
            {
                _varying.Add(node.Path);
            }
            else
            {
                var parentWorld = parent is not null && _static.TryGetValue(parent, out var p) ? p : Matrix4x4.Identity;
                _static[node.Path] = node.Local * parentWorld;
            }
        }
    }

    /// <inheritdoc />
    public IReadOnlyCollection<string> TimeVaryingPaths => _varying;

    /// <inheritdoc />
    public Matrix4x4 GetWorld(string primPath, double timeCode)
    {
        if (_static.TryGetValue(primPath, out var world))
        {
            return world;
        }

        if (!_nodes.TryGetValue(primPath, out var node))
        {
            return Matrix4x4.Identity;
        }

        var local = node.Animation?.Evaluate(timeCode) ?? node.Local;
        var parent = ScenePath.GetParent(primPath);
        return parent is null || parent == ScenePath.Root ? local : local * GetWorld(parent, timeCode);
    }

    /// <inheritdoc />
    public bool IsTimeVarying(string primPath) => _varying.Contains(primPath);
}
