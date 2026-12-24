// Extraction entry points: stage traversal at a time code (purpose/visibility aware, instance proxies included),
// PointInstancer expansion, points and Gaussian splats, volume descriptions, tangents, time-varying detection and the
// pv3d_extract_* accessors.
#include "extract.h"

#include <pxr/base/gf/half.h>
#include <pxr/base/gf/quatf.h>
#include <pxr/base/gf/quath.h>
#include <pxr/base/gf/vec3h.h>
#include <pxr/usd/usd/primRange.h>
#include <pxr/usd/usdGeom/camera.h>
#include <pxr/usd/usdGeom/capsule.h>
#include <pxr/usd/usdGeom/cone.h>
#include <pxr/usd/usdGeom/cube.h>
#include <pxr/usd/usdGeom/cylinder.h>
#include <pxr/usd/usdGeom/imageable.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdGeom/plane.h>
#include <pxr/usd/usdGeom/pointInstancer.h>
#include <pxr/usd/usdGeom/points.h>
#include <pxr/usd/usdGeom/primvarsAPI.h>
#include <pxr/usd/usdGeom/sphere.h>
#include <pxr/usd/usdGeom/tokens.h>
#include <pxr/usd/usdLux/lightAPI.h>
#include <pxr/usd/usdShade/materialBindingAPI.h>
#include <pxr/usd/usdVol/openVDBAsset.h>
#include <pxr/usd/usdVol/particleField3DGaussianSplat.h>
#include <pxr/usd/usdVol/volume.h>

#include <algorithm>

