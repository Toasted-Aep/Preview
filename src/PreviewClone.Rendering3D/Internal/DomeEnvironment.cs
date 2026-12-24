using System.Collections.Concurrent;
using System.Numerics;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Raytracing;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// The radiance of a scene's textured dome lights, resampled to one lat-long map in environment space (Y up, the
/// parameterisation of <see cref="EnvironmentDistribution"/>). The forward renderer adds it to its environment cube (image
/// based lighting and background), the path tracers to their importance-sampled environment. Instances are immutable.
/// </summary>
internal sealed class DomeEnvironment
{
    /// <summary>The map width (longitude); one texel is about a texel of the 256² environment cube.</summary>
    public const int Width = 2 * EnvironmentDistribution.Width;

    /// <summary>The map height (latitude, row 0 = +Y).</summary>
    public const int Height = 2 * EnvironmentDistribution.Height;

    private readonly HashSet<string> _lights;
    private readonly ConcurrentDictionary<(EnvironmentPreset, Vector3), EnvironmentDistribution> _distributions = new();

    private DomeEnvironment(HashSet<string> lights, Vector4[] radiance)
    {
        _lights = lights;
        Radiance = radiance;
    }

    /// <summary>Gets the radiance texels (rgb, w = 0), row-major from the +Y pole.</summary>
    public Vector4[] Radiance { get; }

    /// <summary>Returns whether the map stands for a light, which then adds no uniform radiance.</summary>
    public bool Contains(string lightPath) => _lights.Contains(lightPath);

    /// <summary>Gets the path tracers' distribution of a preset plus this map (cached here, so it is freed with the map).</summary>
    public EnvironmentDistribution Distribution(EnvironmentPreset preset, Vector3 ambient)
    {
        if (_distributions.Count > 8)
        {
            _distributions.Clear();
        }

        return _distributions.GetOrAdd((preset, ambient), key => EnvironmentDistribution.Build(key.Item1, key.Item2, this));
    }

    /// <summary>The mean of the 2 × 2 texels under one texel of the distribution.</summary>
    public Vector3 DistributionTexel(int x, int y)
    {
        var i = (y * 2 * Width) + (x * 2);
        var sum = Radiance[i] + Radiance[i + 1] + Radiance[i + Width] + Radiance[i + Width + 1];
        return new Vector3(sum.X, sum.Y, sum.Z) * 0.25f;
    }

    /// <summary>Returns the visible dome lights with a texture.</summary>
    public static IEnumerable<SceneLight> TexturedDomes(SceneSnapshot snapshot)
        => snapshot.Lights.Where(l => l.Kind == SceneLightKind.Dome && l.DomeTexture is not null && snapshot.IsEffectivelyVisible(l.Path));

    /// <summary>Returns whether a dome texture is decoded as sRGB (UsdLux: 8-bit images are, unless authored raw).</summary>
    public static bool IsSrgb(SceneTexture texture) => texture.SourceColorSpace != TextureColorSpace.Raw;

    /// <summary>
    /// The rotation from environment space to the space of a dome's texture: the dome's pole is +Y (or its local +Z) and the
    /// image centre is +Z, as in OpenEXR latitude-longitude maps, which UsdLux follows.
    /// </summary>
    public static Matrix4x4 TextureFromEnv(SceneLight light, Matrix4x4 worldFromLight, UpAxis up)
    {
        var worldFromEnv = Matrix4x4.Transpose(Lighting.EnvFromWorld(up));
        worldFromLight.Translation = Vector3.Zero; // a dome is infinitely far away
        var result = Matrix4x4.Invert(worldFromLight, out var lightFromWorld) ? worldFromEnv * lightFromWorld : worldFromEnv;
        return light.DomePole == UpAxis.Z ? result * Matrix4x4.CreateRotationX(-MathF.PI / 2f) : result;
    }

