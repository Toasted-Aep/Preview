// Scene edits: common transforms (with op-stack rewrite), visibility, UsdPreviewSurface channel values and texture
// connections, duplication, cameras and stage up-axis reorientation. Every edit records the scene description it is
// about to change (undo.h) before authoring into the edit target and returns the previous value.
#include "undo.h"

#include <pxr/base/tf/stringUtils.h>
#include <pxr/usd/sdf/copyUtils.h>
#include <pxr/usd/usd/primRange.h>
#include <pxr/usd/usd/references.h>
#include <pxr/usd/usdGeom/camera.h>
#include <pxr/usd/usdGeom/imageable.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdGeom/tokens.h>
#include <pxr/usd/usdGeom/xformable.h>
#include <pxr/usd/usdGeom/xformCommonAPI.h>
#include <pxr/usd/usdShade/material.h>
#include <pxr/usd/usdShade/shader.h>

#include <algorithm>
#include <set>

namespace pv3d
{
namespace
{
const TfToken kUpAxisOp("xformOp:rotateX:previewCloneUpAxis");
const TfToken kUpAxisSuffix("previewCloneUpAxis");

bool IsXformProperty(const TfToken& name)
{
    return TfStringStartsWith(name.GetString(), "xformOp");
}

UsdPrim EditablePrim(const StageState& state, const char* path)
{
    const UsdPrim prim = GetPrim(state, path);
    Require(!prim.IsInstanceProxy(), PV3D_E_INVALID_OPERATION,
            "'" + prim.GetPath().GetString() + "' is inside an instance; instance proxies cannot be edited.");
    return prim;
}

double MetersPerUnit(const UsdStageRefPtr& stage)
{
    const double value = UsdGeomGetStageMetersPerUnit(stage);
    return std::isfinite(value) && value > 0.0 ? value : 0.01;
}

/// Reads the local transform as common TRS; *flags receives PV3D_XFORM_*.
pv3d_xform ReadCommonXform(const UsdPrim& prim, UsdTimeCode time, uint32_t* flags)
{
    const UsdGeomXformable xformable(prim);
    Require(static_cast<bool>(xformable), PV3D_E_INVALID_ARGUMENT, "'" + prim.GetPath().GetString() + "' is not xformable.");
    bool resets = false;
    const std::vector<UsdGeomXformOp> ops = xformable.GetOrderedXformOps(&resets);
    uint32_t bits = 0;
    if (!ops.empty())
    {
        bits |= PV3D_XFORM_HAS_OPS;
    }
    if (resets)
    {
        bits |= PV3D_XFORM_RESETS_STACK;
    }
    if (xformable.TransformMightBeTimeVarying())
    {
        bits |= PV3D_XFORM_TIME_VARYING;
    }
    GfVec3d translate(0.0);
    GfVec3f rotate(0.0f);
    GfVec3f scale(1.0f);
    GfVec3f pivot(0.0f);
    UsdGeomXformCommonAPI::RotationOrder order = UsdGeomXformCommonAPI::RotationOrderXYZ;
    const UsdGeomXformCommonAPI api(prim);
    bool compatible = static_cast<bool>(api) && api.GetXformVectors(&translate, &rotate, &scale, &pivot, &order, time);
    if (compatible && order != UsdGeomXformCommonAPI::RotationOrderXYZ)
    {
        compatible = false;
    }
    if (!compatible)
    {
        GfMatrix4d local(1.0);
        bool ignored = false;
        xformable.GetLocalTransformation(&local, &ignored, time);
        DecomposeToCommon(local, translate, rotate, scale);
        pivot = GfVec3f(0.0f);
    }
    else
    {
        bits |= PV3D_XFORM_COMMON_COMPATIBLE;
    }
    if (flags != nullptr)
    {
        *flags = bits;
    }
    pv3d_xform out{};
    for (int i = 0; i < 3; ++i)
    {
        out.translate[i] = translate[i];
        out.rotate_xyz_degrees[i] = rotate[i];
        out.scale[i] = scale[i];
        out.pivot[i] = pivot[i];
    }
    return out;
}

// ------------------------------------------------------------------------------------------------------------------
// Materials
// ------------------------------------------------------------------------------------------------------------------

struct ChannelSpec
{
    std::vector<TfToken> inputs; // shader input names (without "inputs:")
    uint32_t kind = PV3D_MATVALUE_NONE;
};

struct SurfaceContext
{
    UsdShadeMaterial material;
    UsdShadeShader surface;
    ChannelSpec channel;
};

/// The input that actually holds the value: the shader input, or the Material interface input it is connected to.
UsdShadeInput EffectiveInput(const UsdShadeShader& surface, const TfToken& name)
{
    const UsdShadeInput input = surface.GetInput(name);
    if (!input)
    {
        return input;
    }
    for (const UsdShadeConnectionSourceInfo& source : input.GetConnectedSources())
    {
        if (source.sourceType == UsdShadeAttributeType::Input && source.source.GetPrim().IsA<UsdShadeMaterial>())
        {
            const UsdShadeInput interfaceInput = source.source.GetInput(source.sourceName);
            if (interfaceInput)
            {
                return interfaceInput;
            }
        }
    }
    return input;
}

/// The connected UsdUVTexture output of an input ("" when not connected to a texture) and its asset path.
std::string TextureSource(const UsdShadeInput& input, std::string* assetPath)
{
    if (!input)
    {
        return {};
    }
    for (const UsdShadeConnectionSourceInfo& source : input.GetConnectedSources())
    {
        const UsdShadeShader shader(source.source.GetPrim());
        TfToken id;
        if (source.sourceType == UsdShadeAttributeType::Output && shader && shader.GetShaderId(&id) && id == TfToken("UsdUVTexture"))
        {
            if (assetPath != nullptr)
            {
                SdfAssetPath file;
                if (const UsdShadeInput fileInput = shader.GetInput(TfToken("file")))
                {
                    fileInput.Get(&file);
                }
                *assetPath = file.GetAssetPath();
            }
            return shader.GetPath().AppendProperty(TfToken("outputs:" + source.sourceName.GetString())).GetString();
        }
    }
    return {};
}

int UseSpecularWorkflow(const UsdShadeShader& surface)
{
    int value = 0;
    const UsdShadeInput input = EffectiveInput(surface, TfToken("useSpecularWorkflow"));
    if (input)
    {
        input.Get(&value);
    }
    return value;
}

SurfaceContext ResolveSurface(const StageState& state, const char* materialPath, uint32_t channel)
{
    SurfaceContext context;
    const UsdPrim prim = EditablePrim(state, materialPath);
    context.material = UsdShadeMaterial(prim);
    Require(static_cast<bool>(context.material), PV3D_E_INVALID_ARGUMENT, "'" + prim.GetPath().GetString() + "' is not a material.");
    context.surface = context.material.ComputeSurfaceSource({UsdShadeTokens->universalRenderContext});
    TfToken id;
    Require(context.surface && context.surface.GetShaderId(&id) && id == TfToken("UsdPreviewSurface"), PV3D_E_UNSUPPORTED,
            "'" + prim.GetPath().GetString() + "' has no UsdPreviewSurface; only UsdPreviewSurface materials can be edited.");
    switch (channel)
    {
    case PV3D_MATERIAL_CHANNEL_DIFFUSE:
        context.channel = {{TfToken("diffuseColor")}, PV3D_MATVALUE_COLOR};
        break;
    case PV3D_MATERIAL_CHANNEL_EMISSIVE:
        context.channel = {{TfToken("emissiveColor")}, PV3D_MATVALUE_COLOR};
        break;
    case PV3D_MATERIAL_CHANNEL_SPECULAR:
        context.channel = UseSpecularWorkflow(context.surface) != 0 ? ChannelSpec{{TfToken("specularColor")}, PV3D_MATVALUE_COLOR}
                                                                    : ChannelSpec{{TfToken("metallic"), TfToken("roughness")}, PV3D_MATVALUE_METALLIC_ROUGHNESS};
        break;
    case PV3D_MATERIAL_CHANNEL_OPACITY:
        context.channel = {{TfToken("opacity")}, PV3D_MATVALUE_SCALAR};
        break;
    default:
        Fail(PV3D_E_INVALID_ARGUMENT, "Unknown material channel.");
    }
    return context;
}

/// UsdPreviewSurface defaults for unauthored inputs.
GfVec3f DefaultColor(const TfToken& name)
{
    return name == TfToken("diffuseColor") ? GfVec3f(0.18f) : GfVec3f(0.0f);
}

float DefaultScalar(const TfToken& name)
{
    return name == TfToken("roughness") ? 0.5f : name == TfToken("opacity") ? 1.0f : 0.0f;
}

/// Reads a channel: value + packed text (source path(s), asset path).
pv3d_material_value ReadChannel(const SurfaceContext& context, PackedStrings& text)
{
    pv3d_material_value value{};
    value.kind = context.channel.kind;
    std::vector<std::string> sources;
    std::string asset;
    for (size_t i = 0; i < context.channel.inputs.size(); ++i)
    {
        const TfToken& name = context.channel.inputs[i];
        const UsdShadeInput input = EffectiveInput(context.surface, name);
        if (context.channel.kind == PV3D_MATVALUE_COLOR)
        {
            GfVec3f color = DefaultColor(name);
            if (input)
            {
                input.Get(&color);
            }
            std::copy(color.data(), color.data() + 3, value.value);
        }
        else
        {
            float scalar = DefaultScalar(name);
            if (input)
            {
                input.Get(&scalar);
            }
            value.value[i] = scalar;
        }
        std::string inputAsset;
        sources.push_back(TextureSource(input, &inputAsset));
        if (asset.empty())
        {
            asset = inputAsset;
        }
    }
    const bool connected = std::any_of(sources.begin(), sources.end(), [](const std::string& s) { return !s.empty(); });
    if (connected)
    {
        value.kind = PV3D_MATVALUE_TEXTURE;
    }
    text.Add(connected ? TfStringJoin(sources, ";") : std::string());
    text.Add(asset);
    return value;
}

void RequireFiniteValues(const float* values, int count)
{
    for (int i = 0; i < count; ++i)
    {
        Require(std::isfinite(values[i]), PV3D_E_INVALID_ARGUMENT, "The material value must be finite.");
    }
}

// ------------------------------------------------------------------------------------------------------------------
// Duplicate
// ------------------------------------------------------------------------------------------------------------------

std::string UniqueSiblingName(const UsdPrim& source, const SdfLayerHandle& layer)
{
    std::set<std::string> taken;
    const UsdPrim parent = source.GetParent();
    for (const UsdPrim& child : parent.GetAllChildren())
    {
        taken.insert(child.GetName().GetString());
    }
    if (const SdfPrimSpecHandle parentSpec = parent.IsPseudoRoot() ? layer->GetPseudoRoot() : layer->GetPrimAtPath(parent.GetPath()))
    {
        for (const SdfPrimSpecHandle& child : parentSpec->GetNameChildren())
        {
            taken.insert(child->GetName());
        }
    }
    const std::string base = source.GetName().GetString() + "_copy";
    std::string candidate = base;
    for (int n = 2; taken.count(candidate) != 0; ++n)
    {
        candidate = base + std::to_string(n);
    }
    return candidate;
}

/// True when every opinion of the subtree that lives in the root layer stack comes from the edit layer itself (so a
/// spec copy reproduces the composed result; opinions brought in by arcs are carried by the copied arcs).
bool SubtreeOwnedByLayer(const UsdPrim& source, const SdfLayerHandle& layer, const UsdStageRefPtr& stage)
{
    if (!layer->GetPrimAtPath(source.GetPath()))
    {
        return false;
    }
    const SdfLayerHandleVector stack = stage->GetLayerStack(true);
    const std::set<SdfLayerHandle> rootStack(stack.begin(), stack.end());
    for (const UsdPrim& prim : UsdPrimRange(source, UsdPrimAllPrimsPredicate))
    {
        for (const SdfPrimSpecHandle& spec : prim.GetPrimStack())
        {
            if (spec && spec->GetLayer() != layer && rootStack.count(spec->GetLayer()) != 0)
            {
                return false;
            }
        }
    }
    return true;
}

void RemoveXformOpAttributes(const SdfLayerHandle& layer, const SdfPath& path)
{
    const SdfPrimSpecHandle spec = layer->GetPrimAtPath(path);
    if (!spec)
    {
        return;
    }
    std::vector<SdfPropertySpecHandle> remove;
    for (const SdfPropertySpecHandle& property : spec->GetProperties())
    {
        if (TfStringStartsWith(property->GetName(), "xformOp:"))
        {
            remove.push_back(property);
        }
    }
    for (const SdfPropertySpecHandle& property : remove)
    {
        spec->RemoveProperty(property);
    }
}
} // namespace

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_xform_get(pv3d_stage stage, const char* primPathUtf8, double timeCode, pv3d_xform* outValue, uint32_t* outFlags) noexcept
{
    return Guarded("pv3d_xform_get", [&] {
        RequireArg(outValue, "outValue");
        const std::shared_ptr<StageState> state = GetStage(stage);
        *outValue = ReadCommonXform(GetPrim(*state, primPathUtf8), ToTimeCode(timeCode), outFlags);
    });
}

PV3D_API pv3d_status pv3d_xform_set(pv3d_stage stage, const char* primPathUtf8, double timeCode, const pv3d_xform* value, pv3d_xform* outPrevious, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_xform_set", [&] {
        RequireArg(value, "value");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = EditablePrim(*state, primPathUtf8);
        for (int i = 0; i < 3; ++i)
        {
            Require(std::isfinite(value->translate[i]) && std::isfinite(value->rotate_xyz_degrees[i]) && std::isfinite(value->scale[i]) &&
                        std::isfinite(value->pivot[i]),
                    PV3D_E_INVALID_ARGUMENT, "The transform must be finite.");
        }
        const UsdTimeCode time = ToTimeCode(timeCode);
        uint32_t flags = 0;
        const pv3d_xform previous = ReadCommonXform(prim, time, &flags);
        const UsdGeomXformable xformable(prim);
        bool resets = false;
        bool animated = false;
        for (const UsdGeomXformOp& op : xformable.GetOrderedXformOps(&resets))
        {
            animated |= op.GetNumTimeSamples() > 0;
        }
        UndoBuilder undo(*state);
        undo.CaptureProperties(prim.GetPath(), IsXformProperty);
        if ((flags & PV3D_XFORM_COMMON_COMPATIBLE) == 0)
        {
            // Rewrite the op stack to the common stack (the old stack is in the undo record).
            xformable.ClearXformOpOrder();
            RemoveXformOpAttributes(undo.Layer(), prim.GetPath());
            if (resets)
            {
                xformable.SetResetXformStack(true);
            }
        }
        const UsdTimeCode authorTime = animated && !time.IsDefault() ? time : UsdTimeCode::Default();
        const bool ok = UsdGeomXformCommonAPI(prim).SetXformVectors(
            GfVec3d(value->translate[0], value->translate[1], value->translate[2]),
            GfVec3f(value->rotate_xyz_degrees[0], value->rotate_xyz_degrees[1], value->rotate_xyz_degrees[2]),
            GfVec3f(value->scale[0], value->scale[1], value->scale[2]), GfVec3f(value->pivot[0], value->pivot[1], value->pivot[2]),
            UsdGeomXformCommonAPI::RotationOrderXYZ, authorTime);
        // On failure the UndoBuilder destructor restores the recorded op stack.
        Require(ok, PV3D_E_INTERNAL, "UsdGeomXformCommonAPI::SetXformVectors failed for '" + prim.GetPath().GetString() + "'.");
        undo.Commit(outUndoToken);
        if (outPrevious != nullptr)
        {
            *outPrevious = previous;
        }
    });
}

