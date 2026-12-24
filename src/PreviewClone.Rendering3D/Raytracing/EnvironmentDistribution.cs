using System.Collections.Concurrent;
using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Rendering3D.Internal;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>
/// The path tracers' environment: the procedural preset of the forward renderer (a C# port of
/// <c>EnvironmentRadiance</c> in Environment.hlsl) plus the dome lights' radiance, tabulated as a
/// <see cref="Width"/>×<see cref="Height"/> equirectangular map (environment space, Y up) with the marginal and conditional
/// CDFs of <c>luminance · sin θ</c> for importance sampling. Lighting lookups are piecewise constant (so the sampling
/// density is exact); the directly visible background is bilinear.
/// </summary>
internal sealed class EnvironmentDistribution
{
    /// <summary>The map width (longitude).</summary>
    public const int Width = 512;

    /// <summary>The map height (latitude, row 0 = +Y).</summary>
    public const int Height = 256;

    private static readonly ConcurrentDictionary<(EnvironmentPreset, Vector3), EnvironmentDistribution> s_cache = new();

    private EnvironmentDistribution(Vector4[] radiance, float[] cdf, float total)
    {
        Radiance = radiance;
        Cdf = cdf;
        Total = total;
    }

    /// <summary>Gets the radiance texels (rgb, w = 0), row-major from the +Y pole.</summary>
    public Vector4[] Radiance { get; }

    /// <summary>Gets the marginal CDF (<see cref="Height"/> + 1 values) followed by one conditional CDF (<see cref="Width"/> + 1 values) per row.</summary>
    public float[] Cdf { get; }

    /// <summary>Gets the sum of <c>luminance · sin θ</c> (0 for a black environment, which is then never sampled).</summary>
    public float Total { get; }

    /// <summary>Gets the distribution of a preset with an added uniform radiance and the textured domes (cached).</summary>
    public static EnvironmentDistribution Get(EnvironmentPreset preset, Vector3 ambient, DomeEnvironment? domes = null)
    {
        if (domes is not null)
        {
            return domes.Distribution(preset, ambient);
        }

        if (s_cache.Count > 16)
        {
            s_cache.Clear();
        }

        return s_cache.GetOrAdd((preset, ambient), static key => Build(key.Item1, key.Item2, null));
    }

    /// <summary>The radiance of a preset in an environment-space direction (port of Environment.hlsl).</summary>
    public static Vector3 PresetRadiance(Vector3 d, EnvironmentPreset preset)
    {
        var h = d.Y;
        switch (preset)
        {
            case EnvironmentPreset.Studio:
                var c = h < 0f
                    ? Lerp(0.30f, 0.07f, SmoothStep(0f, -0.4f, h))
                    : Lerp(0.30f, 0.52f, SmoothStep(0f, 0.8f, h));
                var studio = new Vector3(c);
                studio += new Vector3(Softbox(d, new Vector3(0.85f, 0.30f, 0.45f), 0.93f, 2.0f));
                studio += new Vector3(Softbox(d, new Vector3(-0.15f, 0.55f, -0.82f), 0.96f, 3.0f));
                studio += new Vector3(Softbox(d, new Vector3(0f, 1f, 0f), 0.85f, 1.0f));
                return studio;
            case EnvironmentPreset.Neutral:
                return Vector3.One;
            case EnvironmentPreset.Outdoor:
                var zenith = new Vector3(0.18f, 0.32f, 0.75f);
                var horizon = new Vector3(0.80f, 0.86f, 0.98f) * 1.1f;
                var ground = new Vector3(0.22f, 0.20f, 0.17f);
                var sky = Vector3.Lerp(horizon, zenith, MathF.Sqrt(Math.Clamp(h, 0f, 1f)));
                var outdoor = Vector3.Lerp(sky, ground, SmoothStep(0f, -0.05f, h));
                var sun = Vector3.Normalize(new Vector3(0.45f, 0.70f, 0.55f));
                outdoor += new Vector3(1.0f, 0.85f, 0.6f) * 3.0f * MathF.Pow(Math.Clamp(Vector3.Dot(d, sun), 0f, 1f), 64f) * (h >= 0f ? 1f : 0f);
                return outdoor;
            default:
                return new Vector3(0.025f);
        }
    }

    /// <summary>Maps an environment-space direction to equirectangular coordinates in [0, 1]².</summary>
    public static Vector2 DirectionToUv(Vector3 d)
    {
        var u = (MathF.Atan2(d.X, -d.Z) + MathF.PI) / (2f * MathF.PI);
        var v = MathF.Acos(Math.Clamp(d.Y, -1f, 1f)) / MathF.PI;
        return new Vector2(u, v);
    }

    /// <summary>Maps equirectangular coordinates to an environment-space direction.</summary>
    public static Vector3 UvToDirection(float u, float v)
    {
        var theta = v * MathF.PI;
        var phi = (u * 2f * MathF.PI) - MathF.PI;
        var sinTheta = MathF.Sin(theta);
        return new Vector3(sinTheta * MathF.Sin(phi), MathF.Cos(theta), -sinTheta * MathF.Cos(phi));
    }

    /// <summary>The piecewise-constant radiance in an environment-space direction.</summary>
    public Vector3 Lookup(Vector3 d)
    {
        var (i, j) = Texel(DirectionToUv(d));
        var r = Radiance[(j * Width) + i];
        return new Vector3(r.X, r.Y, r.Z);
    }