    /// <summary>Resamples the domes.</summary>
    /// <param name="domes">The domes; one without texels (still decoding) contributes nothing yet.</param>
    public static DomeEnvironment Create(IReadOnlyList<Dome> domes)
    {
        var radiance = new Vector4[Width * Height];
        foreach (var dome in domes)
        {
            if (dome.Texture is not { } texture)
            {
                continue;
            }

            // The smallest mip that still has a texel per map texel; 2 × 2 samples cover the rest of the reduction.
            var mip = 0;
            while (mip + 1 < texture.Mips.Count && texture.Width >> (mip + 1) >= Width)
            {
                mip++;
            }

            var (w, h) = (Math.Max(1, texture.Width >> mip), Math.Max(1, texture.Height >> mip));
            var texels = texture.Mips[mip];
            Parallel.For(0, Height, y =>
            {
                for (var x = 0; x < Width; x++)
                {
                    var sum = Vector3.Zero;
                    for (var s = 0; s < 4; s++)
                    {
                        var d = EnvironmentDistribution.UvToDirection((x + 0.25f + (0.5f * (s & 1))) / Width, (y + 0.25f + (0.5f * (s >> 1))) / Height);
                        d = Vector3.Normalize(Vector3.TransformNormal(d, dome.TextureFromEnv));
                        sum += Sample(texture, texels, w, h, 0.5f - (MathF.Atan2(d.X, d.Z) / (2f * MathF.PI)), MathF.Acos(Math.Clamp(d.Y, -1f, 1f)) / MathF.PI);
                    }

                    radiance[(y * Width) + x] += new Vector4(Finite(sum * 0.25f * dome.Color), 0f);
                }
            });
        }

        return new DomeEnvironment([.. domes.Select(static d => d.Path)], radiance);
    }

    private static Vector3 Sample(DecodedTexture texture, byte[] texels, int width, int height, float u, float v)
    {
        var x = (u * width) - 0.5f;
        var y = Math.Clamp((v * height) - 0.5f, 0f, height - 1f);
        var (x0, y0) = ((int)MathF.Floor(x), (int)y);
        var (fx, fy) = (x - x0, y - y0);
        var y1 = Math.Min(y0 + 1, height - 1);
        x0 = ((x0 % width) + width) % width;
        var x1 = (x0 + 1) % width;
        var top = Vector4.Lerp(texture.ReadLinear(texels, (y0 * width) + x0), texture.ReadLinear(texels, (y0 * width) + x1), fx);
        var bottom = Vector4.Lerp(texture.ReadLinear(texels, (y1 * width) + x0), texture.ReadLinear(texels, (y1 * width) + x1), fx);
        var r = Vector4.Lerp(top, bottom, fy);
        return new Vector3(r.X, r.Y, r.Z);
    }

    // Broken HDR texels must not poison the lighting; the cube's half floats end at 65504.
    private static Vector3 Finite(Vector3 c)
        => float.IsFinite(c.X + c.Y + c.Z) ? Vector3.Clamp(c, Vector3.Zero, new Vector3(65000f)) : Vector3.Zero;

    /// <summary>One textured dome light of a frame.</summary>
    internal readonly record struct Dome(string Path, DecodedTexture? Texture, Matrix4x4 TextureFromEnv, Vector3 Color);
}

/// <summary>Keeps the dome map of the current scene and builds it again when a texture arrives or a dome changes.</summary>
internal sealed class DomeEnvironmentCache(TextureDecoder decoder)
{
    private DomeEnvironment.Dome[] _domes = [];

    /// <summary>Gets the map of the last <see cref="Get"/>.</summary>
    public DomeEnvironment? Current { get; private set; }

    /// <summary>
    /// Returns the map of the visible textured domes, or <see langword="null"/> without any. A dome whose texture cannot be
    /// decoded is left out: it lights the scene uniformly, like a dome without a texture.
    /// </summary>
    public DomeEnvironment? Get(SceneSnapshot? snapshot, double timeCode)
    {
        var domes = new List<DomeEnvironment.Dome>();
        if (snapshot is not null)
        {
            foreach (var light in DomeEnvironment.TexturedDomes(snapshot))
            {
                var texture = decoder.Start(light.DomeTexture!, DomeEnvironment.IsSrgb(light.DomeTexture!));
                if (texture.IsCompleted && (!texture.IsCompletedSuccessfully || texture.Result is null))
                {
                    continue;
                }

                domes.Add(new DomeEnvironment.Dome(
                    light.Path,
                    texture.IsCompleted ? texture.Result : null,
                    DomeEnvironment.TextureFromEnv(light, snapshot.Transforms.GetWorld(light.Path, timeCode), snapshot.StageInfo.UpAxis),
                    light.Color * Lighting.TemperatureColor(light.ColorTemperature) * light.EffectiveIntensity));
            }
        }

        if (domes.Count == 0)
        {
            (_domes, Current) = ([], null);
        }
        else if (Current is null || !_domes.AsSpan().SequenceEqual(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(domes)))
        {
            _domes = [.. domes];
            Current = DomeEnvironment.Create(_domes);
        }

        return Current;
    }
}
