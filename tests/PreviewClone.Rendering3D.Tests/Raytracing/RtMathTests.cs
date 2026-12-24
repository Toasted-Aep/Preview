using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Rendering3D.Raytracing;

namespace PreviewClone.Rendering3D.Tests.Raytracing;

/// <summary>CPU-side maths shared by both path tracers: the GGX albedo table, dielectric optics, environment sampling, SAH BVH.</summary>
public sealed class RtMathTests
{
    [Fact]
    public void SpecularAlbedoLut_MatchesBruteForceQuadrature_AndASmoothMirrorKeepsAllEnergy()
    {
        // Cell centres, so Lookup returns raw table entries (no interpolation error in the comparison).
        float[] cosines = [6.5f / 32f, 16.5f / 32f, 28.5f / 32f];
        float[] roughnesses = [9.5f / 32f, 19.5f / 32f, 31.5f / 32f];
        foreach (var roughness in roughnesses)
        {
            foreach (var nov in cosines)
            {
                var (a, b) = IntegrateSpecularAlbedo(nov, roughness * roughness);
                var lut = SpecularAlbedoLut.Lookup(nov, roughness);
                Assert.True(MathF.Abs(lut.X - a) < 0.01f + (0.02f * a), $"A(nov {nov}, roughness {roughness}): LUT {lut.X} vs {a}");
                Assert.True(MathF.Abs(lut.Y - b) < 0.005f + (0.03f * b), $"B(nov {nov}, roughness {roughness}): LUT {lut.Y} vs {b}");
            }
        }

        // A near-mirror with F0 = 1 reflects everything; a rough one loses energy to multiple scattering.
        Assert.Equal(1f, SpecularAlbedoLut.Albedo(Vector3.One, 0.7f, Ggx.MinRoughness).X, 0.02f);
        Assert.True(SpecularAlbedoLut.Albedo(Vector3.One, 0.7f, 1f).X < 0.9f);
    }

    [Fact]
    public void DielectricOptics_FollowFresnelSnellAndTotalInternalReflection()
    {
        // Normal incidence on glass: ((1 - 1.5) / (1 + 1.5))² = 0.04 from either side.
        Assert.Equal(0.04f, Ggx.FresnelDielectric(1f, 1f / 1.5f), 0.0005f);
        Assert.Equal(0.04f, Ggx.FresnelDielectric(1f, 1.5f), 0.0005f);

        // Grazing incidence reflects everything; beyond the critical angle (41.8° inside glass) reflection is total.
        Assert.Equal(1f, Ggx.FresnelDielectric(0f, 1f / 1.5f), 0.001f);
        var beyondCritical = MathF.Cos(45f * MathF.PI / 180f);
        Assert.Equal(1f, Ggx.FresnelDielectric(beyondCritical, 1.5f));
        Assert.False(Ggx.Refract(Vector3.Normalize(new Vector3(1, -1, 0)), Vector3.UnitY, 1.5f, out _));

        // Snell: 30° in air bends to asin(sin 30° / 1.5) in glass.
        var incident = new Vector3(MathF.Sin(MathF.PI / 6f), -MathF.Cos(MathF.PI / 6f), 0f);
        Assert.True(Ggx.Refract(incident, Vector3.UnitY, 1f / 1.5f, out var transmitted));
        Assert.Equal(1f, transmitted.Length(), 1e-4f);
        Assert.Equal(MathF.Sin(MathF.PI / 6f) / 1.5f, transmitted.X, 1e-4f);
        Assert.True(transmitted.Y < 0f);

        // The mirror direction keeps the tangential component and flips the normal one.
        Assert.Equal(new Vector3(incident.X, -incident.Y, 0f), Ggx.Reflect(incident, Vector3.UnitY));
    }

