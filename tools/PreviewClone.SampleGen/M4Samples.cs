using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D;

namespace PreviewClone.SampleGen;

/// <summary>
/// The Milestone 4 samples (M4-DESIGN §10), generated without downloads and verified by reopening each one through the
/// App's <see cref="Scene3DEngine"/>:
/// <list type="bullet">
/// <item><c>layered/m4-layered.usda</c>: a multi-layer set (sublayer + referenced prop with a <c>finish</c> variant set).</item>
/// <item><c>m4-animated.usda</c>: a 96-frame turntable (xform time samples) and a UsdSkel arm.</item>
/// <item><c>m4-textured.usdz</c>: a crate and a floor with PNG textures, packaged by the native engine.</item>
/// <item><c>m4-saturn-splats.ply</c>: about 200k synthetic 3D Gaussian splats (SH degree 3) forming Saturn and its rings.</item>
/// <item><c>m4-torus-knot.ply</c>, <c>m4-gear.stl</c>, <c>m4-robot.glb</c> and <c>m4-robot.gltf</c> (+ .bin, .png).</item>
/// <item><c>m4-smoke.vdb</c>: a 64³ smoke ball written through the native OpenVDB helper.</item>
/// <item><c>m4-immersive.usda</c>: a single-layer studio scene with a Standard and an Immersive camera.</item>
/// </list>
/// Lights use <c>inputs:normalize = 1</c>, so the intensity is the irradiance in every renderer (Storm included).
/// </summary>
internal static class M4Samples
{
    private const int SplatCount = 200_000;

    /// <summary>Writes and verifies every sample.</summary>
    /// <param name="output">The output folder (created).</param>
    /// <param name="codecs">The image codecs (textures).</param>
    /// <param name="nativeDirectory">The folder holding Preview3DEngine.dll.</param>
    /// <returns>The process exit code.</returns>
    public static async Task<int> RunAsync(string output, IImageCodecRegistry codecs, string nativeDirectory)
    {
        Directory.CreateDirectory(output);
        using var engine = new Scene3DEngine(new Scene3DEngineOptions { NativeDirectory = nativeDirectory }, null, null);
        if (!engine.Capabilities.NativeUsdAvailable)
        {
            Console.Error.WriteLine($"The native 3D engine is unavailable: {engine.Capabilities.Reason}");
            return 2;
        }

        var layered = Path.Combine(output, "layered");
        Directory.CreateDirectory(layered);
        await File.WriteAllTextAsync(Path.Combine(layered, "m4-prop.usda"), PropUsda());
        await File.WriteAllTextAsync(Path.Combine(layered, "m4-layered-lights.usda"), LayeredLightsUsda());
        await File.WriteAllTextAsync(Path.Combine(layered, "m4-layered.usda"), LayeredRootUsda());
        await File.WriteAllTextAsync(Path.Combine(output, "m4-animated.usda"), AnimatedUsda());
        await File.WriteAllTextAsync(Path.Combine(output, "m4-immersive.usda"), ImmersiveUsda());

        var textureSource = Path.Combine(output, "textured-src");
        Directory.CreateDirectory(Path.Combine(textureSource, "textures"));
        await WritePngAsync(codecs, Path.Combine(textureSource, "textures", "planks.png"), Planks(512));
        await WritePngAsync(codecs, Path.Combine(textureSource, "textures", "checker.png"), Checker(512, 8));
        await File.WriteAllTextAsync(Path.Combine(textureSource, "m4-textured.usda"), TexturedUsda());
        var usdz = Path.Combine(output, "m4-textured.usdz");
        File.Delete(usdz);
        await ExportAsync(engine, Path.Combine(textureSource, "m4-textured.usda"), usdz, new UsdExportOptions(UsdFileFormat.Usdz));
        Directory.Delete(textureSource, recursive: true);

        await File.WriteAllBytesAsync(Path.Combine(output, "m4-saturn-splats.ply"), SaturnSplatsPly(SplatCount));
        await File.WriteAllBytesAsync(Path.Combine(output, "m4-torus-knot.ply"), TorusKnotPly());
        await File.WriteAllBytesAsync(Path.Combine(output, "m4-gear.stl"), GearStl());
        var robotTexture = await PngBytesAsync(codecs, RobotPanels(256));
        await File.WriteAllBytesAsync(Path.Combine(output, "m4-robot.glb"), Robot.Glb(robotTexture));
        Robot.WriteGltf(output, "m4-robot", robotTexture);

        var (dims, density) = SmokeBall(64);
        await engine.WriteDenseVdbAsync(Path.Combine(output, "m4-smoke.vdb"), dims, density, 0.04, new Vector3(-1.28f, 0.1f, -1.28f));

        var failures = 0;
        foreach (var (file, check) in Checks())
        {
            var path = Path.Combine(output, file);
            try
            {
                var summary = await VerifyAsync(engine, path, check);
                Console.WriteLine($"OK   {file}: {summary}");
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                failures++;
                Console.Error.WriteLine($"FAIL {file}: {ex.Message}");
            }
        }

        Console.WriteLine(failures == 0 ? $"M4 samples written to {output}" : $"{failures} M4 sample(s) failed verification.");
        return failures == 0 ? 0 : 1;
    }

    private static IEnumerable<(string File, Func<SceneSnapshot, IScene3DSession, string?> Check)> Checks()
    {
        yield return ("layered/m4-layered.usda", (s, session) => s.StageInfo.IsMultiLayer && session.EditPolicy == Scene3DEditMode.ForkOnFirstEdit
            && s.Prims.Any(p => p.IsFileReferenceRoot) && s.Prims.Any(p => p is { Path: "/World/VaseBlue/Vase", MaterialBindingPath: "/World/VaseBlue/Looks/Blue" })
            && s.Prims.Any(p => p is { Path: "/World/VaseGold/Lid", MaterialBindingPath: "/World/VaseGold/Looks/Gold" })
                ? null : "expected a multi-layer stage (fork on edit) with a reference root and the Blue variant's material");
        yield return ("m4-animated.usda", (s, _) => s.StageInfo.EndTimeCode > s.StageInfo.StartTimeCode && s.Prims.Any(p => p.TypeName == "SkelRoot")
            && s.Transforms.IsTimeVarying("/World/Carousel/Box") && s.Transforms.IsTimeVarying("/World/Arm/Skin") ? null : "expected a time range, a SkelRoot and an animated carousel");
        yield return ("m4-textured.usdz", (s, _) => s.Materials.Count(m => (m.BoundChannels & MaterialChannels.Diffuse) != 0) >= 2
            ? null : "expected two texture-bound Diffuse channels");
        yield return ("m4-saturn-splats.ply", (s, _) => s.SplatClouds is [{ Count: SplatCount, ShDegree: 3 }] ? null : "expected 200k splats of SH degree 3");
        yield return ("m4-torus-knot.ply", (s, _) => s.Meshes is [{ Colors: not null }] ? null : "expected one vertex-coloured mesh");
        yield return ("m4-gear.stl", (s, _) => s.TriangleCount > 500 ? null : "expected a gear mesh");
        yield return ("m4-robot.glb", (s, _) => s.Meshes.Count >= 5 && s.Cameras.Count == 1 && s.Materials.Any(m => m.BaseColorTexture is not null)
            && s.Transforms.IsTimeVarying("/m4_robot/Robot/Body/Head") ? null : "expected the robot meshes, a camera, a textured material and an animated head");
        yield return ("m4-robot.gltf", (s, _) => s.Meshes.Count >= 5 && s.Materials.Any(m => m.BaseColorTexture is not null) ? null : "expected the robot with its external texture");
        yield return ("m4-smoke.vdb", (s, _) => s.Volumes is [{ Dimensions.VoxelCount: > 1000 }] ? null : "expected one volume");
        yield return ("m4-immersive.usda", (s, session) => s.Cameras.Any(c => c.Kind == CameraKind.Immersive) && s.Cameras.Any(c => c.Kind == CameraKind.Standard)
            && session.EditPolicy == Scene3DEditMode.EditInPlace ? null : "expected Standard + Immersive cameras on an in-place stage");
    }