PV3D_API pv3d_status pv3d_visibility_set(pv3d_stage stage, const char* primPathUtf8, int32_t invisible, int32_t* outPreviousInvisible, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_visibility_set", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = EditablePrim(*state, primPathUtf8);
        const UsdGeomImageable imageable(prim);
        Require(static_cast<bool>(imageable), PV3D_E_INVALID_ARGUMENT, "'" + prim.GetPath().GetString() + "' is not imageable.");
        TfToken current;
        imageable.GetVisibilityAttr().Get(&current, UsdTimeCode::EarliestTime());
        UndoBuilder undo(*state);
        undo.CaptureProperties(prim.GetPath(), [](const TfToken& name) { return name == UsdGeomTokens->visibility; });
        const UsdAttribute attribute = imageable.CreateVisibilityAttr();
        attribute.Clear(); // animated visibility becomes a constant
        attribute.Set(invisible != 0 ? UsdGeomTokens->invisible : UsdGeomTokens->inherited);
        undo.Commit(outUndoToken);
        if (outPreviousInvisible != nullptr)
        {
            *outPreviousInvisible = current == UsdGeomTokens->invisible ? 1 : 0;
        }
    });
}

PV3D_API pv3d_status pv3d_material_get_channel(pv3d_stage stage, const char* materialPathUtf8, uint32_t channel, pv3d_material_value* outValue, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_material_get_channel", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const SurfaceContext context = ResolveSurface(*state, materialPathUtf8, channel);
        PackedStrings list;
        const pv3d_material_value value = ReadChannel(context, list);
        WritePacked(list, text, capacity, required, nullptr);
        if (outValue != nullptr)
        {
            *outValue = value;
        }
    });
}

