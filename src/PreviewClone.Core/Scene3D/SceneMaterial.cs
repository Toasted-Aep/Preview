using System.Numerics;

namespace PreviewClone.Core.Scene3D;

/// <summary>The user-editable material channels of the Inspector Material tab.</summary>
public enum MaterialChannel
{
    /// <summary>Base colour (<c>diffuseColor</c>).</summary>
    Diffuse,

    /// <summary>Emission (<c>emissiveColor</c>).</summary>
    Emissive,

    /// <summary>Specular colour, or the metallic/roughness pair in the metallic workflow.</summary>
    Specular,

    /// <summary>Opacity (<c>opacity</c>, 0–1).</summary>
    Opacity,
}

/// <summary>A set of <see cref="MaterialChannel"/>s, e.g. those bound to a texture.</summary>
[Flags]
public enum MaterialChannels
{
    /// <summary>No channel.</summary>
    None = 0,

    /// <summary><see cref="MaterialChannel.Diffuse"/>.</summary>
    Diffuse = 1 << MaterialChannel.Diffuse,

    /// <summary><see cref="MaterialChannel.Emissive"/>.</summary>
    Emissive = 1 << MaterialChannel.Emissive,

    /// <summary><see cref="MaterialChannel.Specular"/>.</summary>
    Specular = 1 << MaterialChannel.Specular,

    /// <summary><see cref="MaterialChannel.Opacity"/>.</summary>
    Opacity = 1 << MaterialChannel.Opacity,
}

/// <summary>The texture wrap mode (<c>UsdUVTexture</c> <c>wrapS</c>/<c>wrapT</c>).</summary>
public enum TextureWrap
{
    /// <summary>Use the asset's metadata (treated as <see cref="Repeat"/> when absent).</summary>
    UseMetadata,

    /// <summary>Outside [0, 1] samples <see cref="SceneTexture.Fallback"/> (black by default).</summary>
    Black,

    /// <summary>Clamp to edge.</summary>
    Clamp,

    /// <summary>Repeat.</summary>
    Repeat,

    /// <summary>Mirrored repeat.</summary>
    Mirror,
}

/// <summary>The colour space a texture is decoded in (<c>UsdUVTexture</c> <c>sourceColorSpace</c>).</summary>
public enum TextureColorSpace
{
    /// <summary>sRGB for 8-bit colour textures bound to colour inputs, raw otherwise.</summary>
    Auto,

    /// <summary>sRGB-encoded.</summary>
    Srgb,

    /// <summary>Linear (raw) data.</summary>
    Raw,
}

/// <summary>The texture channel a scalar material input reads (<c>UsdUVTexture</c> <c>outputs:r/g/b/a</c>).</summary>
public enum TextureChannel
{
    /// <summary>The red channel.</summary>
    Red,

    /// <summary>The green channel.</summary>
    Green,

    /// <summary>The blue channel.</summary>
    Blue,

    /// <summary>The alpha channel (1 for textures without alpha).</summary>
    Alpha,
}

/// <summary>A 2D texture coordinate transform (<c>UsdTransform2d</c>: scale, then rotate, then translate).</summary>
/// <param name="Translation">The translation.</param>
/// <param name="RotationDegrees">The counter-clockwise rotation in degrees.</param>
/// <param name="Scale">The scale.</param>
public readonly record struct TextureTransform2D(Vector2 Translation, float RotationDegrees, Vector2 Scale)
{
    /// <summary>Gets the identity transform.</summary>
    public static TextureTransform2D Identity { get; } = new(Vector2.Zero, 0f, Vector2.One);

    /// <summary>Returns the transform as a row-vector matrix (<c>uv' = uv · M</c>).</summary>
    /// <returns>The matrix.</returns>
    public Matrix3x2 ToMatrix()
        => Matrix3x2.CreateScale(Scale) * Matrix3x2.CreateRotation(RotationDegrees * MathF.PI / 180f) * Matrix3x2.CreateTranslation(Translation);
}

/// <summary>A texture referenced by a material. Pixels are decoded lazily from <see cref="LoadBytes"/>.</summary>
public sealed class SceneTexture
{
    private readonly Func<ReadOnlyMemory<byte>> _bytes;

