// UsdPreviewSurface materials (UsdUVTexture, UsdTransform2d, UsdPrimvarReader_float2), cameras and UsdLux lights.
#include "extract.h"

#include <pxr/usd/ar/asset.h>
#include <pxr/usd/ar/resolver.h>
#include <pxr/usd/sdf/assetPath.h>
#include <pxr/usd/usdGeom/camera.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdLux/cylinderLight.h>
#include <pxr/usd/usdLux/diskLight.h>
#include <pxr/usd/usdLux/distantLight.h>
#include <pxr/usd/usdLux/domeLight.h>
#include <pxr/usd/usdLux/domeLight_1.h>
#include <pxr/usd/usdLux/lightAPI.h>
#include <pxr/usd/usdLux/rectLight.h>
#include <pxr/usd/usdLux/sphereLight.h>
#include <pxr/usd/usdLux/tokens.h>
#include <pxr/usd/usdShade/shader.h>
#include <pxr/usd/usdShade/utils.h>

namespace pv3d
{
namespace
{
const TfToken kPreviewSurface("UsdPreviewSurface");
const TfToken kUvTexture("UsdUVTexture");
const TfToken kTransform2d("UsdTransform2d");

template <typename T>
bool GetValue(const UsdAttribute& attribute, UsdTimeCode time, T& out)
{
    VtValue value;
    if (!attribute || !attribute.Get(&value, time))
    {
        return false;
    }
    if (value.IsHolding<T>())
    {
        out = value.UncheckedGet<T>();
        return true;
    }
    if (value.CanCast<T>())
    {
        out = value.Cast<T>().template UncheckedGet<T>();
        return true;
    }
    return false;
}

uint32_t WrapFrom(const TfToken& token)
{
    if (token == TfToken("black"))
    {
        return PV3D_WRAP_BLACK;
    }
    if (token == TfToken("clamp"))
    {
        return PV3D_WRAP_CLAMP;
    }
    if (token == TfToken("repeat"))
    {
        return PV3D_WRAP_REPEAT;
    }
    if (token == TfToken("mirror"))
    {
        return PV3D_WRAP_MIRROR;
    }
    return PV3D_WRAP_USE_METADATA;
}

uint32_t ChannelFrom(const TfToken& outputName)
{
    if (outputName == TfToken("r"))
    {
        return PV3D_CHANNEL_R;
    }
    if (outputName == TfToken("g"))
    {
        return PV3D_CHANNEL_G;
    }
    if (outputName == TfToken("b"))
    {
        return PV3D_CHANNEL_B;
    }
    if (outputName == TfToken("a"))
    {
        return PV3D_CHANNEL_A;
    }
    return PV3D_CHANNEL_RGB;
}

/// Follows the st input of a UsdUVTexture through an optional UsdTransform2d to the primvar reader's varname.
void ResolveTextureCoordinates(const UsdShadeShader& texture, UsdTimeCode time, TextureData& data)
{
    const UsdShadeInput st = texture.GetInput(TfToken("st"));
    if (!st)
    {
        return;
    }
    for (const UsdAttribute& attribute : st.GetValueProducingAttributes(true))
    {
        UsdShadeShader source(attribute.GetPrim());
        TfToken id;
        source.GetShaderId(&id);
        if (id == kTransform2d)
        {
            GfVec2f translation(0.0f), scale(1.0f);
            float rotation = 0.0f;
            GetValue(source.GetInput(TfToken("translation")).GetAttr(), time, translation);
            GetValue(source.GetInput(TfToken("scale")).GetAttr(), time, scale);
            GetValue(source.GetInput(TfToken("rotation")).GetAttr(), time, rotation);
            data.info.uv_translation[0] = translation[0];
            data.info.uv_translation[1] = translation[1];
            data.info.uv_scale[0] = scale[0];
            data.info.uv_scale[1] = scale[1];
            data.info.uv_rotation_degrees = rotation;
            const UsdShadeInput in = source.GetInput(TfToken("in"));
            if (!in)
            {
                return;
            }
            const UsdShadeAttributeVector readers = in.GetValueProducingAttributes(true);
            if (readers.empty())
            {
                return;
            }
            source = UsdShadeShader(readers.front().GetPrim());
        }
        const UsdShadeInput varname = source.GetInput(TfToken("varname"));
        if (varname)
        {
            for (const UsdAttribute& value : varname.GetValueProducingAttributes(false))
            {
                std::string name;
                TfToken token;
                if (GetValue(value, time, name) && !name.empty())
                {
                    data.uvSet = name;
                }
                else if (GetValue(value, time, token) && !token.IsEmpty())
                {
                    data.uvSet = token.GetString();
                }
            }
        }
        return;
    }
}

pv3d_texture_slot NoTexture()
{
    return pv3d_texture_slot{-1, PV3D_CHANNEL_RGB};
}

void InitMaterial(pv3d_material& m)
{
    m = pv3d_material{};
    m.base_color[0] = m.base_color[1] = m.base_color[2] = 0.18f;
    m.roughness = 0.5f;
    m.opacity = 1.0f;
    m.ior = 1.5f;
    m.clearcoat_roughness = 0.01f;
    m.occlusion = 1.0f;
    for (pv3d_texture_slot* slot : {&m.base_color_texture, &m.emissive_texture, &m.specular_texture, &m.metallic_texture, &m.roughness_texture,
                                    &m.opacity_texture, &m.normal_texture, &m.occlusion_texture, &m.clearcoat_texture, &m.clearcoat_roughness_texture})
    {
        *slot = NoTexture();
    }
    m.volume_density_scale = 1.0f;
    m.volume_albedo[0] = m.volume_albedo[1] = m.volume_albedo[2] = 0.8f;
}

/// Resolves one UsdPreviewSurface input: the constant (authored on the shader input or an interface input) and, when
/// connected to a UsdUVTexture output, the texture slot.
template <typename T>
void ResolveInput(ExtractionState& state, const UsdShadeShader& surface, const char* name, T& constant, pv3d_texture_slot* slot)
{
    const UsdShadeInput input = surface.GetInput(TfToken(name));
    if (!input)
    {
        return;
    }
    GetValue(input.GetAttr(), state.time, constant);
    for (const UsdAttribute& attribute : input.GetValueProducingAttributes(false))
    {
        const auto [baseName, type] = UsdShadeUtils::GetBaseNameAndType(attribute.GetName());
        if (type == UsdShadeAttributeType::Output)
        {
            const UsdShadeShader source(attribute.GetPrim());
            TfToken id;
            source.GetShaderId(&id);
            if (id == kUvTexture && slot != nullptr)
            {
                const UsdShadeInput file = source.GetInput(TfToken("file"));
                SdfAssetPath asset;
                if (file && GetValue(file.GetAttr(), state.time, asset))
                {
                    slot->texture_index = TextureIndexForAsset(state, source.GetPath().GetString(), asset);
                    slot->channel = ChannelFrom(baseName);
                    if (slot->texture_index >= 0)
                    {
                        TextureData& data = state.textures[static_cast<size_t>(slot->texture_index)];
                        TfToken wrap;
                        if (GetValue(source.GetInput(TfToken("wrapS")).GetAttr(), state.time, wrap))
                        {
                            data.info.wrap_s = WrapFrom(wrap);
                        }
                        if (GetValue(source.GetInput(TfToken("wrapT")).GetAttr(), state.time, wrap))
                        {
                            data.info.wrap_t = WrapFrom(wrap);
                        }
                        GfVec4f v;
                        if (GetValue(source.GetInput(TfToken("scale")).GetAttr(), state.time, v))
                        {
                            std::copy(v.data(), v.data() + 4, data.info.scale);
                        }
                        if (GetValue(source.GetInput(TfToken("bias")).GetAttr(), state.time, v))
                        {
                            std::copy(v.data(), v.data() + 4, data.info.bias);
                        }
                        if (GetValue(source.GetInput(TfToken("fallback")).GetAttr(), state.time, v))
                        {
                            std::copy(v.data(), v.data() + 4, data.info.fallback);
                        }
                        TfToken colorSpace;
                        if (GetValue(source.GetInput(TfToken("sourceColorSpace")).GetAttr(), state.time, colorSpace))
                        {
                            data.info.color_space = colorSpace == TfToken("sRGB") ? PV3D_COLOR_SPACE_SRGB
                                                  : colorSpace == TfToken("raw") ? PV3D_COLOR_SPACE_RAW
                                                                                 : PV3D_COLOR_SPACE_AUTO;
                        }
                        ResolveTextureCoordinates(source, state.time, data);
                    }
                }
            }
        }
        else
        {
            GetValue(attribute, state.time, constant); // an interface input carries the value
        }
        break;
    }
}

void ResolveColor(ExtractionState& state, const UsdShadeShader& surface, const char* name, float* rgb, pv3d_texture_slot* slot)
{
    GfVec3f value(rgb[0], rgb[1], rgb[2]);
    ResolveInput(state, surface, name, value, slot);
    rgb[0] = value[0];
    rgb[1] = value[1];
    rgb[2] = value[2];
}
} // namespace

int32_t TextureIndexForAsset(ExtractionState& state, const std::string& key, const SdfAssetPath& asset)
{
    const auto found = state.textureIndex.find(key);
    if (found != state.textureIndex.end())
    {
        return found->second;
    }
    if (asset.GetAssetPath().empty())
    {
        return -1;
    }
    TextureData data;
    data.key = key;
    data.assetPath = asset.GetAssetPath();
    data.resolvedPath = asset.GetResolvedPath();
    data.info.scale[0] = data.info.scale[1] = data.info.scale[2] = data.info.scale[3] = 1.0f;
    data.info.fallback[3] = 1.0f;
    data.info.uv_scale[0] = data.info.uv_scale[1] = 1.0f;
    if (data.assetPath.find("<UDIM>") != std::string::npos)
    {
        data.info.flags |= PV3D_TEXTURE_UDIM;
    }
    if (!data.resolvedPath.empty() && IsAssetPathAllowed(data.resolvedPath))
    {
        data.info.flags |= PV3D_TEXTURE_RESOLVED;
        if (const std::shared_ptr<ArAsset> file = ArGetResolver().OpenAsset(ArResolvedPath(data.resolvedPath)))
        {
            data.info.byte_size = file->GetSize();
        }
    }
    else
    {
        if (!IsAssetPathAllowed(data.assetPath))
        {
            data.info.flags |= PV3D_TEXTURE_REFUSED;
            state.Warn("Skipped texture '" + data.assetPath + "': network, device and URL asset paths are not allowed.");
        }
        else
        {
            state.Warn("Texture '" + data.assetPath + "' (" + key + ") was not found.");
        }
        data.resolvedPath.clear();
    }
    const int32_t index = static_cast<int32_t>(state.textures.size());
    state.textures.push_back(std::move(data));
    state.textureIndex.emplace(key, index);
    return index;
}

int32_t MaterialIndexFor(ExtractionState& state, const UsdShadeMaterial& material)
{
    const std::string path = material.GetPath().GetString();
    const auto found = state.materialIndex.find(path);
    if (found != state.materialIndex.end())
    {
        return found->second;
    }
    MaterialData data;
    data.path = path;
    pv3d_material& m = data.material;
    InitMaterial(m);

    const UsdShadeShader surface = material.ComputeSurfaceSource({UsdShadeTokens->universalRenderContext});
    TfToken id;
    if (surface && surface.GetShaderId(&id) && id == kPreviewSurface)
    {
        m.flags |= PV3D_MATERIAL_PREVIEW_SURFACE;
        ResolveColor(state, surface, "diffuseColor", m.base_color, &m.base_color_texture);
        ResolveColor(state, surface, "emissiveColor", m.emissive, &m.emissive_texture);
        ResolveColor(state, surface, "specularColor", m.specular_color, &m.specular_texture);
        ResolveInput(state, surface, "metallic", m.metallic, &m.metallic_texture);
        ResolveInput(state, surface, "roughness", m.roughness, &m.roughness_texture);
        ResolveInput(state, surface, "opacity", m.opacity, &m.opacity_texture);
        ResolveInput(state, surface, "opacityThreshold", m.opacity_threshold, nullptr);
        ResolveInput(state, surface, "ior", m.ior, nullptr);
        ResolveInput(state, surface, "clearcoat", m.clearcoat, &m.clearcoat_texture);
        ResolveInput(state, surface, "clearcoatRoughness", m.clearcoat_roughness, &m.clearcoat_roughness_texture);
        ResolveInput(state, surface, "displacement", m.displacement, nullptr);
        ResolveInput(state, surface, "occlusion", m.occlusion, &m.occlusion_texture);
        GfVec3f normal(0.0f, 0.0f, 1.0f);
        ResolveInput(state, surface, "normal", normal, &m.normal_texture);
        int specularWorkflow = 0;
        ResolveInput(state, surface, "useSpecularWorkflow", specularWorkflow, nullptr);
        if (specularWorkflow != 0)
        {
            m.flags |= PV3D_MATERIAL_SPECULAR_WORKFLOW;
        }
    }
    else if (surface)
    {
        state.Warn("Material '" + path + "' uses '" + id.GetString() + "' (only UsdPreviewSurface is supported); default shading is used.");
    }

    // Volume material convention (engine-authored default volume material): inputs on the Material prim.
    const UsdShadeInput density = material.GetInput(TfToken("densityScale"));
    if (density)
    {
        m.flags |= PV3D_MATERIAL_VOLUME;
        GetValue(density.GetAttr(), state.time, m.volume_density_scale);
        GfVec3f albedo(m.volume_albedo[0], m.volume_albedo[1], m.volume_albedo[2]);
        GfVec3f emission(0.0f);
        if (const UsdShadeInput input = material.GetInput(TfToken("albedo")))
        {
            GetValue(input.GetAttr(), state.time, albedo);
        }
        if (const UsdShadeInput input = material.GetInput(TfToken("emission")))
        {
            GetValue(input.GetAttr(), state.time, emission);
        }
        std::copy(albedo.data(), albedo.data() + 3, m.volume_albedo);
        std::copy(emission.data(), emission.data() + 3, m.volume_emission);
    }

    // Clamp to the ranges the managed DTO validates.
    const auto unit = [](float& v) { v = std::isfinite(v) ? std::clamp(v, 0.0f, 1.0f) : 0.0f; };
    const auto nonNegative = [](float* v) {
        for (int i = 0; i < 3; ++i)
        {
            v[i] = std::isfinite(v[i]) ? std::max(v[i], 0.0f) : 0.0f;
        }
    };
    unit(m.metallic);
    unit(m.roughness);
    unit(m.opacity);
    unit(m.opacity_threshold);
    unit(m.clearcoat);
    unit(m.clearcoat_roughness);
    nonNegative(m.base_color);
    nonNegative(m.emissive);
    nonNegative(m.specular_color);
    m.ior = std::isfinite(m.ior) ? std::max(m.ior, 1.0f) : 1.5f;

    const int32_t index = static_cast<int32_t>(state.materials.size());
    state.materials.push_back(std::move(data));
    state.materialIndex.emplace(path, index);
    return index;
}

void ExtractCamera(ExtractionState& state, const UsdPrim& prim, double metersPerUnit)
{
    CameraData data;
    data.path = prim.GetPath().GetString();
    data.camera = ReadCamera(prim, metersPerUnit, state.time);
    state.cameras.push_back(std::move(data));
}

namespace
{

// The lat-long texture of a dome light (the only layout the renderers know; "automatic" files are lat-long in practice).
int32_t DomeTexture(ExtractionState& state, const std::string& path, const UsdAttribute& file, const UsdAttribute& format)
{
    SdfAssetPath texture;
    if (!file.Get(&texture, state.time) || texture.GetAssetPath().empty())
    {
        return -1;
    }
    TfToken layout;
    if (format.Get(&layout, state.time) && layout != UsdLuxTokens->automatic && layout != UsdLuxTokens->latlong)
    {
        state.warnings.push_back("The texture of dome light " + path + " is not shown: its layout \"" + layout.GetString() + "\" is not supported (only latlong is).");
        return -1;
    }
    return TextureIndexForAsset(state, path, texture);
}

} // namespace

void ExtractLight(ExtractionState& state, const UsdPrim& prim)
{
    const UsdLuxLightAPI api(prim);
    LightData data;
    data.path = prim.GetPath().GetString();
    pv3d_light& l = data.light;
    l.color[0] = l.color[1] = l.color[2] = 1.0f;
    l.intensity = 1.0f;
    l.color_temperature = 6500.0f;
    l.dome_texture_index = -1;
    const UsdTimeCode time = state.time;
    GfVec3f color(1.0f);
    api.GetColorAttr().Get(&color, time);
    std::copy(color.data(), color.data() + 3, l.color);
    api.GetIntensityAttr().Get(&l.intensity, time);
    api.GetExposureAttr().Get(&l.exposure, time);
    bool enableTemperature = false, normalize = false;
    api.GetEnableColorTemperatureAttr().Get(&enableTemperature, time);
    api.GetColorTemperatureAttr().Get(&l.color_temperature, time);
    api.GetNormalizeAttr().Get(&normalize, time);
    l.flags = (enableTemperature ? 1u : 0u) | (normalize ? 2u : 0u);

    if (const UsdLuxDistantLight distant{prim})
    {
        l.kind = PV3D_LIGHT_DISTANT;
        l.angle = 0.53f;
        distant.GetAngleAttr().Get(&l.angle, time);
    }
    else if (const UsdLuxSphereLight sphere{prim})
    {
        l.kind = PV3D_LIGHT_SPHERE;
        l.radius = 0.5f;
        sphere.GetRadiusAttr().Get(&l.radius, time);
        bool point = false;
        sphere.GetTreatAsPointAttr().Get(&point, time);
        l.flags |= point ? 4u : 0u;
    }
    else if (const UsdLuxRectLight rect{prim})
    {
        l.kind = PV3D_LIGHT_RECT;
        l.width = l.height = 1.0f;
        rect.GetWidthAttr().Get(&l.width, time);
        rect.GetHeightAttr().Get(&l.height, time);
    }
    else if (const UsdLuxDiskLight disk{prim})
    {
        l.kind = PV3D_LIGHT_DISK;
        l.radius = 0.5f;
        disk.GetRadiusAttr().Get(&l.radius, time);
    }
    else if (const UsdLuxCylinderLight cylinder{prim})
    {
        l.kind = PV3D_LIGHT_CYLINDER;
        l.radius = 0.5f;
        l.length = 1.0f;
        cylinder.GetRadiusAttr().Get(&l.radius, time);
        cylinder.GetLengthAttr().Get(&l.length, time);
    }
    else if (const UsdLuxDomeLight dome{prim})
    {
        l.kind = PV3D_LIGHT_DOME;
        l.dome_texture_index = DomeTexture(state, data.path, dome.GetTextureFileAttr(), dome.GetTextureFormatAttr());
    }
    else if (const UsdLuxDomeLight_1 dome1{prim})
    {
        l.kind = PV3D_LIGHT_DOME;
        l.dome_texture_index = DomeTexture(state, data.path, dome1.GetTextureFileAttr(), dome1.GetTextureFormatAttr());
        TfToken pole = UsdLuxTokens->scene;
        dome1.GetPoleAxisAttr().Get(&pole, time);
        const bool stageIsZUp = UsdGeomGetStageUpAxis(prim.GetStage()) == UsdGeomTokens->z;
        l.flags |= pole == UsdLuxTokens->Z || (pole == UsdLuxTokens->scene && stageIsZUp) ? 16u : 0u;
    }
    else
    {
        return; // geometry/portal/plugin lights are not represented
    }
    state.lights.push_back(std::move(data));
}

} // namespace pv3d