PV3D_API pv3d_status pv3d_material_set_channel(pv3d_stage stage, const char* materialPathUtf8, uint32_t channel, const pv3d_material_value* value, pv3d_material_value* outPrevious, char* text, uint32_t capacity, uint32_t* required, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_material_set_channel", [&] {
        RequireArg(value, "value");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const SurfaceContext context = ResolveSurface(*state, materialPathUtf8, channel);
        const uint32_t kind = value->kind;
        Require(kind == context.channel.kind || kind == PV3D_MATVALUE_TEXTURE || kind == PV3D_MATVALUE_DETACH, PV3D_E_INVALID_ARGUMENT,
                "The value kind does not match the channel.");
        std::vector<SdfPath> sources;
        if (kind == PV3D_MATVALUE_TEXTURE)
        {
            const std::string sourceText = ArgString(value->source_path, "value->source_path");
            std::vector<std::string> parts = TfStringSplit(sourceText, ";");
            if (parts.size() == 1)
            {
                parts.resize(context.channel.inputs.size(), parts[0]);
            }
            Require(parts.size() == context.channel.inputs.size(), PV3D_E_INVALID_ARGUMENT, "Expected one source path per input (separated by ';').");
            for (const std::string& part : parts)
            {
                if (part.empty())
                {
                    sources.emplace_back();
                    continue;
                }
                Require(SdfPath::IsValidPathString(part), PV3D_E_INVALID_ARGUMENT, "'" + part + "' is not a valid property path.");
                const SdfPath path(part);
                Require(path.IsPropertyPath() && state->stage->GetPrimAtPath(path.GetPrimPath()), PV3D_E_NOT_FOUND, "The texture output '" + part + "' does not exist.");
                sources.push_back(path);
            }
        }
        else if (kind == PV3D_MATVALUE_COLOR)
        {
            RequireFiniteValues(value->value, 3);
            Require(value->value[0] >= 0 && value->value[1] >= 0 && value->value[2] >= 0, PV3D_E_INVALID_ARGUMENT, "Colours must be non-negative.");
        }
        else if (kind == PV3D_MATVALUE_SCALAR || kind == PV3D_MATVALUE_METALLIC_ROUGHNESS)
        {
            const int count = kind == PV3D_MATVALUE_SCALAR ? 1 : 2;
            RequireFiniteValues(value->value, count);
            for (int i = 0; i < count; ++i)
            {
                Require(value->value[i] >= 0.0f && value->value[i] <= 1.0f, PV3D_E_INVALID_ARGUMENT, "Scalar material values must be within 0..1.");
            }
        }

        // Previous value first (the text buffer is checked before anything is authored).
        PackedStrings previousText;
        const pv3d_material_value previous = ReadChannel(context, previousText);
        if (text != nullptr || required != nullptr)
        {
            WritePacked(previousText, text, capacity, required, nullptr);
        }

        UndoBuilder undo(*state);
        std::set<std::string> names;
        std::set<SdfPath> prims;
        for (const TfToken& input : context.channel.inputs)
        {
            names.insert("inputs:" + input.GetString());
            prims.insert(context.surface.GetPath());
            if (const UsdShadeInput effective = EffectiveInput(context.surface, input))
            {
                names.insert(effective.GetAttr().GetName().GetString());
                prims.insert(effective.GetPrim().GetPath());
            }
        }
        for (const SdfPath& path : prims)
        {
            undo.CaptureProperties(path, [names](const TfToken& name) { return names.count(name.GetString()) != 0; });
        }
        for (size_t i = 0; i < context.channel.inputs.size(); ++i)
        {
            const TfToken& name = context.channel.inputs[i];
            UsdShadeInput input = EffectiveInput(context.surface, name);
            if (!input)
            {
                UsdShadeShader surface = context.surface;
                input = surface.CreateInput(name, context.channel.kind == PV3D_MATVALUE_COLOR ? SdfValueTypeNames->Color3f : SdfValueTypeNames->Float);
            }
            switch (kind)
            {
            case PV3D_MATVALUE_COLOR:
                input.Set(GfVec3f(value->value[0], value->value[1], value->value[2]));
                break;
            case PV3D_MATVALUE_SCALAR:
            case PV3D_MATVALUE_METALLIC_ROUGHNESS:
                input.Set(value->value[i]);
                break;
            case PV3D_MATVALUE_DETACH:
                input.DisconnectSource();
                break;
            case PV3D_MATVALUE_TEXTURE:
                if (sources[i].IsEmpty())
                {
                    input.DisconnectSource();
                }
                else
                {
                    Require(input.ConnectToSource(sources[i]), PV3D_E_INVALID_ARGUMENT, "Cannot connect '" + sources[i].GetString() + "'.");
                }
                break;
            default:
                Fail(PV3D_E_INVALID_ARGUMENT, "Unknown material value kind.");
            }
        }
        undo.Commit(outUndoToken);
        if (outPrevious != nullptr)
        {
            *outPrevious = previous;
        }
    });
}

