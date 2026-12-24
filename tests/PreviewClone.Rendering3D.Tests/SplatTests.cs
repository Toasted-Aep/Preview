using System.Numerics;
using System.Runtime.InteropServices;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Internal;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering3D.Tests;

/// <summary>Gaussian splats on WARP: our GPU radix sort, the projection compute pass and the rendered falloff (M4-DESIGN §5).</summary>
[Collection(WarpCollection.Name)]
public sealed class SplatTests(WarpFixture fixture)
{
    private static readonly CameraState Front = TestScenes.Camera(new Vector3(0, 0, 4), Vector3.Zero);

    [Fact]
    public void RadixSort_SortsAMillionKeysLikeAStableCpuSort()
    {
        const int count = 1_000_003; // not a multiple of the 256-key tile
        var shared = fixture.RequireProvider().SharedDevice;
        using var context = new GpuContext(shared.Device, shared.DirectQueue, shared.Generation, shared.IsWarp);
        using var sort = new GpuRadixSort(context, count);
        var random = new Random(1234);
        var keys = new uint[count];
        var values = new uint[count];
        for (var i = 0; i < count; i++)
        {
            // Half full-range keys, half from a tiny range so that stability is exercised.
            keys[i] = i % 2 == 0 ? (uint)random.NextInt64(0, 1L << 32) : (uint)random.Next(0, 64) << 24;
            values[i] = (uint)i;
        }

        context.WriteBuffer<uint>(sort.Keys, keys, ResourceStates.UnorderedAccess);
        context.WriteBuffer<uint>(sort.Values, values, ResourceStates.UnorderedAccess);
        var list = context.BeginImmediate();
        sort.Sort(list, count);
        context.ExecuteImmediate();
        var sortedKeys = MemoryMarshal.Cast<byte, uint>(context.ReadBuffer(sort.Keys, count * 4, ResourceStates.UnorderedAccess)).ToArray();
        var sortedValues = MemoryMarshal.Cast<byte, uint>(context.ReadBuffer(sort.Values, count * 4, ResourceStates.UnorderedAccess)).ToArray();

        var expected = Enumerable.Range(0, count).OrderBy(i => keys[i]).ToArray(); // LINQ OrderBy is stable
        for (var i = 0; i < count; i++)
        {
            if (sortedValues[i] != (uint)expected[i] || sortedKeys[i] != keys[expected[i]])
            {
                Assert.Fail($"Mismatch at {i}: got key {sortedKeys[i]:X8} value {sortedValues[i]}, expected key {keys[expected[i]]:X8} value {expected[i]}.");
            }
        }
    }

    [Fact]
    public void Projection_MatchesSplatMath_AndSortsBackToFront()
    {
        const int width = 160;
        const int height = 120;
        var cloud = RandomCloud(48, 3, seed: 7, behindCamera: true);
        var world = Matrix4x4.CreateScale(1.5f) * Matrix4x4.CreateRotationY(0.4f) * Matrix4x4.CreateTranslation(0.1f, -0.05f, 0.2f);
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(splats: [cloud], world: new Dictionary<string, Matrix4x4> { [cloud.PrimPath] = world }));

        TestScenes.RenderLinear(renderer, Front, width, height);
        var scene = renderer.GpuScene!;
        var splats = scene.Splats;
        Assert.Equal(cloud.Count, splats.Total);
        var projected = MemoryMarshal.Cast<byte, ProjectedSplat>(scene.Context.ReadBuffer(splats.Projected!, cloud.Count * SplatRenderer.ProjectedStride, ResourceStates.UnorderedAccess)).ToArray();
        var order = MemoryMarshal.Cast<byte, uint>(scene.Context.ReadBuffer(splats.Sort!.Values, cloud.Count * 4, ResourceStates.UnorderedAccess)).ToArray();