namespace pv3d
{
namespace
{
constexpr float kShC0 = 0.28209479177387814f;

HandleTable<ExtractionState, HandleKind::Extraction>& Extractions()
{
    static auto* table = new HandleTable<ExtractionState, HandleKind::Extraction>();
    return *table;
}

std::shared_ptr<ExtractionState> GetExtraction(pv3d_extraction handle)
{
    std::shared_ptr<ExtractionState> state = Extractions().Get(handle);
    Require(state->thread == std::this_thread::get_id(), PV3D_E_WRONG_THREAD, "The extraction belongs to another thread.");
    return state;
}

bool IsMeshLike(const UsdPrim& prim)
{
    return prim.IsA<UsdGeomMesh>() || prim.IsA<UsdGeomCube>() || prim.IsA<UsdGeomSphere>() || prim.IsA<UsdGeomCylinder>() || prim.IsA<UsdGeomCone>() ||
           prim.IsA<UsdGeomCapsule>() || prim.IsA<UsdGeomPlane>();
}

/// Purpose filter: default and render purposes, plus guides when requested; proxies are never drawn.
bool PurposeAllowed(const UsdPrim& prim, uint32_t flags)
{
    const UsdGeomImageable imageable(prim);
    if (!imageable)
    {
        return true;
    }
    TfToken purpose;
    if (!imageable.GetPurposeAttr().Get(&purpose) || purpose == UsdGeomTokens->default_ || purpose == UsdGeomTokens->render)
    {
        return true;
    }
    return purpose == UsdGeomTokens->guide && (flags & PV3D_EXTRACT_GUIDES) != 0;
}

bool IsInvisibleHere(const UsdPrim& prim, UsdTimeCode time)
{
    const UsdGeomImageable imageable(prim);
    TfToken visibility;
    return imageable && imageable.GetVisibilityAttr().Get(&visibility, time) && visibility == UsdGeomTokens->invisible;
}

/// Computes smooth per-vertex tangents (xyz + handedness w) from positions, normals, uv0 and triangles.
void ComputeTangents(MeshData& mesh)
{
    const size_t n = mesh.positions.size();
    if (mesh.uv0.size() != n || mesh.normals.size() != n || n == 0)
    {
        return;
    }
    std::vector<GfVec3f> tan(n, GfVec3f(0.0f));
    std::vector<GfVec3f> bitan(n, GfVec3f(0.0f));
    for (size_t t = 0; t + 2 < mesh.indices.size(); t += 3)
    {
        const uint32_t i0 = mesh.indices[t];
        const uint32_t i1 = mesh.indices[t + 1];
        const uint32_t i2 = mesh.indices[t + 2];
        const GfVec3f e1 = mesh.positions[i1] - mesh.positions[i0];
        const GfVec3f e2 = mesh.positions[i2] - mesh.positions[i0];
        const GfVec2f d1 = mesh.uv0[i1] - mesh.uv0[i0];
        const GfVec2f d2 = mesh.uv0[i2] - mesh.uv0[i0];
        const float det = d1[0] * d2[1] - d2[0] * d1[1];
        if (std::abs(det) < 1e-20f)
        {
            continue;
        }
        const float r = 1.0f / det;
        const GfVec3f sdir = (e1 * d2[1] - e2 * d1[1]) * r;
        const GfVec3f tdir = (e2 * d1[0] - e1 * d2[0]) * r;
        for (const uint32_t i : {i0, i1, i2})
        {
            tan[i] += sdir;
            bitan[i] += tdir;
        }
    }
    mesh.tangents.resize(n);
    for (size_t i = 0; i < n; ++i)
    {
        const GfVec3f& nrm = mesh.normals[i];
        GfVec3f t = tan[i] - nrm * GfDot(nrm, tan[i]);
        const float length = t.GetLength();
        if (length < 1e-12f || !std::isfinite(length))
        {
            // Any vector perpendicular to the normal.
            t = std::abs(nrm[0]) < 0.9f ? GfCross(nrm, GfVec3f(1.0f, 0.0f, 0.0f)) : GfCross(nrm, GfVec3f(0.0f, 1.0f, 0.0f));
            t.Normalize();
        }
        else
        {
            t /= length;
        }
        const float w = GfDot(GfCross(nrm, t), bitan[i]) < 0.0f ? -1.0f : 1.0f;
        mesh.tangents[i] = GfVec4f(t[0], t[1], t[2], w);
    }
    mesh.flags |= PV3D_MESH_HAS_TANGENTS;
}

template <typename T, typename H>
bool ReadFloatOrHalf(const UsdAttribute& full, const UsdAttribute& half, UsdTimeCode time, VtArray<T>& out)
{
    if (full && full.HasValue() && full.Get(&out, time) && !out.empty())
    {
        return true;
    }
    VtArray<H> halves;
    if (half && half.HasValue() && half.Get(&halves, time) && !halves.empty())
    {
        out.resize(halves.size());
        for (size_t i = 0; i < halves.size(); ++i)
        {
            out[i] = T(halves[i]);
        }
        return true;
    }
    return false;
}

uint32_t DegreeFromCoefficientCount(size_t perPoint)
{
    switch (perPoint)
    {
    case 1: return 0;
    case 4: return 1;
    case 9: return 2;
    case 16: return 3;
    default: return UINT32_MAX;
    }
}

void FinishSplats(PointsData& data, const VtVec3fArray& scales, const VtQuatfArray& rotations, const VtFloatArray& opacities, const VtVec3fArray& sh,
                  uint32_t degree, const VtVec3fArray& colors)
{
    const size_t n = data.info.count;
    data.scales.assign(n * 3, 0.01f);
    data.rotations.assign(n * 4, 0.0f);
    data.opacities.assign(n, 1.0f);
    for (size_t i = 0; i < n; ++i)
    {
        if (scales.size() == n)
        {
            for (int a = 0; a < 3; ++a)
            {
                data.scales[i * 3 + a] = std::isfinite(scales[i][a]) ? std::abs(scales[i][a]) : 0.0f;
            }
        }
        GfQuatf q = rotations.size() == n ? rotations[i] : GfQuatf(1.0f);
        const float length = static_cast<float>(q.GetLength());
        q = length > 1e-20f && std::isfinite(length) ? q / length : GfQuatf(1.0f);
        data.rotations[i * 4] = q.GetImaginary()[0];
        data.rotations[i * 4 + 1] = q.GetImaginary()[1];
        data.rotations[i * 4 + 2] = q.GetImaginary()[2];
        data.rotations[i * 4 + 3] = q.GetReal();
        if (opacities.size() == n)
        {
            data.opacities[i] = std::isfinite(opacities[i]) ? std::clamp(opacities[i], 0.0f, 1.0f) : 0.0f;
        }
    }
    const size_t k = static_cast<size_t>(degree + 1) * (degree + 1);
    if (sh.size() == n * k)
    {
        data.info.sh_degree = degree;
        data.sh.resize(n * k * 3);
        std::memcpy(data.sh.data(), sh.data(), n * k * sizeof(GfVec3f));
    }
    else
    {
        data.info.sh_degree = 0;
        data.sh.assign(n * 3, 0.0f);
        for (size_t i = 0; i < n && colors.size() == n; ++i)
        {
            for (int c = 0; c < 3; ++c)
            {
                data.sh[i * 3 + c] = (colors[i][c] - 0.5f) / kShC0;
            }
        }
    }
    data.info.kind = PV3D_POINTS_GAUSSIAN_SPLATS;
}

/// Reads a constant or per-point primvar into n values (false when absent or mismatched).
template <typename T>
bool ReadPerPoint(const UsdGeomPrimvar& primvar, UsdTimeCode time, size_t n, VtArray<T>& out)
{
    if (!primvar || !primvar.HasValue())
    {
        return false;
    }
    VtArray<T> values;
    if (!primvar.ComputeFlattened(&values, time) || values.empty())
    {
        return false;
    }
    if (values.size() == n)
    {
        out = values;
        return true;
    }
    if (primvar.GetInterpolation() == UsdGeomTokens->constant || values.size() == 1)
    {
        out.assign(n, values[0]);
        return true;
    }
    return false;
}

class Extractor
{
public:
    Extractor(ExtractionState& state, StageState& stage, const ExtractOptions& options, std::vector<SdfPath> filter)
        : state_(state), stage_(stage), options_(options), filter_(std::move(filter)), xforms_(state.time)
    {
        metersPerUnit_ = UsdGeomGetStageMetersPerUnit(stage.stage);
        if (!std::isfinite(metersPerUnit_) || metersPerUnit_ <= 0)
        {
            metersPerUnit_ = 0.01;
        }
    }