    /// <summary>Initializes a texture reference.</summary>
    /// <param name="key">A stable cache key (unique per resolved asset and colour space).</param>
    /// <param name="assetPath">The resolved asset path (inside a USDZ: <c>package.usdz[textures/a.png]</c>).</param>
    /// <param name="bytes">Returns the encoded file bytes (PNG, JPEG, EXR, …); called lazily, possibly more than once.</param>
    /// <param name="wrapS">The horizontal wrap mode.</param>
    /// <param name="wrapT">The vertical wrap mode.</param>
    /// <param name="scale">The per-channel scale applied after decoding (<c>UsdUVTexture.scale</c>).</param>
    /// <param name="bias">The per-channel bias applied after scaling (<c>UsdUVTexture.bias</c>).</param>
    /// <param name="uvSet">The primvar the coordinates come from (<c>st</c>).</param>
    /// <param name="sourceColorSpace">The decode colour space.</param>
    /// <exception cref="ArgumentException">The key or the asset path is empty.</exception>
    public SceneTexture(
        string key,
        string assetPath,
        Func<ReadOnlyMemory<byte>> bytes,
        TextureWrap wrapS = TextureWrap.UseMetadata,
        TextureWrap wrapT = TextureWrap.UseMetadata,
        Vector4? scale = null,
        Vector4? bias = null,
        string uvSet = "st",
        TextureColorSpace sourceColorSpace = TextureColorSpace.Auto)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(assetPath);
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentException.ThrowIfNullOrEmpty(uvSet);
        Key = key;
        AssetPath = assetPath;
        _bytes = bytes;
        WrapS = wrapS;
        WrapT = wrapT;
        Scale = scale ?? Vector4.One;
        Bias = bias ?? Vector4.Zero;
        UvSet = uvSet;
        SourceColorSpace = sourceColorSpace;
    }

    /// <summary>Gets the cache key.</summary>
    public string Key { get; }

    /// <summary>Gets the resolved asset path.</summary>
    public string AssetPath { get; }

    /// <summary>Gets the file name shown by the Inspector (last element of the asset path).</summary>
    public string DisplayName
    {
        get
        {
            var path = AssetPath.TrimEnd(']');
            var cut = path.LastIndexOfAny(['/', '\\', '[']);
            return cut >= 0 ? path[(cut + 1)..] : path;
        }
    }

    /// <summary>Gets the horizontal wrap mode.</summary>
    public TextureWrap WrapS { get; }

    /// <summary>Gets the vertical wrap mode.</summary>
    public TextureWrap WrapT { get; }

    /// <summary>Gets the per-channel scale.</summary>
    public Vector4 Scale { get; }

    /// <summary>Gets the per-channel bias.</summary>
    public Vector4 Bias { get; }

    /// <summary>Gets the texture coordinate primvar name.</summary>
    public string UvSet { get; }

    /// <summary>Gets the decode colour space.</summary>
    public TextureColorSpace SourceColorSpace { get; }

    /// <summary>Gets the texture coordinate transform (<c>UsdTransform2d</c>).</summary>
    public TextureTransform2D UvTransform { get; init; } = TextureTransform2D.Identity;

    /// <summary>Gets the value sampled outside the texture with <see cref="TextureWrap.Black"/> (<c>UsdUVTexture.fallback</c>).</summary>
    public Vector4 Fallback { get; init; } = new(0f, 0f, 0f, 1f);

    /// <summary>Returns the encoded texture bytes.</summary>
    /// <returns>The bytes.</returns>
    public ReadOnlyMemory<byte> LoadBytes() => _bytes();
}

/// <summary>
/// A resolved <c>UsdPreviewSurface</c> (or imported metallic-roughness) material. Colours are linear Rec.709. Texture
/// fields override the matching constant; <see cref="BoundChannels"/> tells the Inspector which channels are texture-bound.
/// </summary>
public sealed record ScenePbrMaterial
{
    /// <summary>Initializes a material with the <c>UsdPreviewSurface</c> defaults.</summary>
    /// <param name="path">The material prim path.</param>
    public ScenePbrMaterial(string path)
    {
        Path = ScenePath.Validate(path, nameof(path));
    }

    /// <summary>Gets the material the renderers use for unbound geometry (<c>UsdPreviewSurface</c> defaults).</summary>
    public static ScenePbrMaterial Default { get; } = new("/__PreviewCloneDefaultMaterial__");

