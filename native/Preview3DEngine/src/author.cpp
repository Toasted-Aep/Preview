// Authoring helpers for managed importers (meshes, subsets, Gaussian splats, UsdPreviewSurface materials, cameras,
// xforms, stage metadata) and the camera read/write shared by extraction and edits.
#include "internal.h"

#include <pxr/base/gf/transform.h>
#include <pxr/usd/sdf/types.h>
#include <pxr/usd/usdGeom/camera.h>
#include <pxr/usd/usdGeom/mesh.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdGeom/primvarsAPI.h>
#include <pxr/usd/usdGeom/subset.h>
#include <pxr/usd/usdGeom/tokens.h>
#include <pxr/usd/usdGeom/xform.h>
#include <pxr/usd/usdGeom/xformCommonAPI.h>
#include <pxr/usd/usdShade/material.h>
#include <pxr/usd/usdShade/materialBindingAPI.h>
#include <pxr/usd/usdShade/shader.h>
#include <pxr/usd/usdVol/particleField3DGaussianSplat.h>

#include <algorithm>

namespace pv3d
{
namespace
{
const TfToken kImmersive("previewClone:immersive");
const TfToken kIpd("previewClone:interpupillaryDistance");
const TfToken kConvergence("previewClone:convergenceDistance");
const TfToken kResolution("previewClone:resolution");
const TfToken kLocked("previewClone:locked");

constexpr double kDefaultFocalMm = 50.0;
constexpr double kDefaultHApertureMm = 20.955;
constexpr double kDefaultVApertureMm = 15.2908;
constexpr double kDefaultIpdMm = 63.0;

template <typename T>
bool ReadAttr(const UsdAttribute& attribute, UsdTimeCode time, T& out)
{
    return attribute && attribute.Get(&out, time);
}

double PositiveOr(double value, double fallback)
{
    return std::isfinite(value) && value > 0.0 ? value : fallback;
}

double NonNegativeOr(double value, double fallback)
{
    return std::isfinite(value) && value >= 0.0 ? value : fallback;
}

/// USD stores focal length and apertures in tenths of a scene unit: mm = value * metersPerUnit * 100.
double TenthsToMm(double tenths, double metersPerUnit)
{
    return tenths * metersPerUnit * 100.0;
}

double MmToTenths(double mm, double metersPerUnit)
{
    return mm / (metersPerUnit * 100.0);
}

double StageMetersPerUnit(const UsdStageRefPtr& stage)
{
    const double value = UsdGeomGetStageMetersPerUnit(stage);
    return std::isfinite(value) && value > 0.0 ? value : 0.01;
}

void RequireFinite(const float* values, size_t count, const char* name)
{
    for (size_t i = 0; i < count; ++i)
    {
        Require(std::isfinite(values[i]), PV3D_E_INVALID_ARGUMENT, std::string("The array '") + name + "' contains a non-finite value.");
    }
}

void SetLocalMatrix(const UsdPrim& prim, const float* local)
{
    if (local == nullptr)
    {
        return;
    }
    RequireFinite(local, 16, "localTransform");
    const UsdGeomXformable xformable(prim);
    xformable.ClearXformOpOrder();
    xformable.AddTransformOp().Set(LoadMatrix(local));
}

UsdStageRefPtr StageOf(pv3d_stage handle, std::shared_ptr<StageState>& state)
{
    state = GetStage(handle);
    return state->stage;
}

SdfPath DefinablePath(const UsdStageRefPtr& stage, const char* primPathUtf8)
{
    const SdfPath path = ParsePrimPath(primPathUtf8);
    const UsdPrim existing = stage->GetPrimAtPath(path);
    Require(!existing || !existing.IsInstanceProxy(), PV3D_E_INVALID_OPERATION, "Cannot author inside an instance: '" + path.GetString() + "'.");
    return path;
}

/// Texture role for authoring: the shader name and the colour space.
struct TextureRole
{
    const char* name;
    bool srgb;
};
} // namespace

void EnsureXformAncestors(const UsdStageRefPtr& stage, const SdfPath& path)
{
    for (const SdfPath& prefix : path.GetParentPath().GetPrefixes())
    {
        if (!stage->GetPrimAtPath(prefix))
        {
            UsdGeomXform::Define(stage, prefix);
        }
    }
}

GfVec3f EulerXyzFromRotationMatrix(const GfMatrix4d& m)
{
    // Row-vector convention: M = Rx(a) * Ry(b) * Rz(c) (rotateXYZ applies X first). M[0][2] = -sin(b).
    const double sb = std::clamp(-m[0][2], -1.0, 1.0);
    const double b = std::asin(sb);
    double a;
    double c;
    if (std::abs(sb) < 0.999999)
    {
        a = std::atan2(m[1][2], m[2][2]);
        c = std::atan2(m[0][1], m[0][0]);
    }
    else
    {
        // Gimbal lock: Z is folded into X.
        c = 0.0;
        a = std::atan2(-m[2][1], m[1][1]);
    }
    const double toDegrees = 180.0 / M_PI;
    return GfVec3f(static_cast<float>(a * toDegrees), static_cast<float>(b * toDegrees), static_cast<float>(c * toDegrees));
}

void DecomposeToCommon(const GfMatrix4d& local, GfVec3d& translate, GfVec3f& rotateXyz, GfVec3f& scale)
{
    const GfTransform transform(local);
    translate = transform.GetTranslation();
    scale = GfVec3f(transform.GetScale());
    GfMatrix4d rotation(1.0);
    rotation.SetRotate(transform.GetRotation());
    rotateXyz = EulerXyzFromRotationMatrix(rotation);
}

pv3d_camera ReadCamera(const UsdPrim& prim, double metersPerUnit, UsdTimeCode time)
{
    const UsdGeomCamera camera(prim);
    Require(static_cast<bool>(camera), PV3D_E_INVALID_ARGUMENT, "'" + prim.GetPath().GetString() + "' is not a camera.");
    const double mpu = std::isfinite(metersPerUnit) && metersPerUnit > 0.0 ? metersPerUnit : 0.01;
    pv3d_camera c{};
    TfToken projection;
    camera.GetProjectionAttr().Get(&projection, time);
    c.projection = projection == UsdGeomTokens->orthographic ? PV3D_PROJECTION_ORTHOGRAPHIC : PV3D_PROJECTION_PERSPECTIVE;
    float focal = 50.0f;
    float hAperture = 20.955f;
    float vAperture = 15.2908f;
    float hOffset = 0.0f;
    float vOffset = 0.0f;
    float focus = 0.0f;
    float fStop = 0.0f;
    GfVec2f clipping(1.0f, 1000000.0f);
    camera.GetFocalLengthAttr().Get(&focal, time);
    camera.GetHorizontalApertureAttr().Get(&hAperture, time);
    camera.GetVerticalApertureAttr().Get(&vAperture, time);
    camera.GetHorizontalApertureOffsetAttr().Get(&hOffset, time);
    camera.GetVerticalApertureOffsetAttr().Get(&vOffset, time);
    camera.GetFocusDistanceAttr().Get(&focus, time);
    camera.GetFStopAttr().Get(&fStop, time);
    camera.GetClippingRangeAttr().Get(&clipping, time);
    c.focal_length_mm = PositiveOr(TenthsToMm(focal, mpu), kDefaultFocalMm);
    c.horizontal_aperture_mm = PositiveOr(TenthsToMm(hAperture, mpu), kDefaultHApertureMm);
    c.vertical_aperture_mm = PositiveOr(TenthsToMm(vAperture, mpu), kDefaultVApertureMm);
    c.horizontal_aperture_offset_mm = std::isfinite(hOffset) ? TenthsToMm(hOffset, mpu) : 0.0;
    c.vertical_aperture_offset_mm = std::isfinite(vOffset) ? TenthsToMm(vOffset, mpu) : 0.0;
    c.clipping_near = PositiveOr(clipping[0], 1.0);
    c.clipping_far = PositiveOr(clipping[1], 1000000.0);
    if (c.clipping_far <= c.clipping_near)
    {
        c.clipping_far = c.clipping_near * 1000000.0;
    }
    c.focus_distance = NonNegativeOr(focus, 0.0);
    c.f_stop = NonNegativeOr(fStop, 0.0);

    bool immersive = false;
    ReadAttr(prim.GetAttribute(kImmersive), time, immersive);
    c.kind = immersive ? PV3D_CAMERA_IMMERSIVE : PV3D_CAMERA_STANDARD;
    VtValue value;
    double ipd = kDefaultIpdMm;
    if (const UsdAttribute attribute = prim.GetAttribute(kIpd); attribute && attribute.Get(&value, time) && value.CanCast<double>())
    {
        ipd = value.Cast<double>().UncheckedGet<double>();
    }
    c.ipd_mm = PositiveOr(ipd, kDefaultIpdMm);
    double convergence = 0.0;
    if (const UsdAttribute attribute = prim.GetAttribute(kConvergence); attribute && attribute.Get(&value, time) && value.CanCast<double>())
    {
        convergence = value.Cast<double>().UncheckedGet<double>();
    }
    c.convergence_distance = NonNegativeOr(convergence, 0.0);
    GfVec2i resolution(1920, 1080);
    ReadAttr(prim.GetAttribute(kResolution), time, resolution);
    c.resolution_width = resolution[0] > 0 ? resolution[0] : 1920;
    c.resolution_height = resolution[1] > 0 ? resolution[1] : 1080;
    bool locked = false;
    ReadAttr(prim.GetAttribute(kLocked), time, locked);
    c.is_locked = locked ? 1 : 0;
    return c;
}

void WriteCameraAttributes(const UsdPrim& prim, const pv3d_camera& c, double metersPerUnit)
{
    const UsdGeomCamera camera(prim);
    Require(static_cast<bool>(camera), PV3D_E_INVALID_ARGUMENT, "'" + prim.GetPath().GetString() + "' is not a camera.");
    Require(c.projection <= PV3D_PROJECTION_ORTHOGRAPHIC && c.kind <= PV3D_CAMERA_IMMERSIVE, PV3D_E_INVALID_ARGUMENT, "Unknown camera projection or kind.");
    Require(std::isfinite(c.focal_length_mm) && c.focal_length_mm > 0 && std::isfinite(c.horizontal_aperture_mm) && c.horizontal_aperture_mm > 0 &&
                std::isfinite(c.vertical_aperture_mm) && c.vertical_aperture_mm > 0,
            PV3D_E_INVALID_ARGUMENT, "Focal length and apertures must be positive.");
    Require(std::isfinite(c.clipping_near) && c.clipping_near > 0 && std::isfinite(c.clipping_far) && c.clipping_far > c.clipping_near,
            PV3D_E_INVALID_ARGUMENT, "The clipping range must satisfy 0 < near < far.");
    Require(std::isfinite(c.focus_distance) && c.focus_distance >= 0 && std::isfinite(c.f_stop) && c.f_stop >= 0, PV3D_E_INVALID_ARGUMENT,
            "Focus distance and f-stop must be non-negative.");
    Require(std::isfinite(c.ipd_mm) && c.ipd_mm > 0 && std::isfinite(c.convergence_distance) && c.convergence_distance >= 0 && c.resolution_width > 0 &&
                c.resolution_height > 0,
            PV3D_E_INVALID_ARGUMENT, "Invalid immersive camera parameters.");
    const double mpu = std::isfinite(metersPerUnit) && metersPerUnit > 0.0 ? metersPerUnit : 0.01;
    camera.CreateProjectionAttr().Set(c.projection == PV3D_PROJECTION_ORTHOGRAPHIC ? UsdGeomTokens->orthographic : UsdGeomTokens->perspective);
    camera.CreateFocalLengthAttr().Set(static_cast<float>(MmToTenths(c.focal_length_mm, mpu)));
    camera.CreateHorizontalApertureAttr().Set(static_cast<float>(MmToTenths(c.horizontal_aperture_mm, mpu)));
    camera.CreateVerticalApertureAttr().Set(static_cast<float>(MmToTenths(c.vertical_aperture_mm, mpu)));
    if (c.horizontal_aperture_offset_mm != 0.0 || camera.GetHorizontalApertureOffsetAttr().HasAuthoredValue())
    {
        camera.CreateHorizontalApertureOffsetAttr().Set(static_cast<float>(MmToTenths(c.horizontal_aperture_offset_mm, mpu)));
    }
    if (c.vertical_aperture_offset_mm != 0.0 || camera.GetVerticalApertureOffsetAttr().HasAuthoredValue())
    {
        camera.CreateVerticalApertureOffsetAttr().Set(static_cast<float>(MmToTenths(c.vertical_aperture_offset_mm, mpu)));
    }
    camera.CreateClippingRangeAttr().Set(GfVec2f(static_cast<float>(c.clipping_near), static_cast<float>(c.clipping_far)));
    camera.CreateFocusDistanceAttr().Set(static_cast<float>(c.focus_distance));
    camera.CreateFStopAttr().Set(static_cast<float>(c.f_stop));

    const bool immersive = c.kind == PV3D_CAMERA_IMMERSIVE;
    if (immersive || prim.GetAttribute(kImmersive))
    {
        prim.CreateAttribute(kImmersive, SdfValueTypeNames->Bool, true).Set(immersive);
        prim.CreateAttribute(kIpd, SdfValueTypeNames->Double, true).Set(c.ipd_mm);
        prim.CreateAttribute(kConvergence, SdfValueTypeNames->Double, true).Set(c.convergence_distance);
    }
    prim.CreateAttribute(kResolution, SdfValueTypeNames->Int2, true).Set(GfVec2i(c.resolution_width, c.resolution_height));
    if (c.is_locked != 0 || prim.GetAttribute(kLocked))
    {
        prim.CreateAttribute(kLocked, SdfValueTypeNames->Bool, true).Set(c.is_locked != 0);
    }
}

void AuthorCamera(const UsdStageRefPtr& stage, const SdfPath& path, const pv3d_camera& camera, const float* cameraToWorld)
{
    const UsdGeomCamera defined = UsdGeomCamera::Define(stage, path);
    Require(static_cast<bool>(defined), PV3D_E_INTERNAL, "Cannot define a camera at '" + path.GetString() + "'.");
    WriteCameraAttributes(defined.GetPrim(), camera, StageMetersPerUnit(stage));
    if (cameraToWorld != nullptr)
    {
        RequireFinite(cameraToWorld, 16, "cameraToWorld");
        UsdGeomXformCache cache(UsdTimeCode::Default());
        const GfMatrix4d parentWorld = cache.GetLocalToWorldTransform(defined.GetPrim().GetParent());
        const GfMatrix4d local = LoadMatrix(cameraToWorld) * parentWorld.GetInverse();
        GfVec3d translate;
        GfVec3f rotate;
        GfVec3f scale;
        DecomposeToCommon(local, translate, rotate, scale);
        defined.ClearXformOpOrder();
        Require(UsdGeomXformCommonAPI(defined.GetPrim()).SetXformVectors(translate, rotate, scale, GfVec3f(0.0f), UsdGeomXformCommonAPI::RotationOrderXYZ,
                                                                          UsdTimeCode::Default()),
                PV3D_E_INTERNAL, "Cannot place the camera '" + path.GetString() + "'.");
    }
}

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_author_mesh(pv3d_stage stage, const char* primPathUtf8, const pv3d_author_mesh_desc* mesh) noexcept
{
    return Guarded("pv3d_author_mesh", [&] {
        RequireArg(mesh, "mesh");
        RequireArg(mesh->positions, "mesh->positions");
        RequireArg(mesh->indices, "mesh->indices");
        Require(mesh->vertex_count > 0 && mesh->index_count > 0 && mesh->index_count % 3 == 0, PV3D_E_INVALID_ARGUMENT,
                "A mesh needs vertices and a multiple of 3 indices.");
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        const SdfPath path = DefinablePath(usd, primPathUtf8);
        const size_t n = mesh->vertex_count;
        RequireFinite(mesh->positions, n * 3, "positions");
        for (uint32_t i = 0; i < mesh->index_count; ++i)
        {
            Require(mesh->indices[i] < mesh->vertex_count, PV3D_E_INVALID_ARGUMENT, "A triangle index is out of range.");
        }
        EnsureXformAncestors(usd, path);
        UsdGeomMesh defined = UsdGeomMesh::Define(usd, path);
        Require(static_cast<bool>(defined), PV3D_E_INTERNAL, "Cannot define a mesh at '" + path.GetString() + "'.");
        VtVec3fArray points(n);
        std::memcpy(points.data(), mesh->positions, n * sizeof(GfVec3f));
        VtIntArray counts(mesh->index_count / 3, 3);
        VtIntArray indices(mesh->index_count);
        for (uint32_t i = 0; i < mesh->index_count; ++i)
        {
            indices[i] = static_cast<int>(mesh->indices[i]);
        }
        defined.CreatePointsAttr().Set(points);
        defined.CreateFaceVertexCountsAttr().Set(counts);
        defined.CreateFaceVertexIndicesAttr().Set(indices);
        defined.CreateSubdivisionSchemeAttr().Set(UsdGeomTokens->none);
        defined.CreateDoubleSidedAttr().Set(mesh->double_sided != 0);
        VtVec3fArray extent;
        if (UsdGeomPointBased::ComputeExtent(points, &extent))
        {
            defined.CreateExtentAttr().Set(extent);
        }
        const UsdGeomPrimvarsAPI primvars(defined.GetPrim());
        if (mesh->normals != nullptr)
        {
            RequireFinite(mesh->normals, n * 3, "normals");
            VtVec3fArray normals(n);
            std::memcpy(normals.data(), mesh->normals, n * sizeof(GfVec3f));
            defined.CreateNormalsAttr().Set(normals);
            defined.SetNormalsInterpolation(UsdGeomTokens->vertex);
        }
        if (mesh->uv0 != nullptr)
        {
            RequireFinite(mesh->uv0, n * 2, "uv0");
            VtVec2fArray uv(n);
            std::memcpy(uv.data(), mesh->uv0, n * sizeof(GfVec2f));
            primvars.CreatePrimvar(TfToken("st"), SdfValueTypeNames->TexCoord2fArray, UsdGeomTokens->vertex).Set(uv);
        }
        if (mesh->colors != nullptr)
        {
            RequireFinite(mesh->colors, n * 4, "colors");
            VtVec3fArray colors(n);
            VtFloatArray opacities(n);
            bool anyTranslucent = false;
            for (size_t i = 0; i < n; ++i)
            {
                colors[i] = GfVec3f(mesh->colors[i * 4], mesh->colors[i * 4 + 1], mesh->colors[i * 4 + 2]);
                opacities[i] = mesh->colors[i * 4 + 3];
                anyTranslucent |= opacities[i] < 1.0f;
            }
            primvars.CreatePrimvar(TfToken("displayColor"), SdfValueTypeNames->Color3fArray, UsdGeomTokens->vertex).Set(colors);
            if (anyTranslucent)
            {
                primvars.CreatePrimvar(TfToken("displayOpacity"), SdfValueTypeNames->FloatArray, UsdGeomTokens->vertex).Set(opacities);
            }
        }
        SetLocalMatrix(defined.GetPrim(), mesh->local_transform);
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_mesh_subsets(pv3d_stage stage, const char* meshPathUtf8, const char* subsetNames, uint32_t subsetNamesBytes, uint32_t subsetCount, const uint32_t* faceStarts, const uint32_t* faceIndices, uint32_t faceIndexCount) noexcept
{
    return Guarded("pv3d_author_mesh_subsets", [&] {
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        const UsdGeomMesh mesh(GetPrim(*state, meshPathUtf8));
        Require(static_cast<bool>(mesh), PV3D_E_INVALID_ARGUMENT, "The prim is not a mesh.");
        const std::vector<std::string> names = ParsePacked(subsetNames, subsetNamesBytes, subsetCount);
        RequireArg(faceStarts, "faceStarts");
        Require(faceIndexCount == 0 || faceIndices != nullptr, PV3D_E_INVALID_ARGUMENT, "faceIndices must not be NULL.");
        VtIntArray counts;
        mesh.GetFaceVertexCountsAttr().Get(&counts);
        for (uint32_t s = 0; s < subsetCount; ++s)
        {
            Require(faceStarts[s] <= faceStarts[s + 1] && faceStarts[s + 1] <= faceIndexCount, PV3D_E_INVALID_ARGUMENT, "faceStarts is not monotonic.");
            Require(TfIsValidIdentifier(names[s]), PV3D_E_INVALID_ARGUMENT, "'" + names[s] + "' is not a valid subset name.");
        }
        UsdShadeMaterialBindingAPI binding = UsdShadeMaterialBindingAPI::Apply(mesh.GetPrim());
        for (uint32_t s = 0; s < subsetCount; ++s)
        {
            VtIntArray faces;
            for (uint32_t i = faceStarts[s]; i < faceStarts[s + 1]; ++i)
            {
                Require(faceIndices[i] < counts.size(), PV3D_E_INVALID_ARGUMENT, "A subset face index is out of range.");
                faces.push_back(static_cast<int>(faceIndices[i]));
            }
            const UsdGeomSubset subset = binding.CreateMaterialBindSubset(TfToken(names[s]), faces, UsdGeomTokens->face);
            Require(static_cast<bool>(subset), PV3D_E_INTERNAL, "Cannot create the subset '" + names[s] + "'.");
        }
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_points_splats(pv3d_stage stage, const char* primPathUtf8, const pv3d_author_splats_desc* splats) noexcept
{
    return Guarded("pv3d_author_points_splats", [&] {
        RequireArg(splats, "splats");
        RequireArg(splats->positions, "splats->positions");
        Require(splats->count > 0 && splats->count <= PV3D_MAX_SPLATS, PV3D_E_BUDGET, "The splat count must be within 1.." + std::to_string(PV3D_MAX_SPLATS) + ".");
        Require(splats->sh_degree <= 3, PV3D_E_INVALID_ARGUMENT, "The SH degree must be 0..3.");
        Require(splats->sh != nullptr || splats->sh_degree == 0, PV3D_E_INVALID_ARGUMENT, "Higher SH degrees need coefficients.");
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        const SdfPath path = DefinablePath(usd, primPathUtf8);
        const size_t n = splats->count;
        const size_t k = static_cast<size_t>(splats->sh_degree + 1) * (splats->sh_degree + 1);
        RequireFinite(splats->positions, n * 3, "positions");
        EnsureXformAncestors(usd, path);
        const UsdVolParticleField3DGaussianSplat field = UsdVolParticleField3DGaussianSplat::Define(usd, path);
        Require(static_cast<bool>(field), PV3D_E_INTERNAL, "Cannot define a Gaussian splat field at '" + path.GetString() + "'.");

        VtVec3fArray positions(n);
        std::memcpy(positions.data(), splats->positions, n * sizeof(GfVec3f));
        VtVec3fArray scales(n, GfVec3f(0.01f));
        if (splats->scales != nullptr)
        {
            RequireFinite(splats->scales, n * 3, "scales");
            std::memcpy(scales.data(), splats->scales, n * sizeof(GfVec3f));
        }
        VtQuatfArray orientations(n, GfQuatf(1.0f));
        if (splats->rotations != nullptr)
        {
            RequireFinite(splats->rotations, n * 4, "rotations");
            for (size_t i = 0; i < n; ++i)
            {
                const float* q = splats->rotations + i * 4;
                GfQuatf quat(q[3], q[0], q[1], q[2]);
                const float length = static_cast<float>(quat.GetLength());
                orientations[i] = length > 1e-20f ? quat / length : GfQuatf(1.0f);
            }
        }
        VtFloatArray opacities(n, 1.0f);
        if (splats->opacities != nullptr)
        {
            RequireFinite(splats->opacities, n, "opacities");
            for (size_t i = 0; i < n; ++i)
            {
                opacities[i] = std::clamp(splats->opacities[i], 0.0f, 1.0f);
            }
        }
        VtVec3fArray sh(n * k, GfVec3f(0.0f));
        if (splats->sh != nullptr)
        {
            RequireFinite(splats->sh, n * k * 3, "sh");
            std::memcpy(sh.data(), splats->sh, n * k * sizeof(GfVec3f));
        }
        else if (splats->colors != nullptr)
        {
            RequireFinite(splats->colors, n * 3, "colors");
            constexpr float c0 = 0.28209479177387814f; // SH band 0: colour = 0.5 + C0 * dc
            for (size_t i = 0; i < n; ++i)
            {
                sh[i] = GfVec3f((splats->colors[i * 3] - 0.5f) / c0, (splats->colors[i * 3 + 1] - 0.5f) / c0, (splats->colors[i * 3 + 2] - 0.5f) / c0);
            }
        }
        field.CreatePositionsAttr().Set(positions);
        field.CreateOrientationsAttr().Set(orientations);
        field.CreateScalesAttr().Set(scales);
        field.CreateOpacitiesAttr().Set(opacities);
        field.CreateRadianceSphericalHarmonicsDegreeAttr().Set(static_cast<int>(splats->sh_degree));
        field.CreateRadianceSphericalHarmonicsCoefficientsAttr().Set(sh);
        GfRange3f bounds;
        for (size_t i = 0; i < n; ++i)
        {
            const float radius = 3.0f * std::max({std::abs(scales[i][0]), std::abs(scales[i][1]), std::abs(scales[i][2])});
            bounds.UnionWith(positions[i] - GfVec3f(radius));
            bounds.UnionWith(positions[i] + GfVec3f(radius));
        }
        VtVec3fArray extent = {bounds.GetMin(), bounds.GetMax()};
        field.CreateExtentAttr().Set(extent);
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_material_pbr(pv3d_stage stage, const char* materialPathUtf8, const pv3d_author_material_desc* m) noexcept
{
    return Guarded("pv3d_author_material_pbr", [&] {
        RequireArg(m, "material");
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        const SdfPath path = DefinablePath(usd, materialPathUtf8);
        RequireFinite(m->base_color, 3, "base_color");
        RequireFinite(m->emissive, 3, "emissive");
        RequireFinite(m->specular_color, 3, "specular_color");
        RequireFinite(&m->metallic, 7, "scalars");
        RequireFinite(m->uv_translation, 2, "uv_translation");
        RequireFinite(&m->uv_rotation_degrees, 1, "uv_rotation_degrees");
        RequireFinite(m->uv_scale, 2, "uv_scale");
        Require(m->wrap_s <= PV3D_WRAP_MIRROR && m->wrap_t <= PV3D_WRAP_MIRROR, PV3D_E_INVALID_ARGUMENT, "Unknown wrap mode.");
        EnsureXformAncestors(usd, path);
        const UsdShadeMaterial material = UsdShadeMaterial::Define(usd, path);
        Require(static_cast<bool>(material), PV3D_E_INTERNAL, "Cannot define a material at '" + path.GetString() + "'.");
        UsdShadeShader surface = UsdShadeShader::Define(usd, path.AppendChild(TfToken("PreviewSurface")));
        surface.CreateIdAttr().Set(TfToken("UsdPreviewSurface"));
        material.CreateSurfaceOutput().ConnectToSource(surface.ConnectableAPI(), TfToken("surface"));

        const auto color = [](const float* c) { return GfVec3f(c[0], c[1], c[2]); };
        const auto clamp01 = [](float v) { return std::clamp(v, 0.0f, 1.0f); };
        surface.CreateInput(TfToken("diffuseColor"), SdfValueTypeNames->Color3f).Set(color(m->base_color));
        surface.CreateInput(TfToken("emissiveColor"), SdfValueTypeNames->Color3f).Set(color(m->emissive));
        surface.CreateInput(TfToken("metallic"), SdfValueTypeNames->Float).Set(clamp01(m->metallic));
        surface.CreateInput(TfToken("roughness"), SdfValueTypeNames->Float).Set(clamp01(m->roughness));
        surface.CreateInput(TfToken("opacity"), SdfValueTypeNames->Float).Set(clamp01(m->opacity));
        if (m->opacity_threshold > 0.0f)
        {
            surface.CreateInput(TfToken("opacityThreshold"), SdfValueTypeNames->Float).Set(clamp01(m->opacity_threshold));
        }
        surface.CreateInput(TfToken("ior"), SdfValueTypeNames->Float).Set(m->ior >= 1.0f ? m->ior : 1.5f);
        if (m->clearcoat > 0.0f)
        {
            surface.CreateInput(TfToken("clearcoat"), SdfValueTypeNames->Float).Set(clamp01(m->clearcoat));
            surface.CreateInput(TfToken("clearcoatRoughness"), SdfValueTypeNames->Float).Set(clamp01(m->clearcoat_roughness));
        }
        if (m->use_specular_workflow != 0)
        {
            surface.CreateInput(TfToken("useSpecularWorkflow"), SdfValueTypeNames->Int).Set(1);
            surface.CreateInput(TfToken("specularColor"), SdfValueTypeNames->Color3f).Set(color(m->specular_color));
        }

        const bool anyTexture = m->base_color_texture != nullptr || m->emissive_texture != nullptr || m->metallic_roughness_texture != nullptr ||
                                m->normal_texture != nullptr || m->occlusion_texture != nullptr || m->opacity_texture != nullptr;
        if (!anyTexture)
        {
            state->InvalidateCaches();
            return;
        }
        // st reader (+ optional UsdTransform2d) feeding every texture.
        UsdShadeShader reader = UsdShadeShader::Define(usd, path.AppendChild(TfToken("StReader")));
        reader.CreateIdAttr().Set(TfToken("UsdPrimvarReader_float2"));
        reader.CreateInput(TfToken("varname"), SdfValueTypeNames->Token).Set(TfToken("st"));
        UsdShadeOutput stSource = reader.CreateOutput(TfToken("result"), SdfValueTypeNames->Float2);
        const bool hasTransform = m->uv_translation[0] != 0.0f || m->uv_translation[1] != 0.0f || m->uv_rotation_degrees != 0.0f ||
                                  m->uv_scale[0] != 1.0f || m->uv_scale[1] != 1.0f;
        if (hasTransform && !(m->uv_scale[0] == 0.0f && m->uv_scale[1] == 0.0f))
        {
            UsdShadeShader transform = UsdShadeShader::Define(usd, path.AppendChild(TfToken("UvTransform")));
            transform.CreateIdAttr().Set(TfToken("UsdTransform2d"));
            transform.CreateInput(TfToken("in"), SdfValueTypeNames->Float2).ConnectToSource(stSource);
            transform.CreateInput(TfToken("translation"), SdfValueTypeNames->Float2).Set(GfVec2f(m->uv_translation[0], m->uv_translation[1]));
            transform.CreateInput(TfToken("rotation"), SdfValueTypeNames->Float).Set(m->uv_rotation_degrees);
            transform.CreateInput(TfToken("scale"), SdfValueTypeNames->Float2).Set(GfVec2f(m->uv_scale[0], m->uv_scale[1]));
            stSource = transform.CreateOutput(TfToken("result"), SdfValueTypeNames->Float2);
        }
        const auto wrapToken = [](uint32_t wrap) {
            switch (wrap)
            {
            case PV3D_WRAP_BLACK: return TfToken("black");
            case PV3D_WRAP_CLAMP: return TfToken("clamp");
            case PV3D_WRAP_MIRROR: return TfToken("mirror");
            case PV3D_WRAP_REPEAT: return TfToken("repeat");
            default: return TfToken("useMetadata");
            }
        };
        const auto texture = [&](const char* name, const char* file, bool srgb, const GfVec4f& scale, const GfVec4f& bias) {
            UsdShadeShader shader = UsdShadeShader::Define(usd, path.AppendChild(TfToken(name)));
            shader.CreateIdAttr().Set(TfToken("UsdUVTexture"));
            shader.CreateInput(TfToken("file"), SdfValueTypeNames->Asset).Set(SdfAssetPath(file));
            shader.CreateInput(TfToken("st"), SdfValueTypeNames->Float2).ConnectToSource(stSource);
            shader.CreateInput(TfToken("wrapS"), SdfValueTypeNames->Token).Set(wrapToken(m->wrap_s));
            shader.CreateInput(TfToken("wrapT"), SdfValueTypeNames->Token).Set(wrapToken(m->wrap_t));
            shader.CreateInput(TfToken("sourceColorSpace"), SdfValueTypeNames->Token).Set(TfToken(srgb ? "sRGB" : "raw"));
            if (scale != GfVec4f(1.0f))
            {
                shader.CreateInput(TfToken("scale"), SdfValueTypeNames->Float4).Set(scale);
            }
            if (bias != GfVec4f(0.0f))
            {
                shader.CreateInput(TfToken("bias"), SdfValueTypeNames->Float4).Set(bias);
            }
            return shader;
        };
        const auto connect = [&](UsdShadeShader source, const char* output, const SdfValueTypeName& outputType, const char* input,
                                 const SdfValueTypeName& inputType) {
            surface.CreateInput(TfToken(input), inputType).ConnectToSource(source.CreateOutput(TfToken(output), outputType));
        };
        const bool opacityFromBase = m->opacity_texture != nullptr && m->base_color_texture != nullptr &&
                                     std::strcmp(m->opacity_texture, m->base_color_texture) == 0;
        if (m->base_color_texture != nullptr)
        {
            UsdShadeShader base = texture("BaseColorTexture", m->base_color_texture, true,
                                                GfVec4f(m->base_color[0], m->base_color[1], m->base_color[2], opacityFromBase ? clamp01(m->opacity) : 1.0f),
                                                GfVec4f(0.0f));
            connect(base, "rgb", SdfValueTypeNames->Float3, "diffuseColor", SdfValueTypeNames->Color3f);
            if (opacityFromBase)
            {
                connect(base, "a", SdfValueTypeNames->Float, "opacity", SdfValueTypeNames->Float);
            }
        }
        if (m->opacity_texture != nullptr && !opacityFromBase)
        {
            UsdShadeShader opacity = texture("OpacityTexture", m->opacity_texture, false, GfVec4f(clamp01(m->opacity), 1.0f, 1.0f, 1.0f), GfVec4f(0.0f));
            connect(opacity, "r", SdfValueTypeNames->Float, "opacity", SdfValueTypeNames->Float);
        }
        if (m->emissive_texture != nullptr)
        {
            UsdShadeShader emissive = texture("EmissiveTexture", m->emissive_texture, true, GfVec4f(m->emissive[0], m->emissive[1], m->emissive[2], 1.0f),
                                                    GfVec4f(0.0f));
            connect(emissive, "rgb", SdfValueTypeNames->Float3, "emissiveColor", SdfValueTypeNames->Color3f);
        }
        if (m->metallic_roughness_texture != nullptr)
        {
            UsdShadeShader mr = texture("MetallicRoughnessTexture", m->metallic_roughness_texture, false,
                                              GfVec4f(1.0f, clamp01(m->roughness), clamp01(m->metallic), 1.0f), GfVec4f(0.0f));
            connect(mr, "g", SdfValueTypeNames->Float, "roughness", SdfValueTypeNames->Float);
            connect(mr, "b", SdfValueTypeNames->Float, "metallic", SdfValueTypeNames->Float);
        }
        if (m->normal_texture != nullptr)
        {
            UsdShadeShader normal = texture("NormalTexture", m->normal_texture, false, GfVec4f(2.0f, 2.0f, 2.0f, 1.0f), GfVec4f(-1.0f, -1.0f, -1.0f, 0.0f));
            connect(normal, "rgb", SdfValueTypeNames->Float3, "normal", SdfValueTypeNames->Normal3f);
        }
        if (m->occlusion_texture != nullptr)
        {
            UsdShadeShader occlusion = texture("OcclusionTexture", m->occlusion_texture, false, GfVec4f(1.0f), GfVec4f(0.0f));
            connect(occlusion, "r", SdfValueTypeNames->Float, "occlusion", SdfValueTypeNames->Float);
        }
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_bind_material(pv3d_stage stage, const char* primPathUtf8, const char* materialPathUtf8) noexcept
{
    return Guarded("pv3d_author_bind_material", [&] {
        std::shared_ptr<StageState> state;
        StageOf(stage, state);
        const UsdPrim prim = GetPrim(*state, primPathUtf8);
        const UsdShadeMaterial material(GetPrim(*state, materialPathUtf8));
        Require(static_cast<bool>(material), PV3D_E_INVALID_ARGUMENT, "The target is not a material.");
        Require(!prim.IsInstanceProxy(), PV3D_E_INVALID_OPERATION, "Cannot bind inside an instance.");
        Require(UsdShadeMaterialBindingAPI::Apply(prim).Bind(material), PV3D_E_INTERNAL, "Cannot bind the material.");
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_camera(pv3d_stage stage, const char* primPathUtf8, const pv3d_camera* camera, const float cameraToWorld[16]) noexcept
{
    return Guarded("pv3d_author_camera", [&] {
        RequireArg(camera, "camera");
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        const SdfPath path = DefinablePath(usd, primPathUtf8);
        EnsureXformAncestors(usd, path);
        AuthorCamera(usd, path, *camera, cameraToWorld);
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_xform(pv3d_stage stage, const char* primPathUtf8, const float* localTransform) noexcept
{
    return Guarded("pv3d_author_xform", [&] {
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        const SdfPath path = DefinablePath(usd, primPathUtf8);
        EnsureXformAncestors(usd, path);
        const UsdGeomXform xform = UsdGeomXform::Define(usd, path);
        Require(static_cast<bool>(xform), PV3D_E_INTERNAL, "Cannot define an Xform at '" + path.GetString() + "'.");
        SetLocalMatrix(xform.GetPrim(), localTransform);
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_author_stage_metadata(pv3d_stage stage, const char* defaultPrimUtf8, double startTimeCode, double endTimeCode, double timeCodesPerSecond) noexcept
{
    return Guarded("pv3d_author_stage_metadata", [&] {
        std::shared_ptr<StageState> state;
        const UsdStageRefPtr usd = StageOf(stage, state);
        if (defaultPrimUtf8 != nullptr)
        {
            if (*defaultPrimUtf8 == '\0')
            {
                usd->ClearDefaultPrim();
            }
            else
            {
                const UsdPrim prim = GetPrim(*state, defaultPrimUtf8);
                Require(prim.GetParent().IsPseudoRoot(), PV3D_E_INVALID_ARGUMENT, "The default prim must be a root prim.");
                usd->SetDefaultPrim(prim);
            }
        }
        if (!std::isnan(startTimeCode))
        {
            Require(std::isfinite(startTimeCode), PV3D_E_INVALID_ARGUMENT, "startTimeCode must be finite.");
            usd->SetStartTimeCode(startTimeCode);
        }
        if (!std::isnan(endTimeCode))
        {
            Require(std::isfinite(endTimeCode), PV3D_E_INVALID_ARGUMENT, "endTimeCode must be finite.");
            usd->SetEndTimeCode(endTimeCode);
        }
        if (!std::isnan(timeCodesPerSecond))
        {
            Require(std::isfinite(timeCodesPerSecond) && timeCodesPerSecond > 0, PV3D_E_INVALID_ARGUMENT, "timeCodesPerSecond must be positive.");
            usd->SetTimeCodesPerSecond(timeCodesPerSecond);
            usd->SetFramesPerSecond(timeCodesPerSecond);
        }
    });
}

} // extern "C"