    void Run()
    {
        const auto predicate = UsdTraverseInstanceProxies(UsdPrimDefaultPredicate);
        const UsdPrimRange range(stage_.stage->GetPseudoRoot(), predicate);
        SdfPath invisibleRoot;
        for (auto it = range.begin(); it != range.end(); ++it)
        {
            const UsdPrim prim = *it;
            if (prim.IsPseudoRoot())
            {
                continue;
            }
            if (!invisibleRoot.IsEmpty() && !prim.GetPath().HasPrefix(invisibleRoot))
            {
                invisibleRoot = SdfPath();
            }
            if (!PurposeAllowed(prim, options_.flags))
            {
                it.PruneChildren();
                continue;
            }
            if (invisibleRoot.IsEmpty() && IsInvisibleHere(prim, state_.time))
            {
                if ((options_.flags & PV3D_EXTRACT_SKIP_INVISIBLE) != 0)
                {
                    it.PruneChildren();
                    continue;
                }
                invisibleRoot = prim.GetPath();
            }
            const bool invisible = !invisibleRoot.IsEmpty();
            if (prim.IsA<UsdGeomPointInstancer>())
            {
                if ((options_.flags & PV3D_EXTRACT_NO_INSTANCERS) == 0 && Included(prim.GetPath(), true))
                {
                    ExpandInstancer(UsdGeomPointInstancer(prim), invisible);
                }
                it.PruneChildren(); // prototypes are drawn through the instancer only
                continue;
            }
            if (IsMeshLike(prim))
            {
                if (Included(prim.GetPath(), false))
                {
                    AddMesh(prim, invisible);
                }
            }
            else if (prim.IsA<UsdGeomPoints>() || prim.IsA<UsdVolParticleField3DGaussianSplat>())
            {
                if (Included(prim.GetPath(), false))
                {
                    AddPoints(prim, invisible);
                }
            }
            else if (prim.IsA<UsdVolVolume>())
            {
                if (Included(prim.GetPath(), false))
                {
                    AddVolume(prim);
                }
                it.PruneChildren();
            }
            else if (prim.IsA<UsdGeomCamera>())
            {
                ExtractCamera(state_, prim, metersPerUnit_);
                NoteTransform(prim);
            }
            else if (prim.HasAPI<UsdLuxLightAPI>())
            {
                ExtractLight(state_, prim);
                NoteTransform(prim);
            }
        }
    }

private:
    bool Included(const SdfPath& path, bool isInstancer) const
    {
        if (filter_.empty())
        {
            return true;
        }
        for (const SdfPath& f : filter_)
        {
            if (path.HasPrefix(f) || (isInstancer && f.HasPrefix(path)))
            {
                return true;
            }
        }
        return false;
    }

    void NoteTransform(const UsdPrim& prim)
    {
        for (UsdPrim p = prim; p && !p.IsPseudoRoot(); p = p.GetParent())
        {
            const auto found = varying_.find(p.GetPath());
            bool varying;
            if (found != varying_.end())
            {
                varying = found->second;
            }
            else
            {
                varying = xforms_.TransformMightBeTimeVarying(p);
                varying_.emplace(p.GetPath(), varying);
            }
            if (varying)
            {
                state_.timeVaryingTransforms.insert(prim.GetPath().GetString());
                return;
            }
        }
    }

    bool WithinTriangleBudget(uint64_t triangles, const std::string& path)
    {
        if (state_.triangleCount + triangles > PV3D_MAX_TRIANGLES)
        {
            if (!triangleBudgetWarned_)
            {
                state_.Warn("The scene exceeds " + std::to_string(PV3D_MAX_TRIANGLES / 1000000) + " million triangles; '" + path +
                            "' and later meshes were skipped.");
                triangleBudgetWarned_ = true;
            }
            return false;
        }
        state_.triangleCount += triangles;
        return true;
    }

    void AddMesh(const UsdPrim& prim, bool invisible)
    {
        MeshData mesh;
        if (!ExtractMesh(state_, stage_, prim, options_, mesh))
        {
            return;
        }
        if (!WithinTriangleBudget(mesh.indices.size() / 3, mesh.primPath))
        {
            return;
        }
        if (invisible)
        {
            mesh.flags |= PV3D_MESH_INVISIBLE;
        }
        if (state_.timeVaryingGeometry.count(mesh.primPath) != 0)
        {
            mesh.flags |= PV3D_MESH_TIME_VARYING;
        }
        ComputeTangents(mesh);
        NoteTransform(prim);
        state_.meshes.push_back(std::move(mesh));
    }