        var view = Front.GetViewMatrix();
        var projection = Front.GetProjectionMatrix(width / (float)height);
        var viewProjection = view * projection;
        Matrix4x4.Invert(world, out var localFromWorld);
        float fx = projection.M11 * width * 0.5f, fy = projection.M22 * height * 0.5f;
        var culled = 0;
        for (var i = 0; i < cloud.Count; i++)
        {
            var p = projected[i];
            var wp = Vector3.Transform(cloud.Positions[i], world);
            var vp = Vector3.Transform(wp, view);
            if (-vp.Z <= 0f)
            {
                Assert.Equal(0f, p.Radius);
                culled++;
                continue;
            }

            var clip = Vector4.Transform(new Vector4(wp, 1f), viewProjection);
            var ndc = new Vector3(clip.X, clip.Y, clip.Z) / clip.W;
            var sigma = WorldCovariance(SplatMath.Covariance3D(cloud.Scales[i], cloud.Rotations[i]), world);
            var cov = SplatMath.ProjectCovariance(sigma, view, vp, fx, fy, 1f / projection.M11, 1f / projection.M22);
            var conic = cov.Conic;
            var direction = Vector3.Normalize(Vector3.TransformNormal(Vector3.Normalize(wp - Front.Position), localFromWorld));
            var color = SplatMath.EvaluateSh(cloud.ShDegree, cloud.GetShCoefficients(i), direction);

            Assert.Equal((ndc.X * 0.5f + 0.5f) * width, p.Center.X, 0.01f);
            Assert.Equal((0.5f - (ndc.Y * 0.5f)) * height, p.Center.Y, 0.01f);
            Assert.Equal(ndc.Z, p.DepthNdc, 1e-5f);
            Assert.Equal(conic.A, p.Conic.X, MathF.Abs(conic.A) * 2e-3f + 1e-6f);
            Assert.Equal(conic.B, p.Conic.Y, MathF.Abs(conic.A) * 2e-3f + 1e-6f);
            Assert.Equal(conic.C, p.Conic.Z, MathF.Abs(conic.C) * 2e-3f + 1e-6f);
            Assert.Equal(cloud.Opacities[i], p.Conic.W, 1e-6f);
            Assert.InRange(p.Radius, cov.Radius3Sigma - 1f, cov.Radius3Sigma + 1f);
            Assert.Equal(color.X, p.Color.X, 5e-3f);
            Assert.Equal(color.Y, p.Color.Y, 5e-3f);
            Assert.Equal(color.Z, p.Color.Z, 5e-3f);
        }

        Assert.Equal(1, culled);

        // Back to front: view depth never increases along the sorted order; culled splats come last.
        var previous = float.PositiveInfinity;
        for (var k = 0; k < cloud.Count - culled; k++)
        {
            var depth = -Vector3.Transform(Vector3.Transform(cloud.Positions[order[k]], world), view).Z;
            Assert.True(depth <= previous + 1e-5f, $"Sorted position {k} is nearer than its predecessor.");
            previous = depth;
        }