PV3D_API pv3d_status pv3d_prim_duplicate(pv3d_stage stage, const char* sourcePathUtf8, const char* newPathUtf8, char* buffer, uint32_t capacity, uint32_t* required, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_prim_duplicate", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim source = EditablePrim(*state, sourcePathUtf8);
        const SdfLayerHandle layer = state->stage->GetEditTarget().GetLayer();
        SdfPath newPath;
        if (newPathUtf8 != nullptr && *newPathUtf8 != '\0')
        {
            newPath = ParsePrimPath(newPathUtf8);
            Require(!state->stage->GetPrimAtPath(newPath) && !layer->GetPrimAtPath(newPath), PV3D_E_INVALID_ARGUMENT, "'" + newPath.GetString() + "' already exists.");
            Require(static_cast<bool>(state->stage->GetPrimAtPath(newPath.GetParentPath())), PV3D_E_NOT_FOUND, "The parent of '" + newPath.GetString() + "' does not exist.");
            Require(!newPath.HasPrefix(source.GetPath()), PV3D_E_INVALID_ARGUMENT, "A prim cannot be duplicated into itself.");
        }
        else
        {
            newPath = source.GetPath().GetParentPath().AppendChild(TfToken(UniqueSiblingName(source, layer)));
        }
        WriteText(newPath.GetString(), buffer, capacity, required);
        if (buffer == nullptr)
        {
            return; // size query: nothing is created
        }
        UndoBuilder undo(*state);
        undo.MarkCreated(newPath);
        if (SubtreeOwnedByLayer(source, layer, state->stage))
        {
            if (newPath.GetParentPath() != SdfPath::AbsoluteRootPath() && !layer->GetPrimAtPath(newPath.GetParentPath()))
            {
                SdfCreatePrimInLayer(layer, newPath.GetParentPath());
            }
            Require(SdfCopySpec(layer, source.GetPath(), layer, newPath), PV3D_E_INTERNAL, "SdfCopySpec failed for '" + source.GetPath().GetString() + "'.");
        }
        else
        {
            const UsdPrim duplicate = state->stage->DefinePrim(newPath, source.GetTypeName());
            Require(static_cast<bool>(duplicate), PV3D_E_INTERNAL, "Cannot define '" + newPath.GetString() + "'.");
            Require(duplicate.GetReferences().AddInternalReference(source.GetPath()), PV3D_E_INTERNAL, "Cannot reference '" + source.GetPath().GetString() + "'.");
        }
        undo.Commit(outUndoToken);
    });
}

