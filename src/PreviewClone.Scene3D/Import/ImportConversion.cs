using System.Globalization;
using System.Numerics;
using System.Text;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D.Import;

/// <summary>Turns an <see cref="ImportedScene"/> into a snapshot (managed) or a native stage (x64, fork/save/export).</summary>
internal static class ImportConversion
{
    /// <summary>Builds the snapshot of an imported scene.</summary>
    /// <param name="scene">The scene.</param>
    /// <param name="revision">The snapshot revision.</param>
    /// <returns>The snapshot.</returns>
    public static SceneSnapshot ToSnapshot(ImportedScene scene, long revision)
    {
        var childCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in scene.Nodes)
        {
            var parent = ScenePath.GetParent(node.Path) ?? ScenePath.Root;
            childCounts[parent] = childCounts.GetValueOrDefault(parent) + 1;
        }

        var meshesByPath = scene.Meshes.ToDictionary(static m => m.PrimPath, StringComparer.Ordinal);
        var cloudsByPath = scene.SplatClouds.ToDictionary(static c => c.PrimPath, StringComparer.Ordinal);
        var prims = new List<ScenePrimInfo>(scene.Nodes.Count);
        foreach (var node in scene.Nodes)
        {
            BoundingBox3D? bounds = null;
            string? material = null;
            if (meshesByPath.TryGetValue(node.Path, out var mesh))
            {
                bounds = mesh.Bounds.IsFinite ? mesh.Bounds : null;
                material = mesh.Parts.Count > 0 ? mesh.Parts[0].MaterialPath : null;
            }
            else if (cloudsByPath.TryGetValue(node.Path, out var cloud) && cloud.Bounds.IsFinite)
            {
                bounds = cloud.Bounds;
            }

            prims.Add(new ScenePrimInfo(
                node.Path,
                node.TypeName,
                node == scene.Nodes[0] ? "component" : string.Empty,
                childCounts.GetValueOrDefault(node.Path),
                PrimVisibility.Inherited,
                isActive: true,
                isInstanceProxy: false,
                isFileReferenceRoot: false,
                material,
                bounds));
        }

