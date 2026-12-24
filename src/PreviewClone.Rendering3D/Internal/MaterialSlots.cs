using PreviewClone.Core.Scene3D;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// The seven texture slots every renderer binds (TEX_* in Mesh.hlsl and the path tracer kernels). Slot 3 holds the metalness
/// map in the metallic workflow and the specular colour map in the specular workflow.
/// </summary>
internal static class MaterialSlots
{
    public const int Count = 7;
    public const int BaseColor = 0;
    public const int Emissive = 1;
    public const int Roughness = 2;
    public const int MetallicOrSpecular = 3;
    public const int Opacity = 4;
    public const int Normal = 5;
    public const int Occlusion = 6;

    /// <summary>Returns the texture a slot samples, or <see langword="null"/> when the material's constant applies.</summary>
    public static SceneTexture? Texture(ScenePbrMaterial material, int slot) => slot switch
    {
        BaseColor => material.BaseColorTexture,
        Emissive => material.EmissiveTexture,
        Roughness => material.EffectiveRoughnessTexture,
        MetallicOrSpecular => material.UseSpecularWorkflow ? material.SpecularTexture : material.EffectiveMetallicTexture,
        Opacity => material.OpacityTexture,
        Normal => material.NormalTexture,
        Occlusion => material.OcclusionTexture,
        _ => null,
    };

    /// <summary>Returns whether a slot's texture is decoded as sRGB (automatic colour spaces: the colour slots are).</summary>
    public static bool IsSrgb(ScenePbrMaterial material, SceneTexture texture, int slot) => texture.SourceColorSpace switch
    {
        TextureColorSpace.Srgb => true,
        TextureColorSpace.Raw => false,
        _ => slot is BaseColor or Emissive || (slot == MetallicOrSpecular && material.UseSpecularWorkflow),
    };

    /// <summary>Returns every bound texture of a material with its slot and decode colour space.</summary>
    public static IEnumerable<(int Slot, SceneTexture Texture, bool Srgb)> Bound(ScenePbrMaterial material)
    {
        for (var slot = 0; slot < Count; slot++)
        {
            if (Texture(material, slot) is { } texture)
            {
                yield return (slot, texture, IsSrgb(material, texture, slot));
            }
        }
    }

    /// <summary>Returns every texture a scene shows: the bound ones of its materials and those of its dome lights.</summary>
    public static IEnumerable<(SceneTexture Texture, bool Srgb)> All(SceneSnapshot snapshot)
        => snapshot.Materials.SelectMany(Bound).Select(static t => (t.Texture, t.Srgb))
            .Concat(DomeEnvironment.TexturedDomes(snapshot).Select(static l => (l.DomeTexture!, DomeEnvironment.IsSrgb(l.DomeTexture!))));

    /// <summary>
    /// Packs the channel index of the scalar slots into MaterialConstants.Info.w: roughness, metalness, opacity and occlusion,
    /// four bits each.
    /// </summary>
    /// <param name="material">The material.</param>
    /// <param name="opacityHasAlpha">Whether the decoded opacity texture has an alpha channel (the automatic choice).</param>
    public static uint PackChannels(ScenePbrMaterial material, bool opacityHasAlpha)
        => (uint)material.EffectiveRoughnessChannel
           | ((uint)material.EffectiveMetallicChannel << 4)
           | ((uint)OpacityChannel(material, opacityHasAlpha) << 8)
           | ((uint)material.OcclusionChannel << 12);

    /// <summary>Returns the channel the opacity is read from.</summary>
    public static TextureChannel OpacityChannel(ScenePbrMaterial material, bool opacityHasAlpha)
        => material.OpacityChannel ?? (opacityHasAlpha ? TextureChannel.Alpha : TextureChannel.Red);
}