    [Theory]
    [InlineData(EnvironmentPreset.Studio)]
    [InlineData(EnvironmentPreset.Outdoor)]
    public void EnvironmentSampling_DensityMatchesPdf_AndTheEstimatorIntegratesTheRadiance(EnvironmentPreset preset)
    {
        var distribution = EnvironmentDistribution.Get(preset, new Vector3(0.05f));
        Assert.True(distribution.Total > 0f);

        // Reference: the piecewise-constant map integrated exactly over each texel's solid angle.
        var reference = Vector3.Zero;
        for (var j = 0; j < EnvironmentDistribution.Height; j++)
        {
            var cos0 = MathF.Cos(j * MathF.PI / EnvironmentDistribution.Height);
            var cos1 = MathF.Cos((j + 1) * MathF.PI / EnvironmentDistribution.Height);
            var solidAngle = 2f * MathF.PI / EnvironmentDistribution.Width * (cos0 - cos1);
            for (var i = 0; i < EnvironmentDistribution.Width; i++)
            {
                var texel = distribution.Radiance[(j * EnvironmentDistribution.Width) + i];
                reference += new Vector3(texel.X, texel.Y, texel.Z) * solidAngle;
            }
        }

        const int Samples = 65536;
        var estimate = Vector3.Zero;
        var mismatches = 0;
        var random = new PcgRandom(7u, 11u);
        for (var s = 0; s < Samples; s++)
        {
            var (direction, radiance, pdf) = distribution.Sample(random.Next(), random.Next());
            Assert.Equal(1f, direction.Length(), 1e-3f);
            if (pdf <= 0f)
            {
                continue;
            }

            estimate += radiance / pdf;
            if (MathF.Abs(distribution.Pdf(direction) - pdf) > 1e-3f * pdf)
            {
                mismatches++; // Only samples landing exactly on a texel border may disagree.
            }
        }

        estimate /= Samples;
        Assert.True(mismatches < Samples / 100, $"{mismatches} samples disagree with Pdf()");
        Assert.True(Vector3.Distance(estimate, reference) < 0.01f * reference.Length(), $"{preset}: estimate {estimate} vs {reference}");

        // UV mapping round trip.
        var d = Vector3.Normalize(new Vector3(0.3f, -0.4f, 0.8f));
        var uv = EnvironmentDistribution.DirectionToUv(d);
        Assert.True(Vector3.Distance(d, EnvironmentDistribution.UvToDirection(uv.X, uv.Y)) < 1e-4f);
    }

    [Fact]
    public void CpuBvh_ClosestHits_MatchBruteForce()
    {
        var random = new Random(1234);
        const int Triangles = 3000;
        var p0 = new Vector3[Triangles];
        var p1 = new Vector3[Triangles];
        var p2 = new Vector3[Triangles];
        for (var i = 0; i < Triangles; i++)
        {
            var centre = RandomVector(random, 5f);
            p0[i] = centre + RandomVector(random, 0.4f);
            p1[i] = centre + RandomVector(random, 0.4f);
            p2[i] = centre + RandomVector(random, 0.4f);
        }

        var bvh = new CpuBvh(p0, p1, p2);
        Assert.Equal(Triangles, bvh.Order.Length);
        Assert.True(bvh.NodeCount < 2 * Triangles);

        var hits = 0;
        for (var r = 0; r < 1000; r++)
        {
            var origin = RandomVector(random, 8f);
            var direction = Vector3.Normalize(RandomVector(random, 1f) - (origin * 0.1f));
            var expected = (Triangle: -1, T: float.MaxValue);
            for (var i = 0; i < Triangles; i++)
            {
                if (Intersect(origin, direction, p0[i], p1[i], p2[i]) is { } t && t < expected.T)
                {
                    expected = (i, t);
                }
            }

            var visitor = new ClosestHit(p0, p1, p2, origin, direction);
            bvh.Traverse(origin, direction, float.MaxValue, ref visitor);
            Assert.Equal(expected.Triangle, visitor.Triangle);
            if (expected.Triangle >= 0)
            {
                hits++;
                Assert.Equal(expected.T, visitor.T, 1e-4f);
            }
        }

        Assert.True(hits > 100, $"only {hits} rays hit; the scene does not exercise the hierarchy");

        // An empty hierarchy visits nothing.
        var none = new ClosestHit([], [], [], Vector3.Zero, Vector3.UnitZ);
        new CpuBvh([], [], []).Traverse(Vector3.Zero, Vector3.UnitZ, float.MaxValue, ref none);
        Assert.Equal(-1, none.Triangle);
    }