    void ExpandInstancer(const UsdGeomPointInstancer& instancer, bool invisible)
    {
        const UsdTimeCode time = state_.time;
        const std::string instancerPath = instancer.GetPath().GetString();
        VtArray<GfMatrix4d> transforms;
        if (!instancer.ComputeInstanceTransformsAtTime(&transforms, time, time, UsdGeomPointInstancer::IncludeProtoXform,
                                                       UsdGeomPointInstancer::IgnoreMask))
        {
            state_.Warn("Cannot compute the instances of '" + instancerPath + "'.");
            return;
        }
        VtIntArray protoIndices;
        instancer.GetProtoIndicesAttr().Get(&protoIndices, time);
        const std::vector<bool> mask = instancer.ComputeMaskAtTime(time);
        SdfPathVector prototypes;
        instancer.GetPrototypesRel().GetForwardedTargets(&prototypes);
        if (instancer.GetPositionsAttr().ValueMightBeTimeVarying() || instancer.GetOrientationsAttr().ValueMightBeTimeVarying() ||
            instancer.GetScalesAttr().ValueMightBeTimeVarying() || instancer.GetProtoIndicesAttr().ValueMightBeTimeVarying())
        {
            state_.timeVaryingGeometry.insert(instancerPath);
        }
        NoteTransform(instancer.GetPrim());
        const auto predicate = UsdTraverseInstanceProxies(UsdPrimDefaultPredicate);
        for (size_t p = 0; p < prototypes.size(); ++p)
        {
            std::vector<GfMatrix4d> instances;
            for (size_t i = 0; i < protoIndices.size() && i < transforms.size(); ++i)
            {
                if (protoIndices[i] == static_cast<int>(p) && (mask.empty() || (i < mask.size() && mask[i])))
                {
                    instances.push_back(transforms[i]);
                }
            }
            const UsdPrim prototype = stage_.stage->GetPrimAtPath(prototypes[p]);
            if (instances.empty() || !prototype)
            {
                continue;
            }
            const GfMatrix4d protoWorldInverse = xforms_.GetLocalToWorldTransform(prototype).GetInverse();
            const UsdPrimRange range(prototype, predicate);
            for (auto it = range.begin(); it != range.end(); ++it)
            {
                const UsdPrim prim = *it;
                if (!PurposeAllowed(prim, options_.flags) || IsInvisibleHere(prim, time))
                {
                    it.PruneChildren();
                    continue;
                }
                if (prim.IsA<UsdGeomPointInstancer>())
                {
                    state_.Warn("Nested PointInstancer '" + prim.GetPath().GetString() + "' is not expanded.");
                    it.PruneChildren();
                    continue;
                }
                if (!IsMeshLike(prim))
                {
                    continue;
                }
                MeshData mesh;
                if (!ExtractMesh(state_, stage_, prim, options_, mesh))
                {
                    continue;
                }
                if (!WithinTriangleBudget(static_cast<uint64_t>(mesh.indices.size() / 3) * instances.size(), mesh.primPath))
                {
                    return;
                }
                // Mesh space -> prototype root space; the instance transform (IncludeProtoXform: the root's own local
                // transform, then the instance TRS) takes it into instancer space.
                const GfMatrix4d meshToProtoRoot = xforms_.GetLocalToWorldTransform(prim) * protoWorldInverse;
                mesh.transformPath = instancerPath;
                mesh.flags |= PV3D_MESH_INSTANCED;
                if (invisible)
                {
                    mesh.flags |= PV3D_MESH_INVISIBLE;
                }
                if (state_.timeVaryingGeometry.count(instancerPath) != 0 || state_.timeVaryingGeometry.count(mesh.primPath) != 0)
                {
                    mesh.flags |= PV3D_MESH_TIME_VARYING;
                }
                mesh.instances.reserve(instances.size());
                for (const GfMatrix4d& instance : instances)
                {
                    mesh.instances.emplace_back(meshToProtoRoot * instance);
                }
                ComputeTangents(mesh);
                state_.meshes.push_back(std::move(mesh));
            }
        }
    }