        var stage = new SceneStageInfo(
            scene.UpAxis,
            scene.MetersPerUnit,
            scene.StartTimeCode,
            Math.Max(scene.EndTimeCode, scene.StartTimeCode),
            scene.TimeCodesPerSecond,
            scene.DefaultPrimPath,
            isMultiLayer: false,
            layerCount: 1,
            scene.Format,
            [.. scene.Warnings]);
        return new SceneSnapshot(stage, prims, scene.Meshes, scene.Materials, scene.Cameras, [], scene.SplatClouds, [], new ImportedSceneTransforms(scene.Nodes), revision);
    }

    /// <summary>Returns properties of an imported prim (Inspector "More").</summary>
    /// <param name="scene">The scene.</param>
    /// <param name="primPath">The prim.</param>
    /// <param name="timeCode">The time code.</param>
    /// <returns>The properties.</returns>
    public static List<ScenePrimProperty> GetProperties(ImportedScene scene, string primPath, double timeCode)
    {
        var result = new List<ScenePrimProperty>();
        var node = scene.Nodes.FirstOrDefault(n => n.Path == primPath);
        if (node is null)
        {
            return result;
        }

        if (node.TypeName == "Xform")
        {
            result.Add(new ScenePrimProperty("xformOp:transform", "matrix4d", FormatMatrix(node.Animation?.Evaluate(timeCode) ?? node.Local), node.Animation is not null, false));
        }

        if (scene.Meshes.FirstOrDefault(m => m.PrimPath == primPath) is { } mesh)
        {
            result.Add(new ScenePrimProperty("points", "point3f[]", $"{mesh.Positions.Length} points", false, false));
            result.Add(new ScenePrimProperty("faceVertexIndices", "int[]", $"{mesh.Indices.Length} indices ({mesh.TriangleCount} triangles)", false, false));
            result.Add(new ScenePrimProperty("doubleSided", "bool", mesh.DoubleSided ? "true" : "false", false, false));
        }

        if (scene.SplatClouds.FirstOrDefault(c => c.PrimPath == primPath) is { } cloud)
        {
            result.Add(new ScenePrimProperty("positions", "point3f[]", $"{cloud.Count} splats", false, false));
            result.Add(new ScenePrimProperty("shDegree", "int", cloud.ShDegree.ToString(CultureInfo.InvariantCulture), false, false));
        }

        if (scene.Cameras.FirstOrDefault(c => c.Path == primPath) is { } camera)
        {
            result.Add(new ScenePrimProperty("focalLength", "float", F(camera.FocalLengthMm), false, false));
            result.Add(new ScenePrimProperty("verticalAperture", "float", F(camera.VerticalApertureMm), false, false));
            result.Add(new ScenePrimProperty("clippingRange", "float2", $"({F(camera.ClippingNear)}, {F(camera.ClippingFar)})", false, false));
        }

        if (scene.Materials.FirstOrDefault(m => m.Path == primPath) is { } material)
        {
            result.Add(new ScenePrimProperty("inputs:diffuseColor", "color3f", $"({F(material.BaseColor.X)}, {F(material.BaseColor.Y)}, {F(material.BaseColor.Z)})", false, false));
            result.Add(new ScenePrimProperty("inputs:metallic", "float", F(material.Metallic), false, false));
            result.Add(new ScenePrimProperty("inputs:roughness", "float", F(material.Roughness), false, false));
            result.Add(new ScenePrimProperty("inputs:opacity", "float", F(material.Opacity), false, false));
        }

        return result;
    }

    /// <summary>
    /// Builds a native stage from an imported scene (worker thread): the Xform hierarchy (with time-sampled matrices) is
    /// written as a USDA layer in <paramref name="folder"/> and opened, textures are written next to it, then materials,
    /// meshes, splats and cameras are authored through the <c>pv3d_author_*</c> helpers.
    /// </summary>
    /// <param name="scene">The scene.</param>
    /// <param name="folder">An empty working folder that lives as long as the stage.</param>
    /// <returns>The stage.</returns>
    public static NativeStage ToStage(ImportedScene scene, string folder)
    {
        Directory.CreateDirectory(folder);
        var layer = Path.Combine(folder, "import.usda");
        File.WriteAllText(layer, BuildSkeletonUsda(scene), new UTF8Encoding(false));
        var stage = NativeStage.Open(layer);
        try
        {
            var textureFiles = WriteTextures(scene, Path.Combine(folder, "textures"));
            foreach (var material in scene.Materials)
            {
                stage.AuthorMaterial(material, texture => textureFiles.GetValueOrDefault(texture));
            }

            foreach (var mesh in scene.Meshes)
            {
                stage.AuthorMesh(mesh.PrimPath, mesh, null);
                if (mesh.Parts.Count == 1)
                {
                    if (mesh.Parts[0].MaterialPath is { } materialPath)
                    {
                        stage.BindMaterial(mesh.PrimPath, materialPath);
                    }
                }
                else if (mesh.Parts.Count > 1)
                {
                    AuthorParts(stage, mesh);
                }
            }

            foreach (var cloud in scene.SplatClouds)
            {
                stage.AuthorSplats(cloud.PrimPath, cloud);
            }

            var transforms = new ImportedSceneTransforms(scene.Nodes);
            foreach (var camera in scene.Cameras)
            {
                stage.AuthorCamera(camera, transforms.GetWorld(camera.Path, scene.StartTimeCode));
            }

            return stage;
        }
        catch
        {
            stage.Dispose();
            throw;
        }
    }

    /// <summary>Writes the USDA layer holding the stage metadata and the Xform/Scope hierarchy of an import.</summary>
    /// <param name="scene">The scene.</param>
    /// <returns>The USDA text.</returns>
    public static string BuildSkeletonUsda(ImportedScene scene)
    {
        var text = new StringBuilder();
        text.Append("#usda 1.0\n(\n");
        if (scene.DefaultPrimPath is { } defaultPrim)
        {
            text.Append("    defaultPrim = \"").Append(ScenePath.GetName(defaultPrim)).Append("\"\n");
        }

        text.Append("    upAxis = \"").Append(scene.UpAxis == UpAxis.Z ? "Z" : "Y").Append("\"\n");
        text.Append("    metersPerUnit = ").Append(F(scene.MetersPerUnit)).Append('\n');
        if (scene.EndTimeCode > scene.StartTimeCode)
        {
            text.Append("    startTimeCode = ").Append(F(scene.StartTimeCode)).Append('\n');
            text.Append("    endTimeCode = ").Append(F(scene.EndTimeCode)).Append('\n');
            text.Append("    timeCodesPerSecond = ").Append(F(scene.TimeCodesPerSecond)).Append('\n');
        }

        text.Append(")\n\n");
        var children = scene.Nodes
            .Where(static n => n.TypeName is "Xform" or "Scope")
            .GroupBy(static n => ScenePath.GetParent(n.Path) ?? ScenePath.Root, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.ToList(), StringComparer.Ordinal);
        WriteChildren(text, children, ScenePath.Root, 0);
        return text.ToString();
    }

    private static void WriteChildren(StringBuilder text, Dictionary<string, List<ImportedNode>> children, string parent, int depth)
    {
        if (!children.TryGetValue(parent, out var list))
        {
            return;
        }

        var indent = new string(' ', depth * 4);
        foreach (var node in list)
        {
            text.Append(indent).Append("def ").Append(node.TypeName).Append(" \"").Append(ScenePath.GetName(node.Path)).Append("\"\n");
            text.Append(indent).Append("{\n");
            if (node.TypeName == "Xform" && (node.Animation is not null || !node.Local.IsIdentity))
            {
                if (node.Animation is { } animation)
                {
                    text.Append(indent).Append("    matrix4d xformOp:transform.timeSamples = {\n");
                    for (var i = 0; i < animation.TimeCodes.Length; i++)
                    {
                        text.Append(indent).Append("        ").Append(F(animation.TimeCodes[i])).Append(": ").Append(FormatMatrix(animation.Locals[i])).Append(",\n");
                    }

                    text.Append(indent).Append("    }\n");
                }
                else
                {
                    text.Append(indent).Append("    matrix4d xformOp:transform = ").Append(FormatMatrix(node.Local)).Append('\n');
                }

                text.Append(indent).Append("    uniform token[] xformOpOrder = [\"xformOp:transform\"]\n");
            }

            WriteChildren(text, children, node.Path, depth + 1);
            text.Append(indent).Append("}\n");
        }
    }

    private static Dictionary<SceneTexture, string> WriteTextures(ImportedScene scene, string folder)
    {
        var files = new Dictionary<SceneTexture, string>(ReferenceEqualityComparer.Instance);
        var byContent = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var material in scene.Materials)
        {
            foreach (var texture in new[] { material.BaseColorTexture, material.EmissiveTexture, material.MetallicRoughnessTexture, material.NormalTexture, material.OcclusionTexture, material.OpacityTexture, material.SpecularTexture })
            {
                if (texture is null || files.ContainsKey(texture))
                {
                    continue;
                }

                var bytes = texture.LoadBytes();
                if (bytes.IsEmpty)
                {
                    continue;
                }

                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes.Span));
                if (!byContent.TryGetValue(hash, out var path))
                {
                    Directory.CreateDirectory(folder);
                    var extension = Path.GetExtension(texture.AssetPath);
                    if (string.IsNullOrEmpty(extension) || extension.Length > 6)
                    {
                        extension = ".png";
                    }

                    path = Path.Combine(folder, $"texture{index++}{extension}").Replace('\\', '/');
                    File.WriteAllBytes(path, bytes.ToArray());
                    byContent[hash] = path;
                }

                files[texture] = path;
            }
        }

        return files;
    }

    private static void AuthorParts(NativeStage stage, SceneMesh mesh)
    {
        var names = new List<string>();
        var starts = new List<uint> { 0 };
        var faces = new List<uint>();
        for (var i = 0; i < mesh.Parts.Count; i++)
        {
            var part = mesh.Parts[i];
            names.Add($"Part_{i}");
            for (var f = part.StartIndex / 3; f < (part.StartIndex + part.IndexCount) / 3; f++)
            {
                faces.Add((uint)f);
            }

            starts.Add((uint)faces.Count);
        }

        stage.AuthorSubsets(mesh.PrimPath, names, [.. starts], [.. faces]);
        for (var i = 0; i < mesh.Parts.Count; i++)
        {
            if (mesh.Parts[i].MaterialPath is { } materialPath)
            {
                stage.BindMaterial(ScenePath.Append(mesh.PrimPath, names[i]), materialPath);
            }
        }
    }

    private static string FormatMatrix(Matrix4x4 m)
        => string.Create(
            CultureInfo.InvariantCulture,
            $"(({F(m.M11)}, {F(m.M12)}, {F(m.M13)}, {F(m.M14)}), ({F(m.M21)}, {F(m.M22)}, {F(m.M23)}, {F(m.M24)}), ({F(m.M31)}, {F(m.M32)}, {F(m.M33)}, {F(m.M34)}), ({F(m.M41)}, {F(m.M42)}, {F(m.M43)}, {F(m.M44)}))");

    private static string F(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    private static string F(float value) => value.ToString("R", CultureInfo.InvariantCulture);
}