    /// <summary>Gets the material prim path.</summary>
    public string Path { get; init => field = ScenePath.Validate(value, nameof(Path)); }

    /// <summary>Gets the base colour (<c>diffuseColor</c>, default 0.18 grey).</summary>
    public Vector3 BaseColor { get; init => field = NonNegative(value, nameof(BaseColor)); } = new(0.18f);

    /// <summary>Gets the base colour texture, or <see langword="null"/>.</summary>
    public SceneTexture? BaseColorTexture { get; init; }

    /// <summary>Gets the emissive colour (default black).</summary>
    public Vector3 Emissive { get; init => field = NonNegative(value, nameof(Emissive)); }

    /// <summary>Gets the emissive texture, or <see langword="null"/>.</summary>
    public SceneTexture? EmissiveTexture { get; init; }

    /// <summary>Gets the metalness in [0, 1] (metallic workflow).</summary>
    public float Metallic { get; init => field = Unit(value, nameof(Metallic)); }

    /// <summary>Gets the roughness in [0, 1] (default 0.5).</summary>
    public float Roughness { get; init => field = Unit(value, nameof(Roughness)); } = 0.5f;

    /// <summary>
    /// Gets the texture whose B channel is metalness and G channel roughness (glTF packing), or <see langword="null"/>.
    /// Renderers read <see cref="EffectiveMetallicTexture"/> and <see cref="EffectiveRoughnessTexture"/>, which also cover
    /// separate maps.
    /// </summary>
    public SceneTexture? MetallicRoughnessTexture { get; init; }

    /// <summary>Gets the separate metalness map (it wins over <see cref="MetallicRoughnessTexture"/>), or <see langword="null"/>.</summary>
    public SceneTexture? MetallicTexture { get; init; }

    /// <summary>Gets the channel of <see cref="MetallicTexture"/> that holds the metalness.</summary>
    public TextureChannel MetallicChannel { get; init => field = Channel(value, nameof(MetallicChannel)); } = TextureChannel.Red;

    /// <summary>Gets the separate roughness map (it wins over <see cref="MetallicRoughnessTexture"/>), or <see langword="null"/>.</summary>
    public SceneTexture? RoughnessTexture { get; init; }

    /// <summary>Gets the channel of <see cref="RoughnessTexture"/> that holds the roughness.</summary>
    public TextureChannel RoughnessChannel { get; init => field = Channel(value, nameof(RoughnessChannel)); } = TextureChannel.Red;

    /// <summary>
    /// Gets the texture that supplies the metalness, or <see langword="null"/> when <see cref="Metallic"/> applies (also in
    /// the specular workflow, which has no metalness).
    /// </summary>
    public SceneTexture? EffectiveMetallicTexture => UseSpecularWorkflow ? null : MetallicTexture ?? MetallicRoughnessTexture;

    /// <summary>Gets the channel of <see cref="EffectiveMetallicTexture"/> to read.</summary>
    public TextureChannel EffectiveMetallicChannel => MetallicTexture is not null ? MetallicChannel : TextureChannel.Blue;

    /// <summary>Gets the texture that supplies the roughness (both workflows), or <see langword="null"/> when <see cref="Roughness"/> applies.</summary>
    public SceneTexture? EffectiveRoughnessTexture => RoughnessTexture ?? MetallicRoughnessTexture;

    /// <summary>Gets the channel of <see cref="EffectiveRoughnessTexture"/> to read.</summary>
    public TextureChannel EffectiveRoughnessChannel => RoughnessTexture is not null ? RoughnessChannel : TextureChannel.Green;

    /// <summary>Gets a value indicating whether the specular workflow (<c>useSpecularWorkflow = 1</c>) is used.</summary>
    public bool UseSpecularWorkflow { get; init; }

    /// <summary>Gets the specular colour (specular workflow; default black).</summary>
    public Vector3 SpecularColor { get; init => field = NonNegative(value, nameof(SpecularColor)); }

    /// <summary>Gets the specular texture, or <see langword="null"/>.</summary>
    public SceneTexture? SpecularTexture { get; init; }

    /// <summary>Gets the opacity in [0, 1] (default 1).</summary>
    public float Opacity { get; init => field = Unit(value, nameof(Opacity)); } = 1f;