PV3D_API pv3d_status pv3d_camera_get(pv3d_stage stage, const char* primPathUtf8, pv3d_camera* outCamera) noexcept
{
    return Guarded("pv3d_camera_get", [&] {
        RequireArg(outCamera, "outCamera");
        const std::shared_ptr<StageState> state = GetStage(stage);
        *outCamera = ReadCamera(GetPrim(*state, primPathUtf8), MetersPerUnit(state->stage));
    });
}

PV3D_API pv3d_status pv3d_camera_add(pv3d_stage stage, const char* primPathUtf8, const pv3d_camera* camera, const float cameraToWorld[16], uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_camera_add", [&] {
        RequireArg(camera, "camera");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const SdfPath path = ParsePrimPath(primPathUtf8);
        Require(!state->stage->GetPrimAtPath(path), PV3D_E_INVALID_ARGUMENT, "'" + path.GetString() + "' already exists.");
        const UsdPrim parent = state->stage->GetPrimAtPath(path.GetParentPath());
        Require(static_cast<bool>(parent), PV3D_E_NOT_FOUND, "The parent of '" + path.GetString() + "' does not exist.");
        Require(!parent.IsInstanceProxy(), PV3D_E_INVALID_OPERATION, "Cannot add a camera inside an instance.");
        UndoBuilder undo(*state);
        undo.MarkCreated(path);
        AuthorCamera(state->stage, path, *camera, cameraToWorld); // a failure is rolled back by ~UndoBuilder
        undo.Commit(outUndoToken);
    });
}

