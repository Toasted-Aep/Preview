using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Import;

namespace PreviewClone.Scene3D.Tests;

public sealed class PlyImporterTests
{
    [Fact]
    public void Mesh_WoundAgainstItsNormals_IsTurnedToFaceThem_AndDrawnFromBothSides()
    {
        // Regression: such a file was drawn inside out (the near side culled). The second triangle already agrees.
        var ply = System.Text.Encoding.ASCII.GetBytes(
            "ply\nformat ascii 1.0\nelement vertex 4\nproperty float x\nproperty float y\nproperty float z\n" +
            "property float nx\nproperty float ny\nproperty float nz\nelement face 2\nproperty list uchar int vertex_indices\nend_header\n" +
            "0 0 0 0 0 1\n1 0 0 0 0 1\n1 1 0 0 0 1\n0 1 0 0 0 1\n3 0 2 1\n3 0 2 3\n");

        var mesh = Assert.Single(PlyImporter.Import(ply, "inverted.ply", SceneBudget.Default, TestContext.Current.CancellationToken).Meshes);

        Assert.Equal([0u, 1u, 2u, 0u, 2u, 3u], mesh.Indices);
        Assert.True(mesh.DoubleSided);
    }

    [Fact]
    public void AsciiMesh_ReadsNormalsUvLinearColoursAndFanTriangulatesQuads()
    {
        var scene = PlyImporter.Import(Fixtures.PlyAsciiMesh(), "panel.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal("/panel/Mesh", mesh.PrimPath);
        Assert.Equal(new uint[] { 0, 1, 2, 0, 2, 3, 1, 4, 2 }, mesh.Indices);
        Assert.Equal(Vector3.UnitZ, mesh.Normals![3]);
        Assert.Equal(new Vector2(1, 1), mesh.Uv0![2]);
        Assert.Equal(1f, mesh.Colors![0].X, 4);
        Assert.Equal(0f, mesh.Colors[0].Y, 4);
        Assert.Equal(1f, mesh.Colors[3].W, 4);
        Assert.False(scene.HasGaussianSplats);
        Assert.Equal(Format3D.Ply, scene.Format);
    }

    [Fact]
    public void BinaryBigEndian_ComputesNormalsWhenMissing()
    {
        var scene = PlyImporter.Import(Fixtures.PlyBinaryBigEndianTriangle(), "tri.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal(new Vector3(1, 0, 0), mesh.Positions[1]);
        Assert.All(mesh.Normals!, n => Assert.Equal(Vector3.UnitZ, n));
    }

    [Fact]
    public void Splats_Degree0_ApplySigmoidExpAndWxyzToXyzwQuaternion()
    {
        var scene = PlyImporter.Import(Fixtures.PlySplats(4, 0), "splats.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        Assert.True(scene.HasGaussianSplats);
        var cloud = Assert.Single(scene.SplatClouds);
        Assert.Equal(0, cloud.ShDegree);
        Assert.Equal(4, cloud.Count);
        Assert.Equal(0.5f, cloud.Opacities[2], 5);
        Assert.Equal(new Vector3(0.5f, 0.25f, 1f), cloud.Scales[1]);

        // Stored (w, x, y, z) = (2, 0, 0, 2) -> normalised xyzw (0, 0, 0.7071, 0.7071).
        var q = cloud.Rotations[0];
        Assert.Equal(0f, q.X, 5);
        Assert.Equal(MathF.Sqrt(0.5f), q.Z, 5);
        Assert.Equal(MathF.Sqrt(0.5f), q.W, 5);
        Assert.Equal(new[] { 0.5f, -0.5f, 1f }, cloud.GetShCoefficients(3).ToArray());
    }

    [Theory]
    [InlineData(30, 2, 10)]
    [InlineData(72, 3, 24)]
    public void Splats_NonStandardRestCount_KeepsTheChannelsApart(int restCount, int degree, int stride)
    {
        // Channel c starts at c * stride, whatever part of the coefficients is used.
        var scene = PlyImporter.Import(Fixtures.PlySplats(2, 0, (i, j) => (i * 1000) + j, restCount), "odd.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        var cloud = Assert.Single(scene.SplatClouds);
        Assert.Equal(degree, cloud.ShDegree);
        Assert.Contains(scene.Warnings, w => w.Contains($"{restCount} f_rest", StringComparison.Ordinal));
        var coefficients = cloud.GetShCoefficients(1);
        for (var k = 1; k < (degree + 1) * (degree + 1); k++)
        {
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(1000 + (c * stride) + (k - 1), coefficients[(k * 3) + c]);
            }
        }
    }

    [Fact]
    public void Splats_RestCountThatIsNoMultipleOfThree_ShowsTheBaseColourOnly()
    {
        var scene = PlyImporter.Import(Fixtures.PlySplats(2, 0, (_, j) => j, restCount: 25), "odd.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        Assert.Equal(0, Assert.Single(scene.SplatClouds).ShDegree);
        Assert.Contains(scene.Warnings, w => w.Contains("multiple of three", StringComparison.Ordinal));
    }

    [Fact]
    public void Splats_Degree3_DerivesDegreeFromRestCountAndReordersChannelMajorCoefficients()
    {
        // f_rest_j stores channel c = j / 15, coefficient k = 1 + j % 15.
        var scene = PlyImporter.Import(Fixtures.PlySplats(2, 3, (i, j) => (i * 1000) + j), "sh3.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        var cloud = Assert.Single(scene.SplatClouds);
        Assert.Equal(3, cloud.ShDegree);
        var coefficients = cloud.GetShCoefficients(1);
        Assert.Equal(16 * 3, coefficients.Length);
        for (var k = 1; k < 16; k++)
        {
            for (var c = 0; c < 3; c++)
            {
                Assert.Equal(1000 + (c * 15) + (k - 1), coefficients[(k * 3) + c]);
            }
        }
    }

    [Fact]
    public void PointCloudWithoutFaces_BecomesOpaqueDegreeZeroPoints()
    {
        var ply = Encoding.ASCII.GetBytes("ply\nformat ascii 1.0\nelement vertex 2\nproperty double x\nproperty double y\nproperty double z\nend_header\n0 0 0\n1 2 3\n");

        var scene = PlyImporter.Import(ply, "cloud.ply", SceneBudget.Default, TestContext.Current.CancellationToken);

        var cloud = Assert.Single(scene.SplatClouds);
        Assert.Equal("/cloud/Points", cloud.PrimPath);
        Assert.False(scene.HasGaussianSplats);
        Assert.All(cloud.Opacities, o => Assert.Equal(1f, o));
    }

    [Fact]
    public void FaceIndexOutOfRange_IsRejected()
    {
        var ply = Encoding.ASCII.GetBytes("ply\nformat ascii 1.0\nelement vertex 3\nproperty float x\nproperty float y\nproperty float z\nelement face 1\nproperty list uchar int vertex_indices\nend_header\n0 0 0\n1 0 0\n0 1 0\n3 0 1 7\n");

        Assert.Throws<InvalidDataException>(() => PlyImporter.Import(ply, "bad.ply", SceneBudget.Default, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void SplatBudget_IsEnforced()
    {
        var budget = SceneBudget.Default with { MaxSplats = 3 };

        var ex = Assert.Throws<InvalidDataException>(() => PlyImporter.Import(Fixtures.PlySplats(4, 0), "big.ply", budget, TestContext.Current.CancellationToken));
        Assert.Contains("splat", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class StlImporterTests
{
    [Fact]
    public void AsciiCube_WeldsPositionsButKeepsSharpEdges()
    {
        var scene = StlImporter.Import(Fixtures.StlAsciiCube(), "cube.stl", SceneBudget.Default, TestContext.Current.CancellationToken);

        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal(36, mesh.Indices.Length);
        Assert.Equal(24, mesh.Positions.Length); // 8 corners x 3 faces each: 90° edges exceed the crease angle
        Assert.Equal(UpAxis.Z, scene.UpAxis);
        Assert.Equal(0.001, scene.MetersPerUnit);
        Assert.All(mesh.Normals!, n => Assert.Equal(1f, MathF.Abs(n.X) + MathF.Abs(n.Y) + MathF.Abs(n.Z), 4));
    }

    [Fact]
    public void BinaryCurvedStrip_SharesWeldedSmoothNormals()
    {
        var triangles = Fixtures.CurvedStrip();

        var scene = StlImporter.Import(Fixtures.StlBinary(triangles), "strip.stl", SceneBudget.Default, TestContext.Current.CancellationToken);

        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal(10, mesh.Positions.Length); // 5 x 2 grid points, all welded
        var inner = Array.FindIndex(mesh.Positions, p => p == new Vector3(2, 0, 0.2f));
        Assert.True(inner >= 0);
        Assert.True(mesh.Normals![inner].X < 0, "the smoothed normal leans against the curvature");
    }

    [Fact]
    public void TruncatedBinary_IsRejected()
    {
        var bytes = Fixtures.StlBinary(Fixtures.CubeTriangles());

        Assert.Throws<InvalidDataException>(() => StlImporter.Import(bytes[..200], "cut.stl", SceneBudget.Default, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0f)] // a flat cap: one shared vertex, one direction
    [InlineData(5f)] // a cone tip: one shared vertex, as many directions as slices
    public void FanAroundOneSharedVertex_ImportsInLinearTime(float tip)
    {
        const int Slices = 100_000;
        var triangles = new List<(Vector3 A, Vector3 B, Vector3 C)>(Slices);
        Vector3 Rim(int i) => new(10f * MathF.Cos(i % Slices * MathF.Tau / Slices), 10f * MathF.Sin(i % Slices * MathF.Tau / Slices), 0f);
        for (var i = 0; i < Slices; i++)
        {
            triangles.Add((new Vector3(0, 0, tip), Rim(i), Rim(i + 1)));
        }

        var data = Fixtures.StlBinary(triangles);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var scene = StlImporter.Import(data, "fan.stl", SceneBudget.Default, TestContext.Current.CancellationToken);

        // The quadratic version needed minutes. The limit leaves room for a throttled PC.
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"took {clock.Elapsed.TotalSeconds:F1} s");
        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal(Slices, mesh.TriangleCount);
        if (tip == 0f)
        {
            Assert.All(mesh.Normals!, n => Assert.Equal(1f, n.Z, 3));
        }
    }

    [Fact]
    public void Cancellation_StopsTheImport()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.ThrowsAny<OperationCanceledException>(() => StlImporter.Import(Fixtures.StlBinary(Fixtures.CubeTriangles()), "c.stl", SceneBudget.Default, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => PlyImporter.Import(Fixtures.PlySplats(4, 0), "c.ply", SceneBudget.Default, cancelled.Token));
        Assert.ThrowsAny<OperationCanceledException>(() => GltfImporter.Import(GltfBuilder.TexturedScene(false).ToGltf(), "c.gltf", null, SceneBudget.Default, cancelled.Token));
    }
}

public sealed class GltfImporterTests
{
    [Fact]
    public void Gltf_DataUris_ImportHierarchyMaterialTextureAndFlippedUvs()
    {
        var scene = GltfImporter.Import(GltfBuilder.TexturedScene(embedImageInBuffer: false).ToGltf(), "quad.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken);

        Assert.Equal("/quad", scene.DefaultPrimPath);
        Assert.Contains(scene.Nodes, n => n.Path == "/quad/Parent/Quad" && n.TypeName == "Xform");
        var mesh = Assert.Single(scene.Meshes);
        Assert.Equal("/quad/Parent/Quad/quad_mesh", mesh.PrimPath);
        Assert.Equal(new Vector2(0, 0), mesh.Uv0![0]);
        Assert.Equal(new Vector2(1, 1), mesh.Uv0[2]);
        Assert.True(mesh.DoubleSided);
        var material = Assert.Single(scene.Materials);
        Assert.Equal(mesh.Parts[0].MaterialPath, material.Path);
        Assert.Equal(new Vector3(0.5f, 0.25f, 1f), material.BaseColor);
        Assert.Equal(0.75f, material.Roughness);
        Assert.Equal(0.25f, material.OpacityThreshold, 5);
        Assert.NotNull(material.BaseColorTexture);
        Assert.Same(material.BaseColorTexture, material.OpacityTexture);
        Assert.Equal(TextureWrap.Clamp, material.BaseColorTexture!.WrapS);
        Assert.Equal(TextureWrap.Mirror, material.BaseColorTexture.WrapT);
        Assert.Equal(TextureColorSpace.Srgb, material.BaseColorTexture.SourceColorSpace);
        Assert.Equal(0x89, material.BaseColorTexture.LoadBytes().Span[0]);
    }

    [Fact]
    public void Glb_EmbeddedImage_CameraAndSampledAnimation()
    {
        var scene = GltfImporter.Import(GltfBuilder.TexturedScene(embedImageInBuffer: true).ToGlb(), "quad.glb", null, SceneBudget.Default, TestContext.Current.CancellationToken);

        var camera = Assert.Single(scene.Cameras);
        Assert.Equal("/quad/Parent/Eye/Camera", camera.Path);
        Assert.Equal(0.5, camera.VerticalFovRadians, 4);
        Assert.Equal(2.0, camera.FilmAspect, 4);
        Assert.Equal(0.1, camera.ClippingNear, 4);

        Assert.Equal(0, scene.StartTimeCode);
        Assert.Equal(24, scene.EndTimeCode);
        var transforms = new ImportedSceneTransforms(scene.Nodes);
        Assert.True(transforms.IsTimeVarying("/quad/Parent/Quad"));
        Assert.True(transforms.IsTimeVarying(scene.Meshes[0].PrimPath));
        Assert.False(transforms.IsTimeVarying("/quad/Parent"));
        var half = transforms.GetWorld(scene.Meshes[0].PrimPath, 12);
        Assert.Equal(5f, half.M41, 3);
        Assert.Equal(2f, half.M42, 3);
        Assert.Equal(2f, half.M11, 4);
        Assert.Equal(10f, transforms.GetWorld("/quad/Parent/Quad", 24).M41, 3);
    }

    [Fact]
    public void ExternalUris_RelativeLoadAbsoluteUncAndHttpAreRefused()
    {
        using var temp = new TempDirectory();
        var builder = GltfBuilder.TexturedScene(embedImageInBuffer: false);
        temp.Write("quad.bin", builder.Bin);
        builder.Root["images"] = new JsonArray(new JsonObject { ["uri"] = "http://example.invalid/texture.png" });
        var gltf = builder.ToGltf("quad.bin");

        var scene = GltfImporter.Import(gltf, "quad.gltf", temp.Path, SceneBudget.Default, TestContext.Current.CancellationToken);

        Assert.Single(scene.Meshes);
        Assert.Null(scene.Materials[0].BaseColorTexture);
        Assert.Contains(scene.Warnings, w => w.Contains("http://example.invalid", StringComparison.Ordinal));

        var unc = GltfBuilder.TexturedScene(embedImageInBuffer: false);
        _ = unc.ToGltf(@"\\server\share\quad.bin");
        var uncJson = Encoding.UTF8.GetBytes(unc.Root.ToJsonString());
        Assert.Throws<InvalidDataException>(() => GltfImporter.Import(uncJson, "unc.gltf", temp.Path, SceneBudget.Default, TestContext.Current.CancellationToken));
    }

    [Fact]
    public void UnsupportedRequiredExtension_IsReported()
    {
        var builder = GltfBuilder.TexturedScene(embedImageInBuffer: false);
        builder.Root["extensionsRequired"] = new JsonArray("KHR_draco_mesh_compression");

        var ex = Assert.Throws<NotSupportedException>(() => GltfImporter.Import(builder.ToGltf(), "draco.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken));
        Assert.Contains("KHR_draco_mesh_compression", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Factors_AreMultipliedIntoTheTextures()
    {
        var builder = GltfBuilder.TexturedScene(embedImageInBuffer: false);
        var json = builder.Root["materials"]![0]!;
        var pbr = json["pbrMetallicRoughness"]!;
        pbr["baseColorFactor"] = new JsonArray(0.5, 0.25, 1.0, 0.75);
        pbr["metallicFactor"] = 0.4;
        pbr["metallicRoughnessTexture"] = new JsonObject { ["index"] = 0 };
        json["emissiveTexture"] = new JsonObject { ["index"] = 0 };
        json["extensions"] = new JsonObject { ["KHR_materials_emissive_strength"] = new JsonObject { ["emissiveStrength"] = 10.0 } };

        var material = Assert.Single(GltfImporter.Import(builder.ToGltf(), "tint.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken).Materials);

        Assert.Equal(new Vector4(0.5f, 0.25f, 1f, 0.75f), material.BaseColorTexture!.Scale);
        Assert.Equal(new Vector4(1f, 0.75f, 0.4f, 1f), material.MetallicRoughnessTexture!.Scale);
        Assert.Equal(1f, material.EmissiveTexture!.Scale.X, 4);
        Assert.Equal(3f, material.EmissiveTexture.Scale.Z, 4);
        Assert.Equal(TextureChannel.Alpha, material.OpacityChannel);
        Assert.Same(material.MetallicRoughnessTexture, material.EffectiveRoughnessTexture);
        Assert.Equal(TextureChannel.Green, material.EffectiveRoughnessChannel);
        Assert.Equal(TextureChannel.Blue, material.EffectiveMetallicChannel);
    }

    [Fact]
    public void ManyPrimitivesOverOneVertexBuffer_KeepOnlyTheirOwnVertices()
    {
        // 400 one-triangle primitives over a 5.5-million-vertex accessor without data: a 20 KB file that needed 50 GB.
        var primitives = new JsonArray();
        for (var i = 0; i < 400; i++)
        {
            primitives.Add(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = 0, ["NORMAL"] = 0 }, ["indices"] = 1 });
        }

        var builder = new GltfBuilder();
        var indices = builder.AddIndices([0, 1, 2]);
        Assert.Equal(0, indices);
        builder.Root["scenes"] = new JsonArray(new JsonObject { ["nodes"] = new JsonArray(0) });
        builder.Root["nodes"] = new JsonArray(new JsonObject { ["mesh"] = 0 });
        builder.Root["meshes"] = new JsonArray(new JsonObject { ["primitives"] = primitives });
        var json = JsonNode.Parse(builder.ToGltf())!;
        json["accessors"]!.AsArray().Insert(0, new JsonObject { ["componentType"] = 5126, ["count"] = 5_500_000, ["type"] = "VEC3" });
        var before = GC.GetTotalAllocatedBytes(precise: true);

        var scene = GltfImporter.Import(Encoding.UTF8.GetBytes(json.ToJsonString()), "bomb.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken);

        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - before < 1L << 30, "the shared accessor was decoded more than once");
        Assert.Equal(400, scene.Meshes.Count);
        Assert.All(scene.Meshes, m => Assert.Equal(3, m.Positions.Length));
    }

    [Fact]
    public void AccessorsWithoutData_AreBounded()
    {
        var accessors = new JsonArray();
        var primitives = new JsonArray();
        for (var i = 0; i < 40; i++)
        {
            accessors.Add(new JsonObject { ["componentType"] = 5126, ["count"] = 5_500_000, ["type"] = "VEC3" });
            primitives.Add(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = i } });
        }

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["nodes"] = new JsonArray(new JsonObject { ["mesh"] = 0 }),
            ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = primitives }),
            ["accessors"] = accessors,
        };

        var ex = Assert.Throws<InvalidDataException>(() => GltfImporter.Import(Encoding.UTF8.GetBytes(root.ToJsonString()), "zeros.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken));
        Assert.Contains("too large", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void VertexBudget_SkipsTheRemainingMeshes()
    {
        var builder = GltfBuilder.TexturedScene(embedImageInBuffer: false);
        var primitive = builder.Root["meshes"]![0]!["primitives"]![0]!;
        builder.Root["meshes"]![0]!["primitives"] = new JsonArray(primitive.DeepClone(), primitive.DeepClone(), primitive.DeepClone());

        var scene = GltfImporter.Import(builder.ToGltf(), "many.gltf", null, SceneBudget.Default with { MaxVertices = 8 }, TestContext.Current.CancellationToken);

        Assert.Equal(2, scene.Meshes.Count);
        Assert.Contains(scene.Warnings, w => w.Contains("vertices", StringComparison.Ordinal));
    }

    [Fact]
    public void Indices_AboveTwoToThe24_AreExact()
    {
        // The last three vertices of a 16,777,220-vertex buffer; read through float they would collapse onto one vertex.
        const int Count = 16_777_220;
        var bin = new byte[(Count * 3) + 12];
        for (var v = 0; v < 3; v++)
        {
            bin[((Count - 3 + v) * 3) + v] = 1; // three unsigned-byte unit axes
            BitConverter.TryWriteBytes(bin.AsSpan((Count * 3) + (v * 4)), Count - 3 + v);
        }

        var root = new JsonObject
        {
            ["asset"] = new JsonObject { ["version"] = "2.0" },
            ["nodes"] = new JsonArray(new JsonObject { ["mesh"] = 0 }),
            ["meshes"] = new JsonArray(new JsonObject { ["primitives"] = new JsonArray(new JsonObject { ["attributes"] = new JsonObject { ["POSITION"] = 0 }, ["indices"] = 1 }) }),
            ["buffers"] = new JsonArray(new JsonObject { ["byteLength"] = bin.Length, ["uri"] = "big.bin" }),
            ["bufferViews"] = new JsonArray(
                new JsonObject { ["buffer"] = 0, ["byteLength"] = Count * 3 },
                new JsonObject { ["buffer"] = 0, ["byteOffset"] = Count * 3, ["byteLength"] = 12 }),
            ["accessors"] = new JsonArray(
                new JsonObject { ["bufferView"] = 0, ["componentType"] = 5121, ["count"] = Count, ["type"] = "VEC3" },
                new JsonObject { ["bufferView"] = 1, ["componentType"] = 5125, ["count"] = 3, ["type"] = "SCALAR" }),
        };
        using var temp = new TempDirectory();
        temp.Write("big.bin", bin);

        var mesh = Assert.Single(GltfImporter.Import(Encoding.UTF8.GetBytes(root.ToJsonString()), "big.gltf", temp.Path, SceneBudget.Default, TestContext.Current.CancellationToken).Meshes);

        Assert.Equal([Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ], mesh.Positions);
    }

    [Fact]
    public void AccessorOutsideItsBufferView_IsRejected()
    {
        var builder = GltfBuilder.TexturedScene(embedImageInBuffer: false);
        var bytes = builder.ToGltf();
        var json = JsonNode.Parse(bytes)!;
        json["accessors"]![0]!["count"] = 4000;

        Assert.Throws<InvalidDataException>(() => GltfImporter.Import(Encoding.UTF8.GetBytes(json.ToJsonString()), "bad.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken));
    }
}

public sealed class ImporterFuzzTests
{
    public static TheoryData<string> Inputs => ["ply-ascii", "ply-splat", "ply-be", "stl-ascii", "stl-binary", "gltf", "glb"];

    [Theory]
    [MemberData(nameof(Inputs))]
    public void TruncatedInputs_FailOnlyWithInvalidData(string kind)
    {
        var bytes = Input(kind);
        var step = Math.Max(1, bytes.Length / 97);
        for (var length = 0; length < bytes.Length; length += step)
        {
            AssertParsesOrRejects(kind, bytes[..length]);
        }
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void GarbledInputs_FailOnlyWithInvalidData(string kind)
    {
        var original = Input(kind);
        var random = new Random(1234 + kind.Length);
        for (var round = 0; round < 150; round++)
        {
            var bytes = (byte[])original.Clone();
            var flips = 1 + random.Next(8);
            for (var f = 0; f < flips; f++)
            {
                bytes[random.Next(bytes.Length)] = (byte)random.Next(256);
            }

            AssertParsesOrRejects(kind, bytes);
        }
    }

    private static byte[] Input(string kind) => kind switch
    {
        "ply-ascii" => Fixtures.PlyAsciiMesh(),
        "ply-splat" => Fixtures.PlySplats(3, 1),
        "ply-be" => Fixtures.PlyBinaryBigEndianTriangle(),
        "stl-ascii" => Fixtures.StlAsciiCube(),
        "stl-binary" => Fixtures.StlBinary(Fixtures.CubeTriangles()),
        "gltf" => GltfBuilder.TexturedScene(false).ToGltf(),
        _ => GltfBuilder.TexturedScene(true).ToGlb(),
    };

    private static void AssertParsesOrRejects(string kind, byte[] bytes)
    {
        try
        {
            var scene = kind switch
            {
                _ when kind.StartsWith("ply", StringComparison.Ordinal) => PlyImporter.Import(bytes, "f.ply", SceneBudget.Default, TestContext.Current.CancellationToken),
                _ when kind.StartsWith("stl", StringComparison.Ordinal) => StlImporter.Import(bytes, "f.stl", SceneBudget.Default, TestContext.Current.CancellationToken),
                _ => GltfImporter.Import(bytes, "f.gltf", null, SceneBudget.Default, TestContext.Current.CancellationToken),
            };
            _ = ImportConversion.ToSnapshot(scene, 1);
        }
        catch (InvalidDataException)
        {
        }
        catch (NotSupportedException)
        {
        }
    }
}