    private static async Task<string> VerifyAsync(Scene3DEngine engine, string path, Func<SceneSnapshot, IScene3DSession, string?> check)
    {
        var document = await engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, CancellationToken.None);
        try
        {
            var session = engine.GetSession(document);
            var s = session.Snapshot;
            if (session.Warnings.Count > 0)
            {
                throw new InvalidDataException("warnings: " + string.Join(" | ", session.Warnings));
            }

            var summary = string.Create(CultureInfo.InvariantCulture,
                $"{s.Prims.Count} prims, {s.Meshes.Count} meshes, {s.TriangleCount} tris, {s.Materials.Count} materials, {s.Cameras.Count} cameras, " +
                $"{s.Lights.Count} lights, {s.SplatClouds.Sum(c => c.Count)} splats, {s.Volumes.Count} volumes, layers {s.StageInfo.LayerCount}, " +
                $"time {s.StageInfo.StartTimeCode}-{s.StageInfo.EndTimeCode}, policy {session.EditPolicy}");
            if (check(s, session) is { } problem)
            {
                var animated = s.Prims.Where(p => s.Transforms.IsTimeVarying(p.Path)).Select(p => p.Path);
                throw new InvalidDataException($"{problem} ({summary}; prims: {string.Join(", ", s.Prims.Take(30).Select(p => $"{p.Path}:{p.TypeName}"))}; animated: {string.Join(", ", animated)})");
            }

            return summary;
        }
        finally
        {
            await document.DisposeAsync();
        }
    }

    private static async Task ExportAsync(Scene3DEngine engine, string source, string target, UsdExportOptions options)
    {
        var document = await engine.OpenAsync(new FileDocumentSource(source), DocumentOpenOptions.Default, CancellationToken.None);
        try
        {
            await engine.GetSession(document).ExportUsdAsync(target, options);
        }
        finally
        {
            await document.DisposeAsync();
        }
    }

    // -----------------------------------------------------------------------------------------------------------------
    // USDA
    // -----------------------------------------------------------------------------------------------------------------

    private static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);

    private static string V3(Vector3 v) => $"({F(v.X)}, {F(v.Y)}, {F(v.Z)})";

    private static string Header(string defaultPrim, double start = double.NaN, double end = double.NaN, string? subLayers = null)
    {
        var sb = new StringBuilder("#usda 1.0\n(\n");
        sb.Append(CultureInfo.InvariantCulture, $"    defaultPrim = \"{defaultPrim}\"\n    upAxis = \"Y\"\n    metersPerUnit = 1\n");
        if (!double.IsNaN(start))
        {
            sb.Append(CultureInfo.InvariantCulture, $"    startTimeCode = {F(start)}\n    endTimeCode = {F(end)}\n    timeCodesPerSecond = 24\n");
        }

        if (subLayers is not null)
        {
            sb.Append(CultureInfo.InvariantCulture, $"    subLayers = [{subLayers}]\n");
        }

        return sb.Append(")\n\n").ToString();
    }

    private static string Material(string looks, string name, Vector3 color, float metallic, float roughness, Vector3? emissive = null, float opacity = 1f)
    {
        var path = $"{looks}/{name}";
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"        def Material \"{name}\"\n        {{\n            token outputs:surface.connect = <{path}/Surface.outputs:surface>\n");
        sb.Append(CultureInfo.InvariantCulture, $"            def Shader \"Surface\"\n            {{\n                uniform token info:id = \"UsdPreviewSurface\"\n");
        sb.Append(CultureInfo.InvariantCulture, $"                color3f inputs:diffuseColor = {V3(color)}\n                float inputs:metallic = {F(metallic)}\n                float inputs:roughness = {F(roughness)}\n");
        if (emissive is { } e)
        {
            sb.Append(CultureInfo.InvariantCulture, $"                color3f inputs:emissiveColor = {V3(e)}\n");
        }

        if (opacity < 1f)
        {
            sb.Append(CultureInfo.InvariantCulture, $"                float inputs:opacity = {F(opacity)}\n                float inputs:ior = 1.5\n");
        }

        sb.Append("                token outputs:surface\n            }\n        }\n\n");
        return sb.ToString();
    }

    private static string TexturedMaterial(string looks, string name, string file, float roughness)
    {
        var p = $"{looks}/{name}";
        return $$"""
                def Material "{{name}}"
                {
                    token outputs:surface.connect = <{{p}}/Surface.outputs:surface>
                    def Shader "Surface"
                    {
                        uniform token info:id = "UsdPreviewSurface"
                        color3f inputs:diffuseColor.connect = <{{p}}/Texture.outputs:rgb>
                        float inputs:metallic = 0
                        float inputs:roughness = {{F(roughness)}}
                        token outputs:surface
                    }
                    def Shader "Reader"
                    {
                        uniform token info:id = "UsdPrimvarReader_float2"
                        string inputs:varname = "st"
                        float2 outputs:result
                    }
                    def Shader "Texture"
                    {
                        uniform token info:id = "UsdUVTexture"
                        asset inputs:file = @{{file}}@
                        float2 inputs:st.connect = <{{p}}/Reader.outputs:result>
                        token inputs:wrapS = "repeat"
                        token inputs:wrapT = "repeat"
                        token inputs:sourceColorSpace = "sRGB"
                        float3 outputs:rgb
                    }
                }


        """;
    }

    private static string Gprim(string indent, string type, string name, string material, Vector3 translate, Vector3? scale = null, Vector3? rotate = null, string extra = "")
    {
        var ops = new List<string> { "\"xformOp:translate\"" };
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"{indent}def {type} \"{name}\" (\n{indent}    prepend apiSchemas = [\"MaterialBindingAPI\"]\n{indent})\n{indent}{{\n");
        sb.Append(extra);
        if (material.Length > 0)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{indent}    rel material:binding = <{material}>\n");
        }

        sb.Append(CultureInfo.InvariantCulture, $"{indent}    double3 xformOp:translate = {V3(translate)}\n");
        if (rotate is { } r)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{indent}    float3 xformOp:rotateXYZ = {V3(r)}\n");
            ops.Add("\"xformOp:rotateXYZ\"");
        }

        if (scale is { } s)
        {
            sb.Append(CultureInfo.InvariantCulture, $"{indent}    float3 xformOp:scale = {V3(s)}\n");
            ops.Add("\"xformOp:scale\"");
        }

        sb.Append(CultureInfo.InvariantCulture, $"{indent}    uniform token[] xformOpOrder = [{string.Join(", ", ops)}]\n{indent}}}\n\n");
        return sb.ToString();
    }

    private static string DistantLight(string indent, string name, float intensity, Vector3 rotate, Vector3 color)
        => $"{indent}def DistantLight \"{name}\"\n{indent}{{\n{indent}    float inputs:intensity = {F(intensity)}\n{indent}    bool inputs:normalize = 1\n" +
           $"{indent}    float inputs:angle = 1\n{indent}    color3f inputs:color = {V3(color)}\n{indent}    float3 xformOp:rotateXYZ = {V3(rotate)}\n" +
           $"{indent}    uniform token[] xformOpOrder = [\"xformOp:rotateXYZ\"]\n{indent}}}\n\n";

    private static string Camera(string indent, string name, float focalTenths, Vector3 translate, Vector3 rotate, string extra = "")
        => $"{indent}def Camera \"{name}\"\n{indent}{{\n{indent}    float focalLength = {F(focalTenths)}\n{indent}    float horizontalAperture = 0.36\n" +
           $"{indent}    float verticalAperture = 0.2025\n{indent}    float2 clippingRange = (0.05, 200)\n{indent}    float focusDistance = {F(translate.Length())}\n" + extra +
           $"{indent}    double3 xformOp:translate = {V3(translate)}\n{indent}    float3 xformOp:rotateXYZ = {V3(rotate)}\n" +
           $"{indent}    uniform token[] xformOpOrder = [\"xformOp:translate\", \"xformOp:rotateXYZ\"]\n{indent}}}\n\n";

    private static string PropUsda()
    {
        var sb = new StringBuilder(Header("Prop"));
        sb.Append("""
            def Xform "Prop" (
                kind = "component"
                variants = {
                    string finish = "Red"
                }
                prepend variantSets = "finish"
            )
            {
                def Scope "Looks"
                {

            """);
        sb.Append(Material("/Prop/Looks", "Red", new(0.8f, 0.08f, 0.06f), 0f, 0.35f));
        sb.Append(Material("/Prop/Looks", "Blue", new(0.06f, 0.25f, 0.85f), 0f, 0.35f));
        sb.Append(Material("/Prop/Looks", "Gold", new(1f, 0.77f, 0.34f), 1f, 0.25f));
        sb.Append("    }\n\n");
        // The bindings live only in the variants (a local opinion would be stronger than any variant).
        sb.Append(Gprim("    ", "Cylinder", "Vase", string.Empty, new(0f, 0.6f, 0f), extra: "        double radius = 0.35\n        double height = 1.2\n        uniform token axis = \"Y\"\n"));
        sb.Append(Gprim("    ", "Sphere", "Lid", string.Empty, new(0f, 1.25f, 0f), new(1f, 0.5f, 1f), extra: "        double radius = 0.36\n"));
        sb.Append("""
                variantSet "finish" = {
                    "Blue" {
                        over "Vase"
                        {
                            rel material:binding = </Prop/Looks/Blue>
                        }
                        over "Lid"
                        {
                            rel material:binding = </Prop/Looks/Blue>
                        }
                    }
                    "Gold" {
                        over "Vase"
                        {
                            rel material:binding = </Prop/Looks/Gold>
                        }
                        over "Lid"
                        {
                            rel material:binding = </Prop/Looks/Gold>
                        }
                    }
                    "Red" {
                        over "Vase"
                        {
                            rel material:binding = </Prop/Looks/Red>
                        }
                        over "Lid"
                        {
                            rel material:binding = </Prop/Looks/Red>
                        }
                    }
                }
            }

            """);
        return sb.ToString();
    }

    private static string LayeredLightsUsda()
    {
        var sb = new StringBuilder(Header("World"));
        sb.Append("over \"World\"\n{\n    def Scope \"Lights\"\n    {\n");
        sb.Append(DistantLight("        ", "Key", 1.4f, new(-50f, 35f, 0f), new(1f, 0.96f, 0.9f)));
        sb.Append(DistantLight("        ", "Fill", 0.35f, new(-20f, -140f, 0f), new(0.8f, 0.88f, 1f)));
        sb.Append("    }\n}\n");
        return sb.ToString();
    }

    private static string LayeredRootUsda()
    {
        var sb = new StringBuilder(Header("World", subLayers: "@./m4-layered-lights.usda@"));
        sb.Append("def Xform \"World\" (\n    kind = \"assembly\"\n)\n{\n    def Scope \"Looks\"\n    {\n");
        sb.Append(Material("/World/Looks", "Floor", new(0.3f, 0.3f, 0.32f), 0f, 0.8f));
        sb.Append("    }\n\n");
        sb.Append(Gprim("    ", "Cube", "Floor", "/World/Looks/Floor", new(0f, -0.05f, 0f), new(2.6f, 0.05f, 2.6f), extra: "        double size = 2\n"));
        sb.Append("""
                def "VaseRed" (
                    prepend references = @./m4-prop.usda@
                )
                {
                    double3 xformOp:translate = (-1.2, 0, 0)
                    uniform token[] xformOpOrder = ["xformOp:translate"]
                }

                def "VaseBlue" (
                    prepend references = @./m4-prop.usda@
                    variants = {
                        string finish = "Blue"
                    }
                )
                {
                    double3 xformOp:translate = (0, 0, 0)
                    uniform token[] xformOpOrder = ["xformOp:translate"]
                }

                def "VaseGold" (
                    prepend references = @./m4-prop.usda@
                    variants = {
                        string finish = "Gold"
                    }
                )
                {
                    double3 xformOp:translate = (1.2, 0, 0)
                    uniform token[] xformOpOrder = ["xformOp:translate"]
                }
            }

            """);
        return sb.ToString();
    }

    private static string AnimatedUsda()
    {
        var sb = new StringBuilder(Header("World", 0, 96));
        sb.Append("def Xform \"World\" (\n    kind = \"assembly\"\n)\n{\n    def Scope \"Looks\"\n    {\n");
        sb.Append(Material("/World/Looks", "Floor", new(0.28f, 0.29f, 0.31f), 0f, 0.85f));
        sb.Append(Material("/World/Looks", "Coral", new(0.95f, 0.36f, 0.27f), 0f, 0.4f));
        sb.Append(Material("/World/Looks", "Teal", new(0.1f, 0.6f, 0.62f), 0f, 0.3f));
        sb.Append(Material("/World/Looks", "Chrome", new(0.95f, 0.95f, 0.97f), 1f, 0.15f));
        sb.Append(Material("/World/Looks", "Skin", new(0.85f, 0.78f, 0.62f), 0f, 0.55f));
        sb.Append("    }\n\n");
        sb.Append(Gprim("    ", "Cube", "Floor", "/World/Looks/Floor", new(0f, -0.05f, 0f), new(3.5f, 0.05f, 3.5f), extra: "        double size = 2\n"));
        sb.Append("    def Xform \"Carousel\"\n    {\n        float xformOp:rotateY.timeSamples = {\n            0: 0,\n            96: 360,\n        }\n");
        sb.Append("        uniform token[] xformOpOrder = [\"xformOp:rotateY\"]\n\n");
        sb.Append(Gprim("        ", "Cube", "Box", "/World/Looks/Coral", new(-1.4f, 0.4f, 0f), extra: "            double size = 0.8\n"));
        sb.Append(Gprim("        ", "Sphere", "Ball", "/World/Looks/Chrome", new(0f, 0.5f, -1.4f), extra: "            double radius = 0.5\n"));
        sb.Append(Gprim("        ", "Cone", "Cone", "/World/Looks/Teal", new(0f, 0.5f, 1.4f), extra: "            double radius = 0.45\n            double height = 1\n            uniform token axis = \"Y\"\n"));
        sb.Append("    }\n\n");
        sb.Append(SkelArm());
        sb.Append("    def Scope \"Lights\"\n    {\n");
        sb.Append(DistantLight("        ", "Key", 1.5f, new(-45f, 30f, 0f), new(1f, 0.97f, 0.92f)));
        sb.Append("    }\n\n    def Scope \"Cameras\"\n    {\n");
        sb.Append(Camera("        ", "Front", 0.35f, new(0f, 2.2f, 7.5f), new(-12f, 0f, 0f)));
        sb.Append("    }\n}\n");
        return sb.ToString();
    }

    private static string SkelArm()
    {
        const int sides = 12, rings = 13;
        const float length = 3f, radius = 0.16f;
        var points = new List<Vector3>();
        var indices = new List<int>();
        var weights = new List<float>();
        for (var r = 0; r < rings; r++)
        {
            var y = length * r / (rings - 1);
            var joint = Math.Min((int)y, 2);
            var t = y - joint;
            for (var s = 0; s < sides; s++)
            {
                var a = 2 * Math.PI * s / sides;
                points.Add(new Vector3((float)(radius * Math.Cos(a)), y, (float)(radius * Math.Sin(a))));
                if (joint < 2 && t > 0.75f)
                {
                    var w = (t - 0.75f) / 0.5f;
                    indices.AddRange([joint, joint + 1]);
                    weights.AddRange([1f - w, w]);
                }
                else if (joint > 0 && t < 0.25f)
                {
                    var w = 0.5f + (t / 0.5f);
                    indices.AddRange([joint, joint - 1]);
                    weights.AddRange([w, 1f - w]);
                }
                else
                {
                    indices.AddRange([joint, joint]);
                    weights.AddRange([1f, 0f]);
                }
            }
        }

        var counts = new List<int>();
        var faces = new List<int>();
        for (var r = 0; r < rings - 1; r++)
        {
            for (var s = 0; s < sides; s++)
            {
                var a = (r * sides) + s;
                var b = (r * sides) + ((s + 1) % sides);
                counts.Add(4);
                faces.AddRange([a, a + sides, b + sides, b]);
            }
        }

        static string Q(double degrees) => $"({F(Math.Cos(degrees * Math.PI / 360))}, 0, 0, {F(Math.Sin(degrees * Math.PI / 360))})";
        string Rotations(double shoulder, double elbow, double wrist) => $"[{Q(shoulder)}, {Q(elbow)}, {Q(wrist)}]";
        const string Identity = "((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1))";
        static string Translate(int y) => $"((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, {y}, 0, 1))";
        var sb = new StringBuilder();
        sb.Append("    def SkelRoot \"Arm\"\n    {\n        double3 xformOp:translate = (2.6, 0, 0)\n        uniform token[] xformOpOrder = [\"xformOp:translate\"]\n\n");
        sb.Append("        def Skeleton \"Skeleton\" (\n            prepend apiSchemas = [\"SkelBindingAPI\"]\n        )\n        {\n");
        sb.Append("            uniform token[] joints = [\"Shoulder\", \"Shoulder/Elbow\", \"Shoulder/Elbow/Wrist\"]\n");
        sb.Append(CultureInfo.InvariantCulture, $"            uniform matrix4d[] bindTransforms = [{Identity}, {Translate(1)}, {Translate(2)}]\n");
        sb.Append(CultureInfo.InvariantCulture, $"            uniform matrix4d[] restTransforms = [{Identity}, {Translate(1)}, {Translate(1)}]\n");
        sb.Append("            rel skel:animationSource = </World/Arm/Skeleton/Wave>\n\n");
        sb.Append("            def SkelAnimation \"Wave\"\n            {\n");
        sb.Append("                uniform token[] joints = [\"Shoulder\", \"Shoulder/Elbow\", \"Shoulder/Elbow/Wrist\"]\n");
        sb.Append("                float3[] translations = [(0, 0, 0), (0, 1, 0), (0, 1, 0)]\n                half3[] scales = [(1, 1, 1), (1, 1, 1), (1, 1, 1)]\n");
        sb.Append("                quatf[] rotations.timeSamples = {\n");
        foreach (var (frame, sh, el, wr) in new[] { (0, 0.0, 0.0, 0.0), (24, 25.0, 50.0, 30.0), (48, 0.0, 70.0, -20.0), (72, -25.0, 35.0, 30.0), (96, 0.0, 0.0, 0.0) })
        {
            sb.Append(CultureInfo.InvariantCulture, $"                    {frame}: {Rotations(sh, el, wr)},\n");
        }

        sb.Append("                }\n            }\n        }\n\n");
        sb.Append("        def Mesh \"Skin\" (\n            prepend apiSchemas = [\"SkelBindingAPI\", \"MaterialBindingAPI\"]\n        )\n        {\n");
        sb.Append(CultureInfo.InvariantCulture, $"            int[] faceVertexCounts = [{string.Join(", ", counts)}]\n");
        sb.Append(CultureInfo.InvariantCulture, $"            int[] faceVertexIndices = [{string.Join(", ", faces)}]\n");
        sb.Append(CultureInfo.InvariantCulture, $"            point3f[] points = [{string.Join(", ", points.Select(V3))}]\n");
        sb.Append("            uniform token subdivisionScheme = \"none\"\n");
        sb.Append(CultureInfo.InvariantCulture, $"            int[] primvars:skel:jointIndices = [{string.Join(", ", indices)}] (\n                elementSize = 2\n                interpolation = \"vertex\"\n            )\n");
        sb.Append(CultureInfo.InvariantCulture, $"            float[] primvars:skel:jointWeights = [{string.Join(", ", weights.Select(w => F(w)))}] (\n                elementSize = 2\n                interpolation = \"vertex\"\n            )\n");
        sb.Append(CultureInfo.InvariantCulture, $"            matrix4d primvars:skel:geomBindTransform = {Identity}\n");
        sb.Append("            rel skel:skeleton = </World/Arm/Skeleton>\n            rel material:binding = </World/Looks/Skin>\n        }\n    }\n\n");
        return sb.ToString();
    }

    private static string ImmersiveUsda()
    {
        var sb = new StringBuilder(Header("World"));
        sb.Append("def Xform \"World\" (\n    kind = \"assembly\"\n)\n{\n    def Scope \"Looks\"\n    {\n");
        sb.Append(Material("/World/Looks", "Floor", new(0.24f, 0.25f, 0.27f), 0f, 0.9f));
        sb.Append(Material("/World/Looks", "Walnut", new(0.36f, 0.2f, 0.11f), 0f, 0.5f));
        sb.Append(Material("/World/Looks", "Porcelain", new(0.92f, 0.92f, 0.9f), 0f, 0.2f));
        sb.Append(Material("/World/Looks", "Copper", new(0.95f, 0.64f, 0.54f), 1f, 0.3f));
        sb.Append(Material("/World/Looks", "Glass", new(0.9f, 0.97f, 1f), 0f, 0.05f, opacity: 0.25f));
        sb.Append(Material("/World/Looks", "Lamp", new(1f, 0.9f, 0.7f), 0f, 0.5f, new Vector3(4f, 3.2f, 2f)));
        sb.Append("    }\n\n");
        sb.Append(Gprim("    ", "Cube", "Floor", "/World/Looks/Floor", new(0f, -0.05f, 0f), new(2.5f, 0.05f, 2.5f), extra: "        double size = 2\n"));
        sb.Append("    def Xform \"Table\" (\n        kind = \"group\"\n    )\n    {\n");
        sb.Append(Gprim("        ", "Cube", "Top", "/World/Looks/Walnut", new(0f, 0.75f, 0f), new(1.6f, 0.05f, 0.9f), extra: "            double size = 1\n"));
        foreach (var (name, x, z) in new[] { ("LegA", -0.7f, -0.38f), ("LegB", 0.7f, -0.38f), ("LegC", -0.7f, 0.38f), ("LegD", 0.7f, 0.38f) })
        {
            sb.Append(Gprim("        ", "Cylinder", name, "/World/Looks/Walnut", new(x, 0.36f, z), extra: "            double radius = 0.04\n            double height = 0.72\n            uniform token axis = \"Y\"\n"));
        }

        sb.Append("    }\n\n");
        sb.Append(Gprim("    ", "Sphere", "Ball", "/World/Looks/Copper", new(-0.45f, 0.95f, 0.1f), extra: "        double radius = 0.17\n"));
        sb.Append(Gprim("    ", "Cylinder", "Vase", "/World/Looks/Porcelain", new(0.35f, 0.97f, -0.1f), extra: "        double radius = 0.12\n        double height = 0.4\n        uniform token axis = \"Y\"\n"));
        sb.Append(Gprim("    ", "Sphere", "GlassOrb", "/World/Looks/Glass", new(0.05f, 0.9f, 0.25f), extra: "        double radius = 0.12\n"));
        sb.Append(Gprim("    ", "Sphere", "LampBulb", "/World/Looks/Lamp", new(-1.6f, 1.6f, -1.2f), extra: "        double radius = 0.1\n"));
        sb.Append("    def Scope \"Lights\"\n    {\n");
        sb.Append(DistantLight("        ", "Key", 1.3f, new(-55f, 40f, 0f), new(1f, 0.95f, 0.88f)));
        sb.Append(DistantLight("        ", "Rim", 0.45f, new(-25f, 200f, 0f), new(0.75f, 0.85f, 1f)));
        sb.Append("    }\n\n    def Scope \"Cameras\"\n    {\n");
        sb.Append(Camera("        ", "Hero", 0.35f, new(1.8f, 1.7f, 3.2f), new(-14f, 29f, 0f)));
        sb.Append(Camera("        ", "Stereo", 0.3f, new(0f, 1.35f, 2.6f), new(-10f, 0f, 0f),
            "            custom bool previewClone:immersive = 1\n            custom double previewClone:interpupillaryDistance = 63\n" +
            "            custom double previewClone:convergenceDistance = 2.6\n            custom int2 previewClone:resolution = (1600, 1200)\n"));
        sb.Append("    }\n}\n");
        return sb.ToString();
    }

    private static string TexturedUsda()
    {
        // A cube with per-face UVs (faceVarying) and a floor quad tiled 4x.
        var sb = new StringBuilder(Header("Root"));
        sb.Append("def Xform \"Root\" (\n    kind = \"assembly\"\n)\n{\n    def Scope \"Looks\"\n    {\n");
        sb.Append(TexturedMaterial("/Root/Looks", "Planks", "textures/planks.png", 0.65f));
        sb.Append(TexturedMaterial("/Root/Looks", "Checker", "textures/checker.png", 0.8f));
        sb.Append(Material("/Root/Looks", "Paint", new(0.95f, 0.75f, 0.1f), 0f, 0.35f));
        sb.Append("    }\n\n");
        var p = new[] { new Vector3(-0.5f, 0, -0.5f), new(0.5f, 0, -0.5f), new(0.5f, 1, -0.5f), new(-0.5f, 1, -0.5f), new(-0.5f, 0, 0.5f), new(0.5f, 0, 0.5f), new(0.5f, 1, 0.5f), new(-0.5f, 1, 0.5f) };
        int[] cube = [4, 5, 6, 7, 1, 0, 3, 2, 5, 1, 2, 6, 0, 4, 7, 3, 7, 6, 2, 3, 0, 1, 5, 4];
        var st = string.Join(", ", Enumerable.Repeat("(0, 0), (1, 0), (1, 1), (0, 1)", 6));
        sb.Append("    def Mesh \"Crate\" (\n        prepend apiSchemas = [\"MaterialBindingAPI\"]\n    )\n    {\n");
        sb.Append("        int[] faceVertexCounts = [4, 4, 4, 4, 4, 4]\n");
        sb.Append(CultureInfo.InvariantCulture, $"        int[] faceVertexIndices = [{string.Join(", ", cube)}]\n");
        sb.Append(CultureInfo.InvariantCulture, $"        point3f[] points = [{string.Join(", ", p.Select(V3))}]\n");
        sb.Append(CultureInfo.InvariantCulture, $"        texCoord2f[] primvars:st = [{st}] (\n            interpolation = \"faceVarying\"\n        )\n");
        sb.Append("        uniform token subdivisionScheme = \"none\"\n        rel material:binding = </Root/Looks/Planks>\n");
        sb.Append("        double3 xformOp:translate = (-0.7, 0, 0)\n        float3 xformOp:rotateXYZ = (0, 20, 0)\n");
        sb.Append("        uniform token[] xformOpOrder = [\"xformOp:translate\", \"xformOp:rotateXYZ\"]\n    }\n\n");
        sb.Append("    def Mesh \"Floor\" (\n        prepend apiSchemas = [\"MaterialBindingAPI\"]\n    )\n    {\n");
        sb.Append("        int[] faceVertexCounts = [4]\n        int[] faceVertexIndices = [0, 1, 2, 3]\n");
        sb.Append("        point3f[] points = [(-3, 0, 3), (3, 0, 3), (3, 0, -3), (-3, 0, -3)]\n");
        sb.Append("        normal3f[] normals = [(0, 1, 0), (0, 1, 0), (0, 1, 0), (0, 1, 0)] (\n            interpolation = \"vertex\"\n        )\n");
        sb.Append("        texCoord2f[] primvars:st = [(0, 0), (4, 0), (4, 4), (0, 4)] (\n            interpolation = \"vertex\"\n        )\n");
        sb.Append("        uniform token subdivisionScheme = \"none\"\n        rel material:binding = </Root/Looks/Checker>\n    }\n\n");
        sb.Append(Gprim("    ", "Sphere", "Ball", "/Root/Looks/Paint", new(0.8f, 0.45f, 0.3f), extra: "        double radius = 0.45\n"));
        sb.Append("    def Scope \"Lights\"\n    {\n");
        sb.Append(DistantLight("        ", "Sun", 1.5f, new(-50f, -30f, 0f), new(1f, 0.96f, 0.9f)));
        sb.Append("    }\n}\n");
        return sb.ToString();
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Textures
    // -----------------------------------------------------------------------------------------------------------------

    private static async Task WritePngAsync(IImageCodecRegistry codecs, string path, ImageFrameBuffer frame)
        => await File.WriteAllBytesAsync(path, await PngBytesAsync(codecs, frame));

    private static async Task<byte[]> PngBytesAsync(IImageCodecRegistry codecs, ImageFrameBuffer frame)
    {
        using var stream = new MemoryStream();
        await codecs.EncodeAsync([frame], stream, new ImageEncodeOptions(WellKnownFormatIds.Png), CancellationToken.None);
        return stream.ToArray();
    }

    private static ImageFrameBuffer Image(int size, Func<int, int, Vector3> rgb)
    {
        var pixels = new byte[size * size * 4];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var c = Vector3.Clamp(rgb(x, y), Vector3.Zero, Vector3.One) * 255f;
                var i = ((y * size) + x) * 4;
                pixels[i] = (byte)c.Z;
                pixels[i + 1] = (byte)c.Y;
                pixels[i + 2] = (byte)c.X;
                pixels[i + 3] = 255;
            }
        }

        return new ImageFrameBuffer(size, size, size * 4, PixelFormatKind.Bgra8Premultiplied, pixels);
    }

    private static ImageFrameBuffer Planks(int size) => Image(size, (x, y) =>
    {
        var plank = y * 6 / size;
        var grain = 0.5f + (0.5f * MathF.Sin((x * 0.05f) + (MathF.Sin(y * 0.11f) * 2.5f) + (plank * 1.7f)));
        var seam = (y % (size / 6)) < 3 || ((x + (plank * 97)) % size) < 3 ? 0.45f : 1f;
        var tone = 0.8f + (0.12f * ((plank * 37 % 5) / 4f));
        return new Vector3(0.62f, 0.4f, 0.22f) * (0.75f + (0.25f * grain)) * tone * seam;
    });

    private static ImageFrameBuffer Checker(int size, int cells) => Image(size, (x, y) =>
        ((x * cells / size) + (y * cells / size)) % 2 == 0 ? new Vector3(0.85f, 0.85f, 0.82f) : new Vector3(0.22f, 0.24f, 0.27f));

    private static ImageFrameBuffer RobotPanels(int size) => Image(size, (x, y) =>
    {
        var panel = (x % (size / 4)) < 3 || (y % (size / 4)) < 3;
        var rivet = Vector2.Distance(new Vector2(x % (size / 4), y % (size / 4)), new Vector2(10, 10)) < 3f;
        var baseColor = new Vector3(0.2f, 0.47f, 0.85f);
        return panel ? baseColor * 0.4f : rivet ? new Vector3(0.85f) : baseColor * (0.9f + (0.1f * MathF.Sin(y * 0.3f)));
    });

    // -----------------------------------------------------------------------------------------------------------------
    // PLY / STL
    // -----------------------------------------------------------------------------------------------------------------

    private static byte[] SaturnSplatsPly(int count)
    {
        const float C0 = 0.28209479177387814f;
        var random = new Random(4242);
        var header = new StringBuilder("ply\nformat binary_little_endian 1.0\n");
        header.Append(CultureInfo.InvariantCulture, $"comment PreviewClone SampleGen: synthetic Saturn, 3D Gaussian splats, SH degree 3\nelement vertex {count}\n");
        foreach (var name in new[] { "x", "y", "z", "nx", "ny", "nz", "f_dc_0", "f_dc_1", "f_dc_2" }
                     .Concat(Enumerable.Range(0, 45).Select(i => $"f_rest_{i}"))
                     .Concat(["opacity", "scale_0", "scale_1", "scale_2", "rot_0", "rot_1", "rot_2", "rot_3"]))
        {
            header.Append(CultureInfo.InvariantCulture, $"property float {name}\n");
        }

        header.Append("end_header\n");
        var headerBytes = Encoding.ASCII.GetBytes(header.ToString());
        var data = new byte[headerBytes.Length + (count * 62 * 4)];
        headerBytes.CopyTo(data, 0);
        var floats = new float[62];
        var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.42f) * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 0.18f);
        var planetCount = (int)(count * 0.62);
        Vector3[] bands = [new(0.89f, 0.8f, 0.62f), new(0.78f, 0.62f, 0.42f), new(0.93f, 0.87f, 0.72f), new(0.66f, 0.5f, 0.35f), new(0.84f, 0.73f, 0.55f)];
        for (var i = 0; i < count; i++)
        {
            Vector3 position, normal, color;
            float tangential, thickness, opacity;
            if (i < planetCount)
            {
                // Fibonacci sphere, flattened by 10 % at the poles; latitude bands with turbulence.
                var k = i + 0.5f;
                var phi = MathF.Acos(1f - (2f * k / planetCount));
                var theta = MathF.PI * (1f + MathF.Sqrt(5f)) * k;
                normal = new Vector3(MathF.Cos(theta) * MathF.Sin(phi), MathF.Cos(phi), MathF.Sin(theta) * MathF.Sin(phi));
                position = new Vector3(normal.X, normal.Y * 0.9f, normal.Z);
                var latitude = normal.Y + (0.03f * MathF.Sin(theta * 3f + (normal.Y * 12f)));
                var band = bands[Math.Clamp((int)((latitude + 1f) * 0.5f * 23f) % bands.Length, 0, bands.Length - 1)];
                color = band * (0.92f + (0.08f * (float)random.NextDouble()));
                if (MathF.Abs(normal.Y) > 0.9f)
                {
                    color *= 0.85f;
                }

                tangential = 0.0125f;
                thickness = 0.004f;
                opacity = 0.97f;
            }
            else
            {
                // Rings from 1.35 to 2.35 radii with the Cassini division near 1.95.
                var t = (float)random.NextDouble();
                var r = 1.35f + (t * 1.0f);
                var angle = (float)(random.NextDouble() * Math.PI * 2);
                position = new Vector3(r * MathF.Cos(angle), ((float)random.NextDouble() - 0.5f) * 0.01f, r * MathF.Sin(angle));
                normal = Vector3.UnitY;
                var gap = MathF.Abs(r - 1.95f) < 0.06f;
                var shade = 0.7f + (0.3f * MathF.Sin(r * 40f));
                color = new Vector3(0.82f, 0.76f, 0.66f) * shade;
                tangential = 0.016f;
                thickness = 0.003f;
                opacity = gap ? 0.08f : r < 1.5f ? 0.45f : 0.85f;
            }

            position = Vector3.Transform(position, tilt);
            normal = Vector3.Normalize(Vector3.Transform(normal, tilt));
            var rotation = FromTo(Vector3.UnitZ, normal);
            var f = floats.AsSpan();
            f.Clear();
            f[0] = position.X;
            f[1] = position.Y;
            f[2] = position.Z;
            f[3] = normal.X;
            f[4] = normal.Y;
            f[5] = normal.Z;
            f[6] = (color.X - 0.5f) / C0;
            f[7] = (color.Y - 0.5f) / C0;
            f[8] = (color.Z - 0.5f) / C0;

            // Degree 1 (channel-major: R 0..14, G 15..29, B 30..44): a mild sheen towards the normal; degrees 2-3: faint noise.
            for (var c = 0; c < 3; c++)
            {
                f[9 + (c * 15) + 0] = -0.06f * normal.Y;
                f[9 + (c * 15) + 1] = 0.06f * normal.Z;
                f[9 + (c * 15) + 2] = -0.06f * normal.X;
                for (var j = 3; j < 15; j++)
                {
                    f[9 + (c * 15) + j] = ((float)random.NextDouble() - 0.5f) * 0.02f;
                }
            }

            f[54] = MathF.Log(opacity / (1f - opacity));
            f[55] = MathF.Log(tangential);
            f[56] = MathF.Log(tangential);
            f[57] = MathF.Log(thickness);
            f[58] = rotation.W;
            f[59] = rotation.X;
            f[60] = rotation.Y;
            f[61] = rotation.Z;
            System.Runtime.InteropServices.MemoryMarshal.AsBytes(f).CopyTo(data.AsSpan(headerBytes.Length + (i * 62 * 4)));
        }

        return data;
    }

    private static Quaternion FromTo(Vector3 from, Vector3 to)
    {
        var d = Vector3.Dot(from, to);
        if (d < -0.9999f)
        {
            return Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI);
        }

        var axis = Vector3.Cross(from, to);
        return Quaternion.Normalize(new Quaternion(axis, 1f + d));
    }

    private static byte[] TorusKnotPly()
    {
        const int segments = 480, sides = 20;
        static Vector3 Curve(float t) => new((MathF.Cos(2 * t) * (2 + MathF.Cos(3 * t))) * 0.35f, (MathF.Sin(3 * t) * 0.35f) + 1.1f, (MathF.Sin(2 * t) * (2 + MathF.Cos(3 * t))) * 0.35f);
        var positions = new List<Vector3>();
        var normals = new List<Vector3>();
        var colors = new List<Vector3>();
        for (var i = 0; i < segments; i++)
        {
            var t = 2 * MathF.PI * i / segments;
            var p = Curve(t);
            var tangent = Vector3.Normalize(Curve(t + 0.001f) - p);
            var side = Vector3.Normalize(Vector3.Cross(tangent, Vector3.UnitY));
            var up = Vector3.Cross(side, tangent);
            var hue = (float)i / segments;
            var rgb = new Vector3(0.5f + (0.5f * MathF.Cos(2 * MathF.PI * hue)), 0.5f + (0.5f * MathF.Cos(2 * MathF.PI * (hue - 0.333f))), 0.5f + (0.5f * MathF.Cos(2 * MathF.PI * (hue - 0.667f))));
            for (var s = 0; s < sides; s++)
            {
                var a = 2 * MathF.PI * s / sides;
                var n = (MathF.Cos(a) * side) + (MathF.Sin(a) * up);
                positions.Add(p + (n * 0.13f));
                normals.Add(n);
                colors.Add(rgb);
            }
        }

        var faces = new List<int[]>();
        for (var i = 0; i < segments; i++)
        {
            for (var s = 0; s < sides; s++)
            {
                var a = (i * sides) + s;
                var b = (i * sides) + ((s + 1) % sides);
                var c = (((i + 1) % segments) * sides) + ((s + 1) % sides);
                var d = (((i + 1) % segments) * sides) + s;
                faces.Add([a, b, c, d]);
            }
        }

        using var stream = new MemoryStream();
        var header = $"ply\nformat binary_little_endian 1.0\ncomment PreviewClone SampleGen torus knot\nelement vertex {positions.Count}\n" +
                     "property float x\nproperty float y\nproperty float z\nproperty float nx\nproperty float ny\nproperty float nz\n" +
                     $"property uchar red\nproperty uchar green\nproperty uchar blue\nelement face {faces.Count}\nproperty list uchar int vertex_indices\nend_header\n";
        stream.Write(Encoding.ASCII.GetBytes(header));
        using var writer = new BinaryWriter(stream);
        for (var i = 0; i < positions.Count; i++)
        {
            writer.Write(positions[i].X);
            writer.Write(positions[i].Y);
            writer.Write(positions[i].Z);
            writer.Write(normals[i].X);
            writer.Write(normals[i].Y);
            writer.Write(normals[i].Z);
            writer.Write((byte)(colors[i].X * 255));
            writer.Write((byte)(colors[i].Y * 255));
            writer.Write((byte)(colors[i].Z * 255));
        }

        foreach (var face in faces)
        {
            writer.Write((byte)face.Length);
            foreach (var index in face)
            {
                writer.Write(index);
            }
        }

        writer.Flush();
        return stream.ToArray();
    }

    private static byte[] GearStl()
    {
        const int teeth = 24;
        const float outer = 1.0f, root = 0.86f, thickness = 0.25f, hubRadius = 0.32f, hubHeight = 0.5f;
        var profile = new List<Vector2>();
        for (var t = 0; t < teeth; t++)
        {
            var a = 2 * MathF.PI * t / teeth;
            var step = 2 * MathF.PI / teeth;
            foreach (var (fraction, radius) in new[] { (0f, root), (0.18f, root), (0.3f, outer), (0.62f, outer), (0.74f, root) })
            {
                var angle = a + (fraction * step);
                profile.Add(new Vector2(radius * MathF.Cos(angle), radius * MathF.Sin(angle)));
            }
        }

        var triangles = new List<(Vector3 A, Vector3 B, Vector3 C)>();
        void Prism(IReadOnlyList<Vector2> ring, float y0, float y1)
        {
            for (var i = 0; i < ring.Count; i++)
            {
                var p = ring[i];
                var q = ring[(i + 1) % ring.Count];
                Vector3 P(Vector2 v, float y) => new(v.X, y, v.Y);
                triangles.Add((P(Vector2.Zero, y1), P(q, y1), P(p, y1)));
                triangles.Add((P(Vector2.Zero, y0), P(p, y0), P(q, y0)));
                triangles.Add((P(p, y0), P(p, y1), P(q, y1)));
                triangles.Add((P(p, y0), P(q, y1), P(q, y0)));
            }
        }

        Prism(profile, 0f, thickness);
        Prism([.. Enumerable.Range(0, 48).Select(i => new Vector2(hubRadius * MathF.Cos(2 * MathF.PI * i / 48), hubRadius * MathF.Sin(2 * MathF.PI * i / 48)))], thickness, hubHeight);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var header = new byte[80];
        Encoding.ASCII.GetBytes("PreviewClone SampleGen binary STL: 24-tooth gear").CopyTo(header, 0);
        writer.Write(header);
        writer.Write((uint)triangles.Count);
        foreach (var (a, b, c) in triangles)
        {
            var n = Vector3.Cross(b - a, c - a);
            n = n.LengthSquared() > 0 ? Vector3.Normalize(n) : Vector3.UnitY;
            foreach (var v in new[] { n, a, b, c })
            {
                writer.Write(v.X);
                writer.Write(v.Y);
                writer.Write(v.Z);
            }

            writer.Write((ushort)0);
        }

        writer.Flush();
        return stream.ToArray();
    }

    // -----------------------------------------------------------------------------------------------------------------
    // VDB
    // -----------------------------------------------------------------------------------------------------------------

    private static (VolumeDimensions Dims, float[] Density) SmokeBall(int n)
    {
        var density = new float[n * n * n];
        var center = new Vector3(n / 2f, n / 2.2f, n / 2f);
        for (var z = 0; z < n; z++)
        {
            for (var y = 0; y < n; y++)
            {
                for (var x = 0; x < n; x++)
                {
                    var p = new Vector3(x, y, z);
                    var r = Vector3.Distance(p, center) / (n * 0.42f);
                    var noise = Fbm(p * 0.09f);
                    var value = MathF.Max(0f, 1f - r + (0.35f * (noise - 0.5f)));
                    density[(((z * n) + y) * n) + x] = MathF.Min(1f, value * 2.2f) * (y < 3 ? 0f : 1f);
                }
            }
        }

        return (new VolumeDimensions(n, n, n), density);
    }

    private static float Fbm(Vector3 p)
    {
        var sum = 0f;
        var amplitude = 0.5f;
        for (var octave = 0; octave < 4; octave++)
        {
            sum += amplitude * ValueNoise(p);
            p *= 2.03f;
            amplitude *= 0.5f;
        }

        return sum / 0.9375f;
    }

    private static float ValueNoise(Vector3 p)
    {
        var i = new Vector3(MathF.Floor(p.X), MathF.Floor(p.Y), MathF.Floor(p.Z));
        var f = p - i;
        f = f * f * (new Vector3(3f) - (2f * f));
        static float Hash(Vector3 q)
        {
            var h = MathF.Sin(Vector3.Dot(q, new Vector3(127.1f, 311.7f, 74.7f))) * 43758.5453f;
            return h - MathF.Floor(h);
        }

        float L(float a, float b, float t) => a + ((b - a) * t);
        var c00 = L(Hash(i), Hash(i + Vector3.UnitX), f.X);
        var c10 = L(Hash(i + Vector3.UnitY), Hash(i + new Vector3(1, 1, 0)), f.X);
        var c01 = L(Hash(i + Vector3.UnitZ), Hash(i + new Vector3(1, 0, 1)), f.X);
        var c11 = L(Hash(i + new Vector3(0, 1, 1)), Hash(i + Vector3.One), f.X);
        return L(L(c00, c10, f.Y), L(c01, c11, f.Y), f.Z);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // glTF
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>A little robot: textured body, metal arms, emissive eyes, a perspective camera and a TRS head/arm animation.</summary>
    private static class Robot
    {
        public static byte[] Glb(byte[] png)
        {
            var (json, bin) = Build(png, embedded: true, binUri: null, imageUri: null);
            var jsonBytes = Pad(Encoding.UTF8.GetBytes(json.ToJsonString()), (byte)' ');
            var binBytes = Pad(bin, 0);
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0x46546C67u);
            writer.Write(2u);
            writer.Write((uint)(12 + 8 + jsonBytes.Length + 8 + binBytes.Length));
            writer.Write((uint)jsonBytes.Length);
            writer.Write(0x4E4F534Au);
            writer.Write(jsonBytes);
            writer.Write((uint)binBytes.Length);
            writer.Write(0x004E4942u);
            writer.Write(binBytes);
            writer.Flush();
            return stream.ToArray();
        }

        public static void WriteGltf(string folder, string stem, byte[] png)
        {
            var (json, bin) = Build(png, embedded: false, binUri: stem + ".bin", imageUri: stem + "-panels.png");
            File.WriteAllBytes(Path.Combine(folder, stem + ".bin"), bin);
            File.WriteAllBytes(Path.Combine(folder, stem + "-panels.png"), png);
            File.WriteAllText(Path.Combine(folder, stem + ".gltf"), json.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        }

        private static byte[] Pad(byte[] bytes, byte fill)
        {
            var padded = new byte[(bytes.Length + 3) & ~3];
            bytes.CopyTo(padded, 0);
            padded.AsSpan(bytes.Length).Fill(fill);
            return padded;
        }

        private static (JsonObject Json, byte[] Bin) Build(byte[] png, bool embedded, string? binUri, string? imageUri)
        {
            var bin = new MemoryStream();
            var views = new JsonArray();
            var accessors = new JsonArray();

            int View(ReadOnlySpan<byte> bytes, int? target)
            {
                while (bin.Length % 4 != 0)
                {
                    bin.WriteByte(0);
                }

                var view = new JsonObject { ["buffer"] = 0, ["byteOffset"] = bin.Length, ["byteLength"] = bytes.Length };
                if (target is { } t)
                {
                    view["target"] = t;
                }

                bin.Write(bytes);
                views.Add(view);
                return views.Count - 1;
            }

            int Accessor(float[] values, int components, string type, int? target, bool minMax = false)
            {
                var view = View(System.Runtime.InteropServices.MemoryMarshal.AsBytes(values.AsSpan()), target);
                var accessor = new JsonObject { ["bufferView"] = view, ["componentType"] = 5126, ["count"] = values.Length / components, ["type"] = type };
                if (minMax)
                {
                    var min = new JsonArray();
                    var max = new JsonArray();
                    for (var c = 0; c < components; c++)
                    {
                        var column = Enumerable.Range(0, values.Length / components).Select(i => values[(i * components) + c]).ToArray();
                        min.Add(column.Min());
                        max.Add(column.Max());
                    }

                    accessor["min"] = min;
                    accessor["max"] = max;
                }

                accessors.Add(accessor);
                return accessors.Count - 1;
            }

            // Unit box (24 vertices, per-face UVs) and a 16-sided cylinder.
            var (boxPositions, boxNormals, boxUvs, boxIndices) = BoxMesh();
            var (cylPositions, cylNormals, cylUvs, cylIndices) = CylinderMesh(16);
            JsonObject Primitive(float[] positions, float[] normals, float[] uvs, ushort[] indices, int material)
            {
                var indexView = View(System.Runtime.InteropServices.MemoryMarshal.AsBytes(indices.AsSpan()), 34963);
                accessors.Add(new JsonObject { ["bufferView"] = indexView, ["componentType"] = 5123, ["count"] = indices.Length, ["type"] = "SCALAR" });
                var indexAccessor = accessors.Count - 1;
                return new JsonObject
                {
                    ["attributes"] = new JsonObject
                    {
                        ["POSITION"] = Accessor(positions, 3, "VEC3", 34962, minMax: true),
                        ["NORMAL"] = Accessor(normals, 3, "VEC3", 34962),
                        ["TEXCOORD_0"] = Accessor(uvs, 2, "VEC2", 34962),
                    },
                    ["indices"] = indexAccessor,
                    ["material"] = material,
                };
            }

            var meshes = new JsonArray
            {
                new JsonObject { ["name"] = "BodyBox", ["primitives"] = new JsonArray(Primitive(boxPositions, boxNormals, boxUvs, boxIndices, 0)) },
                new JsonObject { ["name"] = "MetalBox", ["primitives"] = new JsonArray(Primitive(boxPositions, boxNormals, boxUvs, boxIndices, 1)) },
                new JsonObject { ["name"] = "Eye", ["primitives"] = new JsonArray(Primitive(cylPositions, cylNormals, cylUvs, cylIndices, 2)) },
                new JsonObject { ["name"] = "Antenna", ["primitives"] = new JsonArray(Primitive(cylPositions, cylNormals, cylUvs, cylIndices, 1)) },
            };

            // Animation: the head turns (rotation about Y) and the left arm waves (rotation about X), 2 s, 9 keys.
            var times = Enumerable.Range(0, 9).Select(i => i * 0.25f).ToArray();
            float[] Quats(Vector3 axis, float amplitudeRadians)
                => [.. times.SelectMany(t => { var q = Quaternion.CreateFromAxisAngle(axis, amplitudeRadians * MathF.Sin(t * MathF.PI)); return new[] { q.X, q.Y, q.Z, q.W }; })];
            var timeAccessor = Accessor(times, 1, "SCALAR", null, minMax: true);
            var headAccessor = Accessor(Quats(Vector3.UnitY, 0.6f), 4, "VEC4", null);
            var armAccessor = Accessor(Quats(Vector3.UnitX, 0.9f), 4, "VEC4", null);

            var image = new JsonObject();
            if (embedded)
            {
                image["bufferView"] = View(png, null);
                image["mimeType"] = "image/png";
            }
            else
            {
                image["uri"] = imageUri;
            }

            static JsonArray A(params float[] values) => new(values.Select(v => (JsonNode)v).ToArray());
            var nodes = new JsonArray
            {
                new JsonObject { ["name"] = "Robot", ["children"] = new JsonArray(1, 8) },
                new JsonObject { ["name"] = "Body", ["mesh"] = 0, ["translation"] = A(0, 0.9f, 0), ["scale"] = A(0.8f, 1f, 0.5f), ["children"] = new JsonArray(2, 5, 6) },
                new JsonObject { ["name"] = "Head", ["mesh"] = 1, ["translation"] = A(0, 0.8f, 0), ["scale"] = A(0.75f, 0.45f, 0.9f), ["children"] = new JsonArray(3, 4, 7) },
                new JsonObject { ["name"] = "EyeL", ["mesh"] = 2, ["translation"] = A(-0.22f, 0.05f, 0.5f), ["rotation"] = A(0.7071068f, 0, 0, 0.7071068f), ["scale"] = A(0.18f, 0.05f, 0.25f) },
                new JsonObject { ["name"] = "EyeR", ["mesh"] = 2, ["translation"] = A(0.22f, 0.05f, 0.5f), ["rotation"] = A(0.7071068f, 0, 0, 0.7071068f), ["scale"] = A(0.18f, 0.05f, 0.25f) },
                new JsonObject { ["name"] = "ArmL", ["mesh"] = 1, ["translation"] = A(-0.62f, 0.1f, 0), ["scale"] = A(0.18f, 0.8f, 0.36f) },
                new JsonObject { ["name"] = "ArmR", ["mesh"] = 1, ["translation"] = A(0.62f, 0.1f, 0), ["scale"] = A(0.18f, 0.8f, 0.36f) },
                new JsonObject { ["name"] = "Antenna", ["mesh"] = 3, ["translation"] = A(0, 0.7f, 0), ["scale"] = A(0.05f, 0.5f, 0.05f) },
                new JsonObject { ["name"] = "Camera", ["camera"] = 0, ["translation"] = A(1.2f, 1.6f, 3.6f), ["rotation"] = A(-0.0998f, 0.1586f, 0.0161f, 0.9822f) },
            };

            var json = new JsonObject
            {
                ["asset"] = new JsonObject { ["version"] = "2.0", ["generator"] = "PreviewClone SampleGen" },
                ["scene"] = 0,
                ["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) }),
                ["nodes"] = nodes,
                ["meshes"] = meshes,
                ["cameras"] = new JsonArray(new JsonObject { ["type"] = "perspective", ["perspective"] = new JsonObject { ["yfov"] = 0.6f, ["aspectRatio"] = 1.7778f, ["znear"] = 0.05f, ["zfar"] = 100f } }),
                ["materials"] = new JsonArray
                {
                    new JsonObject { ["name"] = "Panels", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorTexture"] = new JsonObject { ["index"] = 0 }, ["metallicFactor"] = 0.1f, ["roughnessFactor"] = 0.5f } },
                    new JsonObject { ["name"] = "Steel", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorFactor"] = A(0.8f, 0.82f, 0.85f, 1f), ["metallicFactor"] = 1f, ["roughnessFactor"] = 0.3f } },
                    new JsonObject { ["name"] = "EyeGlow", ["pbrMetallicRoughness"] = new JsonObject { ["baseColorFactor"] = A(0.1f, 0.9f, 1f, 1f), ["metallicFactor"] = 0f, ["roughnessFactor"] = 0.4f }, ["emissiveFactor"] = A(0.2f, 0.9f, 1f) },
                },
                ["textures"] = new JsonArray(new JsonObject { ["source"] = 0, ["sampler"] = 0 }),
                ["samplers"] = new JsonArray(new JsonObject { ["magFilter"] = 9729, ["minFilter"] = 9987, ["wrapS"] = 10497, ["wrapT"] = 10497 }),
                ["images"] = new JsonArray(image),
                ["animations"] = new JsonArray(new JsonObject
                {
                    ["name"] = "Wave",
                    ["samplers"] = new JsonArray(
                        new JsonObject { ["input"] = timeAccessor, ["output"] = headAccessor, ["interpolation"] = "LINEAR" },
                        new JsonObject { ["input"] = timeAccessor, ["output"] = armAccessor, ["interpolation"] = "LINEAR" }),
                    ["channels"] = new JsonArray(
                        new JsonObject { ["sampler"] = 0, ["target"] = new JsonObject { ["node"] = 2, ["path"] = "rotation" } },
                        new JsonObject { ["sampler"] = 1, ["target"] = new JsonObject { ["node"] = 5, ["path"] = "rotation" } }),
                }),
                ["accessors"] = accessors,
                ["bufferViews"] = views,
            };
            var buffer = new JsonObject { ["byteLength"] = bin.Length };
            if (binUri is not null)
            {
                buffer["uri"] = binUri;
            }

            json["buffers"] = new JsonArray(buffer);
            return (json, bin.ToArray());
        }

        private static (float[] Positions, float[] Normals, float[] Uvs, ushort[] Indices) BoxMesh()
        {
            var positions = new List<float>();
            var normals = new List<float>();
            var uvs = new List<float>();
            var indices = new List<ushort>();
            Vector3[] axes = [Vector3.UnitX, -Vector3.UnitX, Vector3.UnitY, -Vector3.UnitY, Vector3.UnitZ, -Vector3.UnitZ];
            foreach (var n in axes)
            {
                var u = MathF.Abs(n.Y) > 0.5f ? Vector3.UnitX : Vector3.Cross(Vector3.UnitY, n);
                var v = Vector3.Cross(n, u);
                var start = (ushort)(positions.Count / 3);
                foreach (var (su, sv) in new[] { (-1f, -1f), (1f, -1f), (1f, 1f), (-1f, 1f) })
                {
                    var p = (n + (su * u) + (sv * v)) * 0.5f;
                    positions.AddRange([p.X, p.Y, p.Z]);
                    normals.AddRange([n.X, n.Y, n.Z]);
                    uvs.AddRange([(su + 1) * 0.5f, 1f - ((sv + 1) * 0.5f)]);
                }

                indices.AddRange([start, (ushort)(start + 1), (ushort)(start + 2), start, (ushort)(start + 2), (ushort)(start + 3)]);
            }

            return ([.. positions], [.. normals], [.. uvs], [.. indices]);
        }

        private static (float[] Positions, float[] Normals, float[] Uvs, ushort[] Indices) CylinderMesh(int sides)
        {
            var positions = new List<float>();
            var normals = new List<float>();
            var uvs = new List<float>();
            var indices = new List<ushort>();
            for (var s = 0; s <= sides; s++)
            {
                var a = 2 * MathF.PI * s / sides;
                var (x, z) = (MathF.Cos(a), MathF.Sin(a));
                foreach (var y in new[] { -0.5f, 0.5f })
                {
                    positions.AddRange([x * 0.5f, y, z * 0.5f]);
                    normals.AddRange([x, 0, z]);
                    uvs.AddRange([(float)s / sides, y + 0.5f]);
                }
            }

            for (var s = 0; s < sides; s++)
            {
                var b = (ushort)(s * 2);
                indices.AddRange([b, (ushort)(b + 1), (ushort)(b + 3), b, (ushort)(b + 3), (ushort)(b + 2)]);
            }

            foreach (var (y, ny) in new[] { (0.5f, 1f), (-0.5f, -1f) })
            {
                var center = (ushort)(positions.Count / 3);
                positions.AddRange([0, y, 0]);
                normals.AddRange([0, ny, 0]);
                uvs.AddRange([0.5f, 0.5f]);
                for (var s = 0; s <= sides; s++)
                {
                    var a = 2 * MathF.PI * s / sides;
                    positions.AddRange([MathF.Cos(a) * 0.5f, y, MathF.Sin(a) * 0.5f]);
                    normals.AddRange([0, ny, 0]);
                    uvs.AddRange([0.5f + (MathF.Cos(a) * 0.5f), 0.5f + (MathF.Sin(a) * 0.5f)]);
                }

                for (var s = 0; s < sides; s++)
                {
                    var p = (ushort)(center + 1 + s);
                    var q = (ushort)(center + 2 + s);
                    indices.AddRange(ny > 0 ? [center, q, p] : [center, p, q]);
                }
            }

            return ([.. positions], [.. normals], [.. uvs], [.. indices]);
        }
    }
}