    /// <summary>(A, B) of the albedo table by midpoint quadrature over the half-vector hemisphere.</summary>
    private static (float A, float B) IntegrateSpecularAlbedo(float nov, float alpha)
    {
        const int ThetaSteps = 4000;
        const int PhiSteps = 512;
        var v = new Vector3(MathF.Sqrt(1f - (nov * nov)), 0f, nov);
        var rows = new (double A, double B)[ThetaSteps];
        Parallel.For(0, ThetaSteps, k =>
        {
            // θ = (π/2)·s² concentrates the steps near the normal, where a smooth lobe's density lives.
            var s = (k + 0.5) / ThetaSteps;
            var theta = 0.5 * Math.PI * s * s;
            var dTheta = Math.PI * s / ThetaSteps;
            var sinTheta = Math.Sin(theta);
            var cosTheta = Math.Cos(theta);
            var d = Ggx.D((float)cosTheta, alpha);
            double a = 0, b = 0;
            for (var p = 0; p < PhiSteps; p++)
            {
                var phi = 2.0 * Math.PI * (p + 0.5) / PhiSteps;
                var h = new Vector3((float)(sinTheta * Math.Cos(phi)), (float)(sinTheta * Math.Sin(phi)), (float)cosTheta);
                var voh = Vector3.Dot(v, h);
                if (voh <= 0f)
                {
                    continue;
                }

                var nol = (2f * voh * h.Z) - v.Z;
                if (nol <= 0f)
                {
                    continue;
                }

                // dω_l = 4·(v·h)·dω_h, so f·cos θ_l·dω_l = D·G2·(v·h) / (n·v)·dω_h (with F factored out).
                var value = d * Ggx.G2(nov, nol, alpha) * voh / nov;
                var fc = Math.Pow(1.0 - voh, 5.0);
                a += (1.0 - fc) * value;
                b += fc * value;
            }

            var weight = sinTheta * dTheta * (2.0 * Math.PI / PhiSteps);
            rows[k] = (a * weight, b * weight);
        });

        return ((float)rows.Sum(r => r.A), (float)rows.Sum(r => r.B));
    }

    private static Vector3 RandomVector(Random random, float extent)
        => new((float)((random.NextDouble() * 2.0) - 1.0) * extent, (float)((random.NextDouble() * 2.0) - 1.0) * extent, (float)((random.NextDouble() * 2.0) - 1.0) * extent);

    /// <summary>Möller–Trumbore ray/triangle intersection (both faces).</summary>
    private static float? Intersect(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c)
    {
        var e1 = b - a;
        var e2 = c - a;
        var p = Vector3.Cross(direction, e2);
        var det = Vector3.Dot(e1, p);
        if (MathF.Abs(det) < 1e-12f)
        {
            return null;
        }

        var inv = 1f / det;
        var s = origin - a;
        var u = Vector3.Dot(s, p) * inv;
        if (u < 0f || u > 1f)
        {
            return null;
        }

        var q = Vector3.Cross(s, e1);
        var w = Vector3.Dot(direction, q) * inv;
        if (w < 0f || u + w > 1f)
        {
            return null;
        }

        var t = Vector3.Dot(e2, q) * inv;
        return t > 1e-6f ? t : null;
    }

    private struct ClosestHit(Vector3[] p0, Vector3[] p1, Vector3[] p2, Vector3 origin, Vector3 direction) : ITriangleVisitor
    {
        public int Triangle { get; private set; } = -1;

        public float T { get; private set; } = float.MaxValue;

        public float Visit(int triangle, float tMax)
        {
            if (Intersect(origin, direction, p0[triangle], p1[triangle], p2[triangle]) is { } t && t < tMax)
            {
                Triangle = triangle;
                T = t;
                return t;
            }

            return tMax;
        }
    }
}