    void AddPoints(const UsdPrim& prim, bool invisible)
    {
        const UsdTimeCode time = state_.time;
        PointsData data;
        data.path = prim.GetPath().GetString();
        VtVec3fArray positions;
        VtVec3fArray scales;
        VtQuatfArray rotations;
        VtFloatArray opacities;
        VtVec3fArray sh;
        VtVec3fArray colors;
        uint32_t degree = 0;
        bool varying = false;
        if (const UsdVolParticleField3DGaussianSplat field{prim})
        {
            ReadFloatOrHalf<GfVec3f, GfVec3h>(field.GetPositionsAttr(), field.GetPositionshAttr(), time, positions);
            ReadFloatOrHalf<GfVec3f, GfVec3h>(field.GetScalesAttr(), field.GetScaleshAttr(), time, scales);
            ReadFloatOrHalf<GfQuatf, GfQuath>(field.GetOrientationsAttr(), field.GetOrientationshAttr(), time, rotations);
            ReadFloatOrHalf<float, GfHalf>(field.GetOpacitiesAttr(), field.GetOpacitieshAttr(), time, opacities);
            ReadFloatOrHalf<GfVec3f, GfVec3h>(field.GetRadianceSphericalHarmonicsCoefficientsAttr(), field.GetRadianceSphericalHarmonicsCoefficientshAttr(),
                                              time, sh);
            int authoredDegree = 0;
            field.GetRadianceSphericalHarmonicsDegreeAttr().Get(&authoredDegree);
            degree = static_cast<uint32_t>(std::clamp(authoredDegree, 0, 3));
            if (!positions.empty() && sh.size() != positions.size() * (degree + 1) * (degree + 1) && sh.size() % positions.size() == 0)
            {
                const uint32_t derived = DegreeFromCoefficientCount(sh.size() / positions.size());
                degree = derived == UINT32_MAX ? 0 : derived;
            }
            varying = field.GetPositionsAttr().ValueMightBeTimeVarying() || field.GetPositionshAttr().ValueMightBeTimeVarying();
            data.info.flags |= PV3D_POINTS_NATIVE_SCHEMA;
            data.info.kind = PV3D_POINTS_GAUSSIAN_SPLATS;
        }
        else
        {
            const UsdGeomPoints points(prim);
            points.GetPointsAttr().Get(&positions, time);
            varying = points.GetPointsAttr().ValueMightBeTimeVarying();
            const UsdGeomPrimvarsAPI primvars(prim);
            const size_t n = positions.size();
            VtFloatArray widths;
            if (points.GetWidthsAttr().Get(&widths, time) && !widths.empty())
            {
                data.widths.assign(n, widths[0]);
                if (widths.size() == n)
                {
                    data.widths.assign(widths.begin(), widths.end());
                }
                data.info.flags |= PV3D_POINTS_HAS_WIDTHS;
            }
            if (ReadPerPoint(points.GetDisplayColorPrimvar(), time, n, colors))
            {
                data.info.flags |= PV3D_POINTS_HAS_COLORS;
            }
            const bool hasScale = ReadPerPoint(primvars.GetPrimvar(TfToken("previewClone:splat:scale")), time, n, scales);
            VtVec4fArray rotations4;
            bool hasRotation = ReadPerPoint(primvars.GetPrimvar(TfToken("previewClone:splat:rotation")), time, n, rotations);
            if (!hasRotation && ReadPerPoint(primvars.GetPrimvar(TfToken("previewClone:splat:rotation")), time, n, rotations4))
            {
                rotations.resize(n);
                for (size_t i = 0; i < n; ++i)
                {
                    rotations[i] = GfQuatf(rotations4[i][3], rotations4[i][0], rotations4[i][1], rotations4[i][2]);
                }
                hasRotation = true;
            }
            const bool hasOpacity = ReadPerPoint(primvars.GetPrimvar(TfToken("previewClone:splat:opacity")), time, n, opacities);
            const UsdGeomPrimvar shPrimvar = primvars.GetPrimvar(TfToken("previewClone:splat:sh"));
            if (shPrimvar && n > 0 && shPrimvar.Get(&sh, time) && sh.size() % n == 0)
            {
                const uint32_t derived = DegreeFromCoefficientCount(sh.size() / n);
                degree = derived == UINT32_MAX ? 0 : derived;
                if (derived == UINT32_MAX)
                {
                    sh.clear();
                }
            }
            if (hasScale || hasRotation || hasOpacity || !sh.empty())
            {
                data.info.kind = PV3D_POINTS_GAUSSIAN_SPLATS;
                if (!hasScale && !data.widths.empty())
                {
                    scales.resize(n);
                    for (size_t i = 0; i < n; ++i)
                    {
                        scales[i] = GfVec3f(data.widths[i] * 0.5f);
                    }
                }
            }
            if (!colors.empty())
            {
                data.colors.resize(n * 3);
                std::memcpy(data.colors.data(), colors.data(), n * sizeof(GfVec3f));
            }
        }
        if (positions.empty())
        {
            return;
        }
        if (state_.pointCount + positions.size() > PV3D_MAX_SPLATS)
        {
            state_.Warn("The scene exceeds " + std::to_string(PV3D_MAX_SPLATS / 1000000) + " million points; '" + data.path + "' was skipped.");
            return;
        }
        state_.pointCount += positions.size();
        data.info.count = static_cast<uint32_t>(positions.size());
        data.positions.resize(positions.size() * 3);
        std::memcpy(data.positions.data(), positions.data(), positions.size() * sizeof(GfVec3f));
        GfRange3f bounds;
        for (const GfVec3f& p : positions)
        {
            bounds.UnionWith(p);
        }
        for (int a = 0; a < 3; ++a)
        {
            data.info.bounds_min[a] = bounds.IsEmpty() ? 0.0f : bounds.GetMin()[a];
            data.info.bounds_max[a] = bounds.IsEmpty() ? 0.0f : bounds.GetMax()[a];
        }
        if (data.info.kind == PV3D_POINTS_GAUSSIAN_SPLATS)
        {
            FinishSplats(data, scales, rotations, opacities, sh, degree, colors);
        }
        if (varying)
        {
            data.info.flags |= PV3D_POINTS_TIME_VARYING;
            state_.timeVaryingGeometry.insert(data.path);
        }
        if (invisible)
        {
            data.info.flags |= PV3D_POINTS_INVISIBLE;
        }
        NoteTransform(prim);
        state_.points.push_back(std::move(data));
    }

    void AddVolume(const UsdPrim& prim)
    {
        const UsdVolVolume volume(prim);
        VolumeData data;
        data.path = prim.GetPath().GetString();
        data.localToWorld = xforms_.GetLocalToWorldTransform(prim);
        const UsdVolVolume::FieldMap fields = volume.GetFieldPaths();
        const auto fieldType = [&](const SdfPath& path) {
            TfToken type;
            if (const UsdVolOpenVDBAsset asset{stage_.stage->GetPrimAtPath(path)})
            {
                asset.GetFieldDataTypeAttr().Get(&type);
            }
            return type;
        };
        TfToken densityName;
        if (fields.count(TfToken("density")) != 0)
        {
            densityName = TfToken("density");
        }
        else
        {
            for (const auto& [name, path] : fields)
            {
                const TfToken type = fieldType(path);
                if (type == TfToken("float") || type == TfToken("double") || type == TfToken("half"))
                {
                    densityName = name;
                    break;
                }
            }
            if (densityName.IsEmpty() && !fields.empty())
            {
                densityName = fields.begin()->first;
            }
        }
        const auto resolveField = [&](const TfToken& name, std::string& file, std::string& grid, GfMatrix4d* fieldToVolume) {
            const auto found = fields.find(name);
            if (found == fields.end())
            {
                return false;
            }
            const UsdVolOpenVDBAsset asset(stage_.stage->GetPrimAtPath(found->second));
            if (!asset)
            {
                state_.Warn("Volume field '" + found->second.GetString() + "' is not an OpenVDB asset; it is not drawn.");
                return false;
            }
            SdfAssetPath filePath;
            asset.GetFilePathAttr().Get(&filePath, state_.time);
            if (asset.GetFilePathAttr().ValueMightBeTimeVarying())
            {
                data.timeVarying = true;
            }
            if (filePath.GetResolvedPath().empty())
            {
                state_.Warn(IsAssetPathAllowed(filePath.GetAssetPath())
                                ? "Volume file '" + filePath.GetAssetPath() + "' was not found."
                                : "Skipped volume file '" + filePath.GetAssetPath() + "': network, device and URL asset paths are not allowed.");
                return false;
            }
            TfToken gridName;
            asset.GetFieldNameAttr().Get(&gridName, state_.time);
            file = filePath.GetResolvedPath();
            grid = gridName.IsEmpty() ? name.GetString() : gridName.GetString();
            if (fieldToVolume != nullptr)
            {
                *fieldToVolume = xforms_.GetLocalToWorldTransform(asset.GetPrim()) * data.localToWorld.GetInverse();
            }
            return true;
        };
        if (!densityName.IsEmpty() && resolveField(densityName, data.densityFile, data.densityGrid, &data.densityFieldToVolume))
        {
            data.densityFieldPath = fields.at(densityName).GetString();
        }
        for (const char* candidate : {"emission", "emissive", "heat", "temperature", "Cd"})
        {
            const TfToken name(candidate);
            if (name != densityName && resolveField(name, data.emissionFile, data.emissionGrid, nullptr))
            {
                break;
            }
        }
        const UsdShadeMaterial material = UsdShadeMaterialBindingAPI(prim).ComputeBoundMaterial();
        data.material = material ? MaterialIndexFor(state_, material) : -1;
        if (data.timeVarying)
        {
            state_.timeVaryingGeometry.insert(data.path);
        }
        NoteTransform(prim);
        state_.volumes.push_back(std::move(data));
    }

