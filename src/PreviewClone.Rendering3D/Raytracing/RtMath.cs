using System.Numerics;
using System.Runtime.CompilerServices;

namespace PreviewClone.Rendering3D.Raytracing;

/// <summary>
/// GGX microfacet helpers shared by the managed path tracer and (mirrored line by line) the HLSL path tracer:
/// height-correlated Smith masking, visible-normal sampling (Heitz 2018), Schlick and exact dielectric Fresnel.
/// </summary>
internal static class Ggx
{
    /// <summary>The smallest roughness the tracers use (UsdPreviewSurface roughness, GGX α = roughness²).</summary>
    public const float MinRoughness = 0.03f;

    /// <summary>The GGX normal distribution.</summary>
    public static float D(float noh, float alpha)
    {
        var a2 = alpha * alpha;
        var d = (noh * noh * (a2 - 1f)) + 1f;
        return a2 / (MathF.PI * d * d);
    }

    /// <summary>Smith Λ for a direction at <paramref name="cosTheta"/> to the normal.</summary>
    public static float Lambda(float cosTheta, float alpha)
    {
        var c2 = MathF.Max(cosTheta * cosTheta, 1e-8f);
        var tan2 = MathF.Max(1f - c2, 0f) / c2;
        return 0.5f * (-1f + MathF.Sqrt(1f + (alpha * alpha * tan2)));
    }

    /// <summary>Smith masking of one direction.</summary>
    public static float G1(float cosTheta, float alpha) => 1f / (1f + Lambda(cosTheta, alpha));

    /// <summary>Height-correlated masking-shadowing.</summary>
    public static float G2(float nov, float nol, float alpha) => 1f / (1f + Lambda(nov, alpha) + Lambda(nol, alpha));

    /// <summary>Schlick Fresnel (F90 = 1).</summary>
    public static Vector3 Schlick(Vector3 f0, float cosine)
    {
        var m = Math.Clamp(1f - cosine, 0f, 1f);
        var m5 = m * m * m * m * m;
        return f0 + ((Vector3.One - f0) * m5);
    }

    /// <summary>Unpolarised Fresnel reflectance of a dielectric interface (<paramref name="eta"/> = n_incident / n_transmitted).</summary>
    public static float FresnelDielectric(float cosI, float eta)
    {
        cosI = Math.Clamp(cosI, 0f, 1f);
        var sin2T = eta * eta * (1f - (cosI * cosI));
        if (sin2T >= 1f)
        {
            return 1f;
        }

        var cosT = MathF.Sqrt(1f - sin2T);
        var rs = ((eta * cosI) - cosT) / ((eta * cosI) + cosT);
        var rp = (cosI - (eta * cosT)) / (cosI + (eta * cosT));
        return 0.5f * ((rs * rs) + (rp * rp));
    }

    /// <summary>Samples a visible microfacet normal in the local frame (normal = +Z) for the view direction <paramref name="v"/>.</summary>
    public static Vector3 SampleVndf(Vector3 v, float alpha, float u1, float u2)
    {
        var vh = Vector3.Normalize(new Vector3(alpha * v.X, alpha * v.Y, v.Z));
        var lensq = (vh.X * vh.X) + (vh.Y * vh.Y);
        var t1 = lensq > 1e-12f ? new Vector3(-vh.Y, vh.X, 0f) / MathF.Sqrt(lensq) : Vector3.UnitX;
        var t2 = Vector3.Cross(vh, t1);
        var r = MathF.Sqrt(u1);
        var phi = 2f * MathF.PI * u2;
        var p1 = r * MathF.Cos(phi);
        var p2 = r * MathF.Sin(phi);
        var s = 0.5f * (1f + vh.Z);
        p2 = ((1f - s) * MathF.Sqrt(MathF.Max(1f - (p1 * p1), 0f))) + (s * p2);
        var nh = (p1 * t1) + (p2 * t2) + (MathF.Sqrt(MathF.Max(0f, 1f - (p1 * p1) - (p2 * p2))) * vh);
        return Vector3.Normalize(new Vector3(alpha * nh.X, alpha * nh.Y, MathF.Max(1e-6f, nh.Z)));
    }

    /// <summary>The density of a reflected direction sampled with <see cref="SampleVndf"/> (solid angle).</summary>
    public static float ReflectionPdf(float noh, float nov, float alpha)
        => D(noh, alpha) * G1(nov, alpha) / (4f * MathF.Max(nov, 1e-6f));

    /// <summary>Reflects <paramref name="i"/> (pointing towards the surface) about <paramref name="n"/>.</summary>
    public static Vector3 Reflect(Vector3 i, Vector3 n) => i - (2f * Vector3.Dot(i, n) * n);

    /// <summary>Refracts <paramref name="i"/> (pointing towards the surface) through <paramref name="n"/> (on the incident side).</summary>
    public static bool Refract(Vector3 i, Vector3 n, float eta, out Vector3 t)
    {
        var cosI = -Vector3.Dot(i, n);
        var k = 1f - (eta * eta * (1f - (cosI * cosI)));
        if (k < 0f)
        {
            t = default;
            return false;
        }

        t = Vector3.Normalize((eta * i) + (((eta * cosI) - MathF.Sqrt(k)) * n));
        return true;
    }

    /// <summary>Builds an orthonormal basis around <paramref name="n"/> (Duff et al. 2017).</summary>
    public static (Vector3 T, Vector3 B) Basis(Vector3 n)
    {
        var sign = n.Z >= 0f ? 1f : -1f;
        var a = -1f / (sign + n.Z);
        var b = n.X * n.Y * a;
        return (new Vector3(1f + (sign * n.X * n.X * a), sign * b, -sign * n.X), new Vector3(b, sign + (n.Y * n.Y * a), -n.Y));
    }