        Assert.Equal(0f, projected[order[^1]].Radius);
    }

    [Fact]
    public void RenderedGaussian_MatchesTheAnalyticFalloff()
    {
        const float scale = 0.1f;
        const float opacity = 0.8f;
        var dc = 0.5f / SplatMath.ShC0; // colour 1
        var cloud = new SceneSplatCloud("/World/Splat", [Vector3.Zero], [new Vector3(scale)], [Quaternion.Identity], [opacity], 0, [dc, dc, dc]);
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot(splats: [cloud]));

        var image = TestScenes.RenderLinear(renderer, Front, 128, 128, transparent: true);
        TestScenes.SaveArtifact(image, "splat-gaussian");

        var focal = 64f / MathF.Tan(20f * MathF.PI / 180f);
        var variance = MathF.Pow(focal * scale / 4f, 2f) + SplatMath.DefaultLowPassPixels2;
        for (var x = 50; x <= 78; x++)
        {
            // Pixel centres of row 63 sit half a pixel above the projected centre (64, 64).
            float dx = x + 0.5f - 64f, dy = -0.5f;
            var expected = opacity * MathF.Exp(-0.5f * ((dx * dx) + (dy * dy)) / variance);
            expected = expected < SplatMath.MinAlpha ? 0f : expected;
            var pixel = TestScenes.Pixel(image, x, 63);
            Assert.Equal(expected, pixel.W, 0.01f);
            Assert.Equal(pixel.W, pixel.X, 0.01f);
        }
    }

    [Fact]
    public void Splats_AreDepthTestedAgainstTheOpaqueScene()
    {
        var dc = 0.5f / SplatMath.ShC0;
        var cloud = new SceneSplatCloud("/World/Splat", [new Vector3(0, 0, -0.5f)], [new Vector3(0.3f)], [Quaternion.Identity], [1f], 0, [dc, dc, dc]);
        var wall = new SceneMesh("/World/Wall", [new(0, -1, 0), new(1, -1, 0), new(1, 1, 0), new(0, 1, 0)], [0, 1, 2, 0, 2, 3]);
        using var renderer = new D3D12Scene3DRenderer(fixture.RequireProvider());
        renderer.SetScene(TestScenes.Snapshot([wall], [PbrRenderTests.Emitter("/Looks/Blue", new Vector3(0, 0, 1), 1f)], PbrRenderTests.Bind("/World/Wall", "/Looks/Blue"), splats: [cloud]));

        var image = TestScenes.RenderLinear(renderer, Front, 64, 64, EnvironmentPreset.StageLights, transparent: true);

        var hidden = TestScenes.Pixel(image, 36, 32);
        var visible = TestScenes.Pixel(image, 27, 32);
        Assert.True(hidden.Z > 0.9f && hidden.X < 0.05f, $"The splat behind the wall leaked through: {hidden}.");
        Assert.True(visible.W > 0.5f && visible.X > 0.5f, $"The unoccluded splat half is missing: {visible}.");
    }

    internal static SceneSplatCloud RandomCloud(int count, int degree, int seed, bool behindCamera = false)
    {
        var random = new Random(seed);
        var positions = new Vector3[count];
        var scales = new Vector3[count];
        var rotations = new Quaternion[count];
        var opacities = new float[count];
        var coefficients = new float[count * SplatMath.ShCoefficientCount(degree) * 3];
        for (var i = 0; i < count; i++)
        {
            positions[i] = new Vector3(Next(-0.6f, 0.6f), Next(-0.45f, 0.45f), Next(-0.6f, 0.6f));
            scales[i] = new Vector3(Next(0.01f, 0.12f), Next(0.01f, 0.12f), Next(0.01f, 0.12f));
            rotations[i] = Quaternion.Normalize(new Quaternion(Next(-1, 1), Next(-1, 1), Next(-1, 1), Next(-1, 1)));
            opacities[i] = Next(0.2f, 1f);
        }

        for (var k = 0; k < coefficients.Length; k++)
        {
            coefficients[k] = Next(-0.3f, 0.3f);
        }

        if (behindCamera)
        {
            positions[count - 1] = new Vector3(0, 0, 10);
        }

        return new SceneSplatCloud("/World/Splats", positions, scales, rotations, opacities, degree, coefficients);

        float Next(float min, float max) => min + ((float)random.NextDouble() * (max - min));
    }

    private static SymmetricMatrix3 WorldCovariance(SymmetricMatrix3 local, Matrix4x4 world)
    {
        // Row vectors: x_world = x_local · M, so Σ_world = Mᵀ Σ M.
        float[,] s = { { local.XX, local.XY, local.XZ }, { local.XY, local.YY, local.YZ }, { local.XZ, local.YZ, local.ZZ } };
        float[,] m = { { world.M11, world.M12, world.M13 }, { world.M21, world.M22, world.M23 }, { world.M31, world.M32, world.M33 } };
        var r = new float[3, 3];
        for (var i = 0; i < 3; i++)
        {
            for (var j = 0; j < 3; j++)
            {
                for (var a = 0; a < 3; a++)
                {
                    for (var b = 0; b < 3; b++)
                    {
                        r[i, j] += m[a, i] * s[a, b] * m[b, j];
                    }
                }
            }
        }

        return new SymmetricMatrix3(r[0, 0], r[0, 1], r[0, 2], r[1, 1], r[1, 2], r[2, 2]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProjectedSplat
    {
        public Vector2 Center;
        public float DepthNdc;
        public float Radius;
        public Vector4 Conic;
        public Vector4 Color;
    }
}