    ExtractionState& state_;
    StageState& stage_;
    const ExtractOptions& options_;
    std::vector<SdfPath> filter_;
    UsdGeomXformCache xforms_;
    std::unordered_map<SdfPath, bool, SdfPath::Hash> varying_;
    double metersPerUnit_ = 0.01;
    bool triangleBudgetWarned_ = false;
};

/// Clears the per-thread skinned points when the extraction ends (also on exceptions).
struct SkinnedScope
{
    explicit SkinnedScope(const std::map<SdfPath, VtVec3fArray>* skinned) { SetSkinnedPointsForThread(skinned); }
    ~SkinnedScope() { SetSkinnedPointsForThread(nullptr); }
    SkinnedScope(const SkinnedScope&) = delete;
    SkinnedScope& operator=(const SkinnedScope&) = delete;
};

template <typename T>
void CopyOut(const std::vector<T>& source, size_t components, float* destination, size_t count)
{
    if (destination == nullptr)
    {
        return;
    }
    if (source.empty())
    {
        std::fill(destination, destination + count * components, 0.0f);
        return;
    }
    std::memcpy(destination, source.data(), count * components * sizeof(float));
}

void RequireIndex(size_t index, size_t count, const char* what)
{
    Require(index < count, PV3D_E_NOT_FOUND, std::string("The ") + what + " index " + std::to_string(index) + " is out of range (" + std::to_string(count) + ").");
}
} // namespace

void ReleaseExtractionsOf(const StageState* owner)
{
    for (const uint64_t handle : Extractions().HandlesWhere([owner](const ExtractionState& e) { return e.owner == owner; }))
    {
        Extractions().Remove(handle);
    }
}

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_extract_begin(pv3d_stage stage, double timeCode, int32_t refineLevel, uint32_t flags, const char* pathFilter, uint32_t pathFilterBytes, uint32_t pathFilterCount, pv3d_extraction* outExtraction, pv3d_extract_counts* outCounts) noexcept
{
    return Guarded("pv3d_extract_begin", [&] {
        RequireArg(outExtraction, "outExtraction");
        *outExtraction = PV3D_NULL_HANDLE;
        const std::shared_ptr<StageState> stageState = GetStage(stage);
        Require(refineLevel >= 0 && refineLevel <= PV3D_MAX_REFINE_LEVEL, PV3D_E_INVALID_ARGUMENT, "refineLevel must be within 0..4.");
        std::vector<SdfPath> filter;
        for (const std::string& text : ParsePacked(pathFilter, pathFilterBytes, pathFilterCount))
        {
            filter.push_back(ParsePrimPath(text.c_str(), true));
        }
        auto state = std::make_shared<ExtractionState>();
        state->owner = stageState.get();
        state->thread = std::this_thread::get_id();
        state->time = ToTimeCode(timeCode);
        ExtractOptions options;
        options.refineLevel = refineLevel;
        options.flags = flags;

        DiagnosticCapture capture;
        std::map<SdfPath, VtVec3fArray> skinned;
        if ((flags & PV3D_EXTRACT_NO_SKINNING) == 0)
        {
            skinned = ComputeSkinnedPoints(*state, stageState->stage, state->time);
        }
        {
            SkinnedScope scope(&skinned);
            Extractor(*state, *stageState, options, std::move(filter)).Run();
        }
        for (const std::string& message : capture.Messages())
        {
            state->Warn(message);
        }
        if (outCounts != nullptr)
        {
            pv3d_extract_counts counts{};
            counts.mesh_count = static_cast<uint32_t>(state->meshes.size());
            counts.material_count = static_cast<uint32_t>(state->materials.size());
            counts.texture_count = static_cast<uint32_t>(state->textures.size());
            counts.camera_count = static_cast<uint32_t>(state->cameras.size());
            counts.light_count = static_cast<uint32_t>(state->lights.size());
            counts.points_count = static_cast<uint32_t>(state->points.size());
            counts.volume_count = static_cast<uint32_t>(state->volumes.size());
            counts.warning_count = static_cast<uint32_t>(state->warnings.size());
            uint64_t triangles = 0;
            for (const MeshData& mesh : state->meshes)
            {
                triangles += static_cast<uint64_t>(mesh.indices.size() / 3) * std::max<size_t>(1, mesh.instances.size());
            }
            counts.triangle_count = triangles;
            counts.point_count = state->pointCount;
            *outCounts = counts;
        }
        *outExtraction = Extractions().Add(state);
    });
}

PV3D_API pv3d_status pv3d_extract_end(pv3d_extraction extraction) noexcept
{
    return Guarded("pv3d_extract_end", [&] {
        if (extraction == PV3D_NULL_HANDLE)
        {
            return;
        }
        GetExtraction(extraction);
        Extractions().Remove(extraction);
    });
}

PV3D_API pv3d_status pv3d_extract_warnings(pv3d_extraction extraction, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) noexcept
{
    return Guarded("pv3d_extract_warnings", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        PackedStrings list;
        for (const std::string& warning : state->warnings)
        {
            list.Add(warning);
        }
        WritePacked(list, buffer, capacity, required, count);
    });
}