    /// <summary>The luminance (Rec. 709) of a linear colour.</summary>
    public static float Luminance(Vector3 c) => (0.2126f * c.X) + (0.7152f * c.Y) + (0.0722f * c.Z);
}

/// <summary>
/// The directional albedo of the GGX lobe with Schlick Fresnel as <c>E = F0·A + B</c>, tabulated over
/// (cos θ_o, roughness). The layered BSDF scales the diffuse lobe by <c>1 − E</c>, so a white diffuse surface in a white
/// furnace returns exactly 1. Both tracers use this table (the GPU gets <see cref="Table"/> as a structured buffer).
/// </summary>
internal static class SpecularAlbedoLut
{
    /// <summary>The table size per axis.</summary>
    public const int Size = 32;

    private static readonly Lazy<Vector2[]> s_table = new(Build);

    /// <summary>Gets the table: <c>[roughnessIndex · Size + cosIndex]</c> = (A, B); cell centres at (i + 0.5) / Size.</summary>
    public static Vector2[] Table => s_table.Value;

    /// <summary>Returns (A, B) for a view cosine and roughness (bilinear, clamped to the cell centres).</summary>
    public static Vector2 Lookup(float nov, float roughness)
    {
        var table = Table;
        var x = Math.Clamp((nov * Size) - 0.5f, 0f, Size - 1f);
        var y = Math.Clamp((roughness * Size) - 0.5f, 0f, Size - 1f);
        var x0 = (int)x;
        var y0 = (int)y;
        var x1 = Math.Min(x0 + 1, Size - 1);
        var y1 = Math.Min(y0 + 1, Size - 1);
        var fx = x - x0;
        var fy = y - y0;
        var top = Vector2.Lerp(table[(y0 * Size) + x0], table[(y0 * Size) + x1], fx);
        var bottom = Vector2.Lerp(table[(y1 * Size) + x0], table[(y1 * Size) + x1], fx);
        return Vector2.Lerp(top, bottom, fy);
    }

    /// <summary>The directional albedo of the specular lobe for <paramref name="f0"/>.</summary>
    public static Vector3 Albedo(Vector3 f0, float nov, float roughness)
    {
        var ab = Lookup(nov, roughness);
        return Vector3.Clamp((f0 * ab.X) + new Vector3(ab.Y), Vector3.Zero, Vector3.One);
    }

    private static Vector2[] Build()
    {
        const int samples = 1024;
        var table = new Vector2[Size * Size];
        Parallel.For(0, Size, yi =>
        {
            var roughness = Math.Max((yi + 0.5f) / Size, Ggx.MinRoughness);
            var alpha = roughness * roughness;
            for (var xi = 0; xi < Size; xi++)
            {
                var nov = (xi + 0.5f) / Size;
                var v = new Vector3(MathF.Sqrt(1f - (nov * nov)), 0f, nov);
                double a = 0, b = 0;
                for (var i = 0; i < samples; i++)
                {
                    // Hammersley point set.
                    var u1 = (i + 0.5f) / samples;
                    var u2 = RadicalInverse((uint)i);
                    var h = Ggx.SampleVndf(v, alpha, u1, u2);
                    var l = Ggx.Reflect(-v, h);
                    if (l.Z <= 0f)
                    {
                        continue;
                    }

                    var voh = Math.Clamp(Vector3.Dot(v, h), 0f, 1f);
                    var weight = Ggx.G2(nov, l.Z, alpha) / Ggx.G1(nov, alpha);
                    var fc = MathF.Pow(1f - voh, 5f);
                    a += (1f - fc) * weight;
                    b += fc * weight;
                }

                table[(yi * Size) + xi] = new Vector2((float)(a / samples), (float)(b / samples));
            }
        });
        return table;
    }

    private static float RadicalInverse(uint bits)
    {
        bits = (bits << 16) | (bits >> 16);
        bits = ((bits & 0x55555555u) << 1) | ((bits & 0xAAAAAAAAu) >> 1);
        bits = ((bits & 0x33333333u) << 2) | ((bits & 0xCCCCCCCCu) >> 2);
        bits = ((bits & 0x0F0F0F0Fu) << 4) | ((bits & 0xF0F0F0F0u) >> 4);
        bits = ((bits & 0x00FF00FFu) << 8) | ((bits & 0xFF00FF00u) >> 8);
        return bits * 2.3283064365386963e-10f;
    }
}

/// <summary>A PCG-based random number generator (the same hash as the HLSL tracer).</summary>
internal struct PcgRandom
{
    private uint _state;

    /// <summary>Seeds the generator from a pixel index and a sample index.</summary>
    public PcgRandom(uint pixel, uint sample) => _state = Hash(pixel ^ Hash(sample + 0x9E3779B9u));

    /// <summary>The PCG hash.</summary>
    public static uint Hash(uint v)
    {
        var state = (v * 747796405u) + 2891336453u;
        var word = ((state >> (int)((state >> 28) + 4u)) ^ state) * 277803737u;
        return (word >> 22) ^ word;
    }

    /// <summary>Returns a uniform float in [0, 1).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public float Next()
    {
        _state = (_state * 747796405u) + 2891336453u;
        var word = ((_state >> (int)((_state >> 28) + 4u)) ^ _state) * 277803737u;
        word = (word >> 22) ^ word;
        return (word >> 8) * (1f / 16777216f);
    }
}