PV3D_API pv3d_status pv3d_camera_set(pv3d_stage stage, const char* primPathUtf8, const pv3d_camera* camera, pv3d_camera* outPrevious, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_camera_set", [&] {
        RequireArg(camera, "camera");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = EditablePrim(*state, primPathUtf8);
        const double mpu = MetersPerUnit(state->stage);
        const pv3d_camera previous = ReadCamera(prim, mpu);
        UndoBuilder undo(*state);
        undo.CaptureProperties(prim.GetPath(), [](const TfToken& name) { return !IsXformProperty(name); });
        WriteCameraAttributes(prim, *camera, mpu);
        undo.Commit(outUndoToken);
        if (outPrevious != nullptr)
        {
            *outPrevious = previous;
        }
    });
}

PV3D_API pv3d_status pv3d_camera_remove(pv3d_stage stage, const char* primPathUtf8, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_camera_remove", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = EditablePrim(*state, primPathUtf8);
        Require(prim.IsA<UsdGeomCamera>(), PV3D_E_INVALID_ARGUMENT, "'" + prim.GetPath().GetString() + "' is not a camera.");
        const SdfLayerHandle layer = state->stage->GetEditTarget().GetLayer();
        UndoBuilder undo(*state);
        if (SubtreeOwnedByLayer(prim, layer, state->stage) && prim.GetPrimStack().size() == 1)
        {
            undo.CaptureSubtree(prim.GetPath());
            Require(state->stage->RemovePrim(prim.GetPath()), PV3D_E_INTERNAL, "Cannot remove '" + prim.GetPath().GetString() + "'.");
        }
        else
        {
            undo.CaptureProperties(prim.GetPath(), [](const TfToken&) { return false; }, {SdfFieldKeys->Active});
            Require(prim.SetActive(false), PV3D_E_INTERNAL, "Cannot deactivate '" + prim.GetPath().GetString() + "'.");
        }
        undo.Commit(outUndoToken);
    });
}