    /// <summary>The bilinear radiance in an environment-space direction (the directly visible background).</summary>
    public Vector3 LookupBilinear(Vector3 d)
    {
        var uv = DirectionToUv(d);
        var x = (uv.X * Width) - 0.5f;
        var y = Math.Clamp((uv.Y * Height) - 0.5f, 0f, Height - 1f);
        var x0 = (int)MathF.Floor(x);
        var y0 = (int)y;
        var fx = x - x0;
        var fy = y - y0;
        var y1 = Math.Min(y0 + 1, Height - 1);
        x0 = ((x0 % Width) + Width) % Width;
        var x1 = (x0 + 1) % Width;
        var top = Vector4.Lerp(Radiance[(y0 * Width) + x0], Radiance[(y0 * Width) + x1], fx);
        var bottom = Vector4.Lerp(Radiance[(y1 * Width) + x0], Radiance[(y1 * Width) + x1], fx);
        var r = Vector4.Lerp(top, bottom, fy);
        return new Vector3(r.X, r.Y, r.Z);
    }

    /// <summary>The solid-angle density of <see cref="Sample"/> for an environment-space direction.</summary>
    public float Pdf(Vector3 d)
    {
        if (Total <= 0f)
        {
            return 0f;
        }

        var sinTheta = MathF.Sqrt(MathF.Max(1f - (d.Y * d.Y), 0f));
        if (sinTheta <= 1e-6f)
        {
            return 0f;
        }

        var (i, j) = Texel(DirectionToUv(d));
        var row = Height + 1 + (j * (Width + 1));
        var pdfUv = (Cdf[j + 1] - Cdf[j]) * Height * (Cdf[row + i + 1] - Cdf[row + i]) * Width;
        return pdfUv / (2f * MathF.PI * MathF.PI * sinTheta);
    }

    /// <summary>Samples an environment-space direction proportionally to luminance; returns the radiance and density.</summary>
    public (Vector3 Direction, Vector3 Radiance, float Pdf) Sample(float u1, float u2)
    {
        var j = Search(Cdf, 0, Height, u1);
        var dv = (u1 - Cdf[j]) / MathF.Max(Cdf[j + 1] - Cdf[j], 1e-12f);
        var row = Height + 1 + (j * (Width + 1));
        var i = Search(Cdf, row, Width, u2);
        var du = (u2 - Cdf[row + i]) / MathF.Max(Cdf[row + i + 1] - Cdf[row + i], 1e-12f);
        var u = (i + Math.Clamp(du, 0f, 1f)) / Width;
        var v = (j + Math.Clamp(dv, 0f, 1f)) / Height;
        var d = UvToDirection(u, v);
        var sinTheta = MathF.Sin(v * MathF.PI);
        var pdfUv = (Cdf[j + 1] - Cdf[j]) * Height * (Cdf[row + i + 1] - Cdf[row + i]) * Width;
        var pdf = sinTheta > 1e-6f ? pdfUv / (2f * MathF.PI * MathF.PI * sinTheta) : 0f;
        var r = Radiance[(j * Width) + i];
        return (d, new Vector3(r.X, r.Y, r.Z), pdf);
    }

    private static (int I, int J) Texel(Vector2 uv)
        => (Math.Clamp((int)(uv.X * Width), 0, Width - 1), Math.Clamp((int)(uv.Y * Height), 0, Height - 1));

    // Largest index k in [0, count) with cdf[offset + k] <= u (the HLSL tracer runs the same search).
    private static int Search(float[] cdf, int offset, int count, float u)
    {
        int lo = 0, hi = count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) >> 1;
            if (cdf[offset + mid] <= u)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo;
    }

    /// <summary>Tabulates an environment.</summary>
    internal static EnvironmentDistribution Build(EnvironmentPreset preset, Vector3 ambient, DomeEnvironment? domes)
    {
        var radiance = new Vector4[Width * Height];
        var cdf = new float[Height + 1 + (Height * (Width + 1))];
        var rowSums = new double[Height];
        Parallel.For(0, Height, j =>
        {
            var v = (j + 0.5f) / Height;
            var sinTheta = MathF.Sin(v * MathF.PI);
            var row = Height + 1 + (j * (Width + 1));
            double sum = 0;
            cdf[row] = 0f;
            var cumulative = new double[Width + 1];
            for (var i = 0; i < Width; i++)
            {
                var d = UvToDirection((i + 0.5f) / Width, v);
                var l = PresetRadiance(d, preset) + ambient + (domes?.DistributionTexel(i, j) ?? Vector3.Zero);
                radiance[(j * Width) + i] = new Vector4(l, 0f);
                sum += Math.Max(Ggx.Luminance(l), 0f) * sinTheta;
                cumulative[i + 1] = sum;
            }

            for (var i = 1; i <= Width; i++)
            {
                cdf[row + i] = sum > 0 ? (float)(cumulative[i] / sum) : i / (float)Width;
            }

            cdf[row + Width] = 1f;
            rowSums[j] = sum;
        });

        var total = rowSums.Sum();
        double running = 0;
        cdf[0] = 0f;
        for (var j = 0; j < Height; j++)
        {
            running += rowSums[j];
            cdf[j + 1] = total > 0 ? (float)(running / total) : (j + 1) / (float)Height;
        }

        cdf[Height] = 1f;
        return new EnvironmentDistribution(radiance, cdf, (float)total);
    }

    private static float Softbox(Vector3 d, Vector3 axis, float cosEdge, float intensity)
        => intensity * SmoothStep(cosEdge, Lerp(cosEdge, 1f, 0.35f), Vector3.Dot(d, Vector3.Normalize(axis)));

    private static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - (2f * t));
    }

    private static float Lerp(float a, float b, float t) => a + ((b - a) * t);
}