PV3D_API pv3d_status pv3d_extract_mesh_info(pv3d_extraction extraction, uint32_t index, pv3d_mesh_info* outInfo, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_mesh_info", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->meshes.size(), "mesh");
        const MeshData& mesh = state->meshes[index];
        PackedStrings list;
        list.Add(mesh.primPath);
        list.Add(mesh.transformPath);
        for (const MeshData::Part& part : mesh.parts)
        {
            list.Add(part.subsetPath);
        }
        WritePacked(list, text, capacity, required, nullptr);
        if (outInfo != nullptr)
        {
            pv3d_mesh_info info{};
            info.vertex_count = static_cast<uint32_t>(mesh.positions.size());
            info.index_count = static_cast<uint32_t>(mesh.indices.size());
            info.part_count = static_cast<uint32_t>(mesh.parts.size());
            info.instance_count = mesh.instances.empty() ? 1u : static_cast<uint32_t>(mesh.instances.size());
            info.flags = mesh.flags;
            info.refine_level = mesh.refineLevel;
            for (int a = 0; a < 3; ++a)
            {
                info.bounds_min[a] = mesh.bounds.IsEmpty() ? 0.0f : mesh.bounds.GetMin()[a];
                info.bounds_max[a] = mesh.bounds.IsEmpty() ? 0.0f : mesh.bounds.GetMax()[a];
            }
            *outInfo = info;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_mesh_data(pv3d_extraction extraction, uint32_t index, const pv3d_mesh_buffers* buffers) noexcept
{
    return Guarded("pv3d_extract_mesh_data", [&] {
        RequireArg(buffers, "buffers");
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->meshes.size(), "mesh");
        const MeshData& mesh = state->meshes[index];
        const size_t vertices = mesh.positions.size();
        const size_t instances = mesh.instances.empty() ? 1 : mesh.instances.size();
        const bool anyVertex = buffers->positions || buffers->normals || buffers->uv0 || buffers->tangents || buffers->colors;
        Require(!anyVertex || buffers->vertex_capacity >= vertices, PV3D_E_BUFFER_TOO_SMALL, "vertex_capacity is too small.");
        Require(buffers->indices == nullptr || buffers->index_capacity >= mesh.indices.size(), PV3D_E_BUFFER_TOO_SMALL, "index_capacity is too small.");
        Require(buffers->parts == nullptr || buffers->part_capacity >= mesh.parts.size(), PV3D_E_BUFFER_TOO_SMALL, "part_capacity is too small.");
        Require(buffers->instance_transforms == nullptr || buffers->instance_capacity >= instances, PV3D_E_BUFFER_TOO_SMALL, "instance_capacity is too small.");
        CopyOut(mesh.positions, 3, buffers->positions, vertices);
        CopyOut(mesh.normals, 3, buffers->normals, vertices);
        CopyOut(mesh.uv0, 2, buffers->uv0, vertices);
        CopyOut(mesh.tangents, 4, buffers->tangents, vertices);
        if (buffers->colors != nullptr && mesh.colors.empty())
        {
            std::fill(buffers->colors, buffers->colors + vertices * 4, 1.0f);
        }
        else
        {
            CopyOut(mesh.colors, 4, buffers->colors, vertices);
        }
        if (buffers->indices != nullptr && !mesh.indices.empty())
        {
            std::memcpy(buffers->indices, mesh.indices.data(), mesh.indices.size() * sizeof(uint32_t));
        }
        if (buffers->parts != nullptr)
        {
            for (size_t i = 0; i < mesh.parts.size(); ++i)
            {
                buffers->parts[i] = pv3d_mesh_part{mesh.parts[i].start, mesh.parts[i].count, mesh.parts[i].material, 0u};
            }
        }
        if (buffers->instance_transforms != nullptr)
        {
            if (mesh.instances.empty())
            {
                StoreMatrix(GfMatrix4d(1.0), buffers->instance_transforms);
            }
            for (size_t i = 0; i < mesh.instances.size(); ++i)
            {
                StoreMatrix(GfMatrix4d(mesh.instances[i]), buffers->instance_transforms + i * 16);
            }
        }
    });
}

PV3D_API pv3d_status pv3d_extract_material(pv3d_extraction extraction, uint32_t index, pv3d_material* outMaterial, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_material", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->materials.size(), "material");
        WriteText(state->materials[index].path, text, capacity, required);
        if (outMaterial != nullptr)
        {
            *outMaterial = state->materials[index].material;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_texture(pv3d_extraction extraction, uint32_t index, pv3d_texture* outTexture, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_texture", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->textures.size(), "texture");
        const TextureData& texture = state->textures[index];
        PackedStrings list;
        list.Add(texture.key);
        list.Add(texture.assetPath);
        list.Add(texture.resolvedPath);
        list.Add(texture.uvSet);
        WritePacked(list, text, capacity, required, nullptr);
        if (outTexture != nullptr)
        {
            *outTexture = texture.info;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_camera(pv3d_extraction extraction, uint32_t index, pv3d_camera* outCamera, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_camera", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->cameras.size(), "camera");
        WriteText(state->cameras[index].path, text, capacity, required);
        if (outCamera != nullptr)
        {
            *outCamera = state->cameras[index].camera;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_light(pv3d_extraction extraction, uint32_t index, pv3d_light* outLight, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_light", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->lights.size(), "light");
        WriteText(state->lights[index].path, text, capacity, required);
        if (outLight != nullptr)
        {
            *outLight = state->lights[index].light;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_points_info(pv3d_extraction extraction, uint32_t index, pv3d_points_info* outInfo, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_points_info", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->points.size(), "points");
        WriteText(state->points[index].path, text, capacity, required);
        if (outInfo != nullptr)
        {
            *outInfo = state->points[index].info;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_points_data(pv3d_extraction extraction, uint32_t index, const pv3d_points_buffers* buffers) noexcept
{
    return Guarded("pv3d_extract_points_data", [&] {
        RequireArg(buffers, "buffers");
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->points.size(), "points");
        const PointsData& points = state->points[index];
        const size_t n = points.info.count;
        const bool anyPerPoint = buffers->positions || buffers->widths || buffers->colors || buffers->scales || buffers->rotations || buffers->opacities;
        Require(!anyPerPoint || buffers->capacity >= n, PV3D_E_BUFFER_TOO_SMALL, "capacity is too small.");
        const size_t shFloats = points.sh.size();
        Require(buffers->sh == nullptr || buffers->sh_capacity >= shFloats, PV3D_E_BUFFER_TOO_SMALL, "sh_capacity is too small.");
        CopyOut(points.positions, 3, buffers->positions, n);
        CopyOut(points.widths, 1, buffers->widths, n);
        CopyOut(points.colors, 3, buffers->colors, n);
        CopyOut(points.scales, 3, buffers->scales, n);
        if (buffers->rotations != nullptr && points.rotations.empty())
        {
            for (size_t i = 0; i < n; ++i)
            {
                float* q = buffers->rotations + i * 4;
                q[0] = q[1] = q[2] = 0.0f;
                q[3] = 1.0f;
            }
        }
        else
        {
            CopyOut(points.rotations, 4, buffers->rotations, n);
        }
        if (buffers->opacities != nullptr && points.opacities.empty())
        {
            std::fill(buffers->opacities, buffers->opacities + n, 1.0f);
        }
        else
        {
            CopyOut(points.opacities, 1, buffers->opacities, n);
        }
        if (buffers->sh != nullptr && shFloats > 0)
        {
            std::memcpy(buffers->sh, points.sh.data(), shFloats * sizeof(float));
        }
    });
}

PV3D_API pv3d_status pv3d_extract_volume_info(pv3d_extraction extraction, uint32_t index, uint64_t maxVoxels, pv3d_volume_info* outInfo, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_extract_volume_info", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->volumes.size(), "volume");
        const VolumeData& volume = state->volumes[index];
        PackedStrings list;
        list.Add(volume.path);
        list.Add(volume.densityFieldPath);
        list.Add(volume.densityGrid);
        list.Add(volume.emissionGrid);
        WritePacked(list, text, capacity, required, nullptr);
        if (outInfo != nullptr)
        {
            const VolumeSample sample = SampleVolume(volume, maxVoxels, nullptr, 0, nullptr, 0);
            pv3d_volume_info info{};
            for (int a = 0; a < 3; ++a)
            {
                info.dims[a] = sample.dims[a];
                info.source_dims[a] = sample.sourceDims[a];
            }
            info.downsample = sample.downsample;
            info.has_emission = sample.hasEmission ? 1u : 0u;
            StoreMatrix(sample.localFromIndex, info.local_from_index);
            StoreMatrix(sample.localFromIndex * volume.localToWorld, info.world_from_index);
            info.material_index = volume.material;
            *outInfo = info;
        }
    });
}

PV3D_API pv3d_status pv3d_extract_volume_data(pv3d_extraction extraction, uint32_t index, uint64_t maxVoxels, float* density, uint64_t densityCapacity, float* emission, uint64_t emissionCapacity) noexcept
{
    return Guarded("pv3d_extract_volume_data", [&] {
        RequireArg(density, "density");
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        RequireIndex(index, state->volumes.size(), "volume");
        SampleVolume(state->volumes[index], maxVoxels, density, densityCapacity, emission, emissionCapacity);
    });
}

PV3D_API pv3d_status pv3d_extract_time_varying(pv3d_extraction extraction, uint32_t which, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) noexcept
{
    return Guarded("pv3d_extract_time_varying", [&] {
        const std::shared_ptr<ExtractionState> state = GetExtraction(extraction);
        Require(which == PV3D_VARYING_TRANSFORMS || which == PV3D_VARYING_GEOMETRY, PV3D_E_INVALID_ARGUMENT, "Unknown time-varying set.");
        PackedStrings list;
        for (const std::string& path : which == PV3D_VARYING_TRANSFORMS ? state->timeVaryingTransforms : state->timeVaryingGeometry)
        {
            list.Add(path);
        }
        WritePacked(list, buffer, capacity, required, count);
    });
}

} // extern "C"