PV3D_API pv3d_status pv3d_stage_set_up_axis(pv3d_stage stage, uint32_t upAxis, uint32_t flags, uint32_t* outPreviousUpAxis, uint64_t* outUndoToken) noexcept
{
    return Guarded("pv3d_stage_set_up_axis", [&] {
        Require(upAxis == PV3D_UP_AXIS_Y || upAxis == PV3D_UP_AXIS_Z, PV3D_E_INVALID_ARGUMENT, "Unknown up axis.");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdStageRefPtr& usd = state->stage;
        const uint32_t previous = StageUpAxis(usd);
        if (outPreviousUpAxis != nullptr)
        {
            *outPreviousUpAxis = previous;
        }
        UndoBuilder undo(*state);
        undo.CaptureLayerField(UsdGeomTokens->upAxis);
        if (previous != upAxis && (flags & PV3D_REORIENT_METADATA_ONLY) == 0)
        {
            // Y -> Z: +90 about X maps +Y onto +Z (row vectors), so the content keeps its look.
            const float angle = upAxis == PV3D_UP_AXIS_Z ? 90.0f : -90.0f;
            std::vector<UsdPrim> targets;
            const UsdPrim defaultPrim = usd->GetDefaultPrim();
            if (defaultPrim && defaultPrim.IsA<UsdGeomXformable>())
            {
                targets.push_back(defaultPrim);
            }
            else
            {
                for (const UsdPrim& root : usd->GetPseudoRoot().GetChildren())
                {
                    if (root.IsA<UsdGeomXformable>())
                    {
                        targets.push_back(root);
                    }
                }
            }
            for (const UsdPrim& target : targets)
            {
                undo.CaptureProperties(target.GetPath(), [](const TfToken& name) { return name == kUpAxisOp || name == UsdGeomTokens->xformOpOrder; });
            }
            for (UsdPrim target : targets)
            {
                const UsdGeomXformable xformable(target);
                bool resets = false;
                std::vector<UsdGeomXformOp> ops = xformable.GetOrderedXformOps(&resets);
                const auto existing = std::find_if(ops.begin(), ops.end(), [](const UsdGeomXformOp& op) { return op.GetName() == kUpAxisOp; });
                if (existing != ops.end())
                {
                    double current = 0.0;
                    VtValue raw;
                    if (existing->GetAttr().Get(&raw) && raw.CanCast<double>())
                    {
                        current = raw.Cast<double>().UncheckedGet<double>();
                    }
                    const double combined = current + angle;
                    if (std::abs(combined) < 1e-4)
                    {
                        ops.erase(existing);
                        xformable.SetXformOpOrder(ops, resets);
                        target.RemoveProperty(kUpAxisOp);
                    }
                    else
                    {
                        existing->GetAttr().Set(static_cast<float>(combined));
                    }
                    continue;
                }
                UsdGeomXformOp op = xformable.AddRotateXOp(UsdGeomXformOp::PrecisionFloat, kUpAxisSuffix);
                Require(static_cast<bool>(op), PV3D_E_INTERNAL, "Cannot add the up-axis rotation to '" + target.GetPath().GetString() + "'.");
                op.Set(angle);
                std::vector<UsdGeomXformOp> reordered{op};
                reordered.insert(reordered.end(), ops.begin(), ops.end());
                xformable.SetXformOpOrder(reordered, resets);
            }
        }
        UsdGeomSetStageUpAxis(usd, upAxis == PV3D_UP_AXIS_Z ? UsdGeomTokens->z : UsdGeomTokens->y);
        undo.Commit(outUndoToken);
    });
}

} // extern "C"