    /// <summary>Gets the opacity texture, or <see langword="null"/>.</summary>
    public SceneTexture? OpacityTexture { get; init; }

    /// <summary>
    /// Gets the channel of <see cref="OpacityTexture"/> to read, or <see langword="null"/> to use alpha when the texture has
    /// it and red otherwise.
    /// </summary>
    public TextureChannel? OpacityChannel { get; init => field = value is { } channel ? Channel(channel, nameof(OpacityChannel)) : null; }

    /// <summary>Gets the alpha-cutout threshold in [0, 1] (0 = blended transparency).</summary>
    public float OpacityThreshold { get; init => field = Unit(value, nameof(OpacityThreshold)); }

    /// <summary>Gets the index of refraction (default 1.5, at least 1).</summary>
    public float Ior { get; init => field = value >= 1f && float.IsFinite(value) ? value : throw new ArgumentOutOfRangeException(nameof(Ior), value, "The IOR must be at least 1."); } = 1.5f;

    /// <summary>Gets the tangent-space normal map, or <see langword="null"/>.</summary>
    public SceneTexture? NormalTexture { get; init; }

    /// <summary>Gets the ambient occlusion texture, or <see langword="null"/>.</summary>
    public SceneTexture? OcclusionTexture { get; init; }

    /// <summary>Gets the channel of <see cref="OcclusionTexture"/> to read (default red).</summary>
    public TextureChannel OcclusionChannel { get; init => field = Channel(value, nameof(OcclusionChannel)); } = TextureChannel.Red;

    /// <summary>Gets the clear-coat weight in [0, 1].</summary>
    public float Clearcoat { get; init => field = Unit(value, nameof(Clearcoat)); }

    /// <summary>Gets the clear-coat roughness in [0, 1] (default 0.01).</summary>
    public float ClearcoatRoughness { get; init => field = Unit(value, nameof(ClearcoatRoughness)); } = 0.01f;

    /// <summary>Gets the channels bound to a texture (dimmed in the Inspector, with Reset Value).</summary>
    public MaterialChannels BoundChannels
    {
        get
        {
            var channels = MaterialChannels.None;
            channels |= BaseColorTexture is not null ? MaterialChannels.Diffuse : 0;
            channels |= EmissiveTexture is not null ? MaterialChannels.Emissive : 0;
            channels |= GetTexture(MaterialChannel.Specular) is not null ? MaterialChannels.Specular : 0;
            channels |= OpacityTexture is not null ? MaterialChannels.Opacity : 0;
            return channels;
        }
    }

    /// <summary>Gets a value indicating whether the material needs blending (opacity below 1 or an opacity texture, no cutout).</summary>
    public bool IsTransparent => OpacityThreshold <= 0f && (Opacity < 1f || OpacityTexture is not null);

    /// <summary>
    /// Returns the texture bound to a channel, or <see langword="null"/>. In the metallic workflow the specular channel stands
    /// for metalness and roughness: the metalness map is returned first, then the roughness map.
    /// </summary>
    /// <param name="channel">The channel.</param>
    /// <returns>The texture.</returns>
    public SceneTexture? GetTexture(MaterialChannel channel) => channel switch
    {
        MaterialChannel.Diffuse => BaseColorTexture,
        MaterialChannel.Emissive => EmissiveTexture,
        MaterialChannel.Specular => UseSpecularWorkflow ? SpecularTexture : EffectiveMetallicTexture ?? EffectiveRoughnessTexture,
        MaterialChannel.Opacity => OpacityTexture,
        _ => throw new ArgumentOutOfRangeException(nameof(channel)),
    };

    private static Vector3 NonNegative(Vector3 value, string name)
        => value.X >= 0 && value.Y >= 0 && value.Z >= 0 && float.IsFinite(value.X) && float.IsFinite(value.Y) && float.IsFinite(value.Z)
            ? value
            : throw new ArgumentOutOfRangeException(name, value, "Colours must be finite and non-negative.");

    private static TextureChannel Channel(TextureChannel value, string name)
        => Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(name, value, "Unknown texture channel.");

    private static float Unit(float value, string name)
        => value is >= 0f and <= 1f ? value : throw new ArgumentOutOfRangeException(name, value, "The value must lie in [0, 1].");
}
