// Mesh extraction: triangulation with GeomSubset parts, OpenSubdiv uniform refinement, primvar interpolation (constant,
// uniform, vertex/varying, faceVarying), computed smooth normals, implicit gprims and UsdSkel skinning.
#include "extract.h"

#include <pxr/base/gf/math.h>
#include <pxr/usd/usd/primRange.h>
#include <pxr/usd/usdGeom/capsule.h>
#include <pxr/usd/usdGeom/cone.h>
#include <pxr/usd/usdGeom/cube.h>
#include <pxr/usd/usdGeom/cylinder.h>
#include <pxr/usd/usdGeom/plane.h>
#include <pxr/usd/usdGeom/primvarsAPI.h>
#include <pxr/usd/usdGeom/sphere.h>
#include <pxr/usd/usdGeom/subset.h>
#include <pxr/usd/usdGeom/tokens.h>
#include <pxr/usd/usdShade/materialBindingAPI.h>
#include <pxr/usd/usdSkel/animQuery.h>
#include <pxr/usd/usdSkel/binding.h>
#include <pxr/usd/usdSkel/cache.h>
#include <pxr/usd/usdSkel/root.h>
#include <pxr/usd/usdSkel/skeletonQuery.h>
#include <pxr/usd/usdSkel/skinningQuery.h>

#include <opensubdiv/far/primvarRefiner.h>
#include <opensubdiv/far/topologyDescriptor.h>

#include <algorithm>
#include <numeric>

namespace pv3d
{
namespace
{
enum class Interp
{
    None,
    Constant,
    Uniform,
    Vertex,
    Corner,
};

/// A primvar expanded to one of the interpolation classes above.
template <typename T>
struct Attr
{
    Interp interp = Interp::None;
    std::vector<T> values;

    bool PerCornerOrFace() const { return interp == Interp::Uniform || interp == Interp::Corner; }

    const T* Get(size_t face, size_t corner, size_t point) const
    {
        switch (interp)
        {
        case Interp::Constant:
            return values.empty() ? nullptr : &values[0];
        case Interp::Uniform:
            return face < values.size() ? &values[face] : nullptr;
        case Interp::Vertex:
            return point < values.size() ? &values[point] : nullptr;
        case Interp::Corner:
            return corner < values.size() ? &values[corner] : nullptr;
        default:
            return nullptr;
        }
    }
};

Interp ToInterp(const TfToken& token)
{
    if (token == UsdGeomTokens->constant)
    {
        return Interp::Constant;
    }
    if (token == UsdGeomTokens->uniform)
    {
        return Interp::Uniform;
    }
    if (token == UsdGeomTokens->vertex || token == UsdGeomTokens->varying)
    {
        return Interp::Vertex;
    }
    if (token == UsdGeomTokens->faceVarying)
    {
        return Interp::Corner;
    }
    return Interp::None;
}

/// Reads a primvar (flattened) and validates its element count for the given topology.
template <typename T>
Attr<T> ReadPrimvar(const UsdGeomPrimvar& primvar, UsdTimeCode time, size_t faceCount, size_t cornerCount, size_t pointCount)
{
    Attr<T> attr;
    if (!primvar || !primvar.HasValue())
    {
        return attr;
    }
    VtArray<T> values;
    if (!primvar.ComputeFlattened(&values, time) || values.empty())
    {
        return attr;
    }
    const Interp interp = ToInterp(primvar.GetInterpolation());
    const size_t expected = interp == Interp::Constant ? 1 : interp == Interp::Uniform ? faceCount : interp == Interp::Vertex ? pointCount : cornerCount;
    if (interp == Interp::None || values.size() < expected)
    {
        return attr;
    }
    attr.interp = interp;
    attr.values.assign(values.begin(), values.begin() + static_cast<std::ptrdiff_t>(expected));
    return attr;
}

/// The topology being triangulated (control cage or refined level).
struct Topology
{
    std::vector<GfVec3f> points;
    std::vector<int> counts;
    std::vector<int> indices;
    std::vector<uint8_t> holes;   // per face
    std::vector<int> baseFace;    // per face: the control face it came from
};

struct Primvars
{
    Attr<GfVec3f> normals;
    Attr<GfVec2f> uv;
    Attr<GfVec3f> color;
    Attr<float> opacity;
};

// --------------------------------------------------------------------------------------------------------------------
// OpenSubdiv
// --------------------------------------------------------------------------------------------------------------------

template <typename T>
struct OsdValue
{
    T value{};
    void Clear(void* = nullptr) { value = T(0); }
    void AddWithWeight(const OsdValue& source, float weight) { value += source.value * weight; }
};

template <>
struct OsdValue<GfVec3f>
{
    GfVec3f value{0.0f};
    void Clear(void* = nullptr) { value = GfVec3f(0.0f); }
    void AddWithWeight(const OsdValue& source, float weight) { value += source.value * weight; }
};

template <>
struct OsdValue<GfVec2f>
{
    GfVec2f value{0.0f};
    void Clear(void* = nullptr) { value = GfVec2f(0.0f); }
    void AddWithWeight(const OsdValue& source, float weight) { value += source.value * weight; }
};

template <typename T>
std::vector<T> RefineVertex(const OpenSubdiv::Far::TopologyRefiner& refiner, const std::vector<T>& base, int levels)
{
    OpenSubdiv::Far::PrimvarRefiner primvarRefiner(refiner);
    std::vector<OsdValue<T>> current(base.size());
    for (size_t i = 0; i < base.size(); ++i)
    {
        current[i].value = base[i];
    }
    for (int level = 1; level <= levels; ++level)
    {
        std::vector<OsdValue<T>> next(static_cast<size_t>(refiner.GetLevel(level).GetNumVertices()));
        const OsdValue<T>* source = current.data();
        OsdValue<T>* destination = next.data();
        primvarRefiner.Interpolate(level, source, destination);
        current.swap(next);
    }
    std::vector<T> out(current.size());
    for (size_t i = 0; i < current.size(); ++i)
    {
        out[i] = current[i].value;
    }
    return out;
}

template <typename T>
std::vector<T> RefineFaceVarying(const OpenSubdiv::Far::TopologyRefiner& refiner, const std::vector<T>& baseValues, int levels)
{
    OpenSubdiv::Far::PrimvarRefiner primvarRefiner(refiner);
    std::vector<OsdValue<T>> current(baseValues.size());
    for (size_t i = 0; i < baseValues.size(); ++i)
    {
        current[i].value = baseValues[i];
    }
    for (int level = 1; level <= levels; ++level)
    {
        std::vector<OsdValue<T>> next(static_cast<size_t>(refiner.GetLevel(level).GetNumFVarValues(0)));
        const OsdValue<T>* source = current.data();
        OsdValue<T>* destination = next.data();
        primvarRefiner.InterpolateFaceVarying(level, source, destination, 0);
        current.swap(next);
    }
    std::vector<T> out(current.size());
    for (size_t i = 0; i < current.size(); ++i)
    {
        out[i] = current[i].value;
    }
    return out;
}

OpenSubdiv::Sdc::Options::FVarLinearInterpolation FVarInterpolation(const TfToken& token)
{
    using O = OpenSubdiv::Sdc::Options;
    if (token == UsdGeomTokens->none)
    {
        return O::FVAR_LINEAR_NONE;
    }
    if (token == UsdGeomTokens->cornersOnly)
    {
        return O::FVAR_LINEAR_CORNERS_ONLY;
    }
    if (token == UsdGeomTokens->cornersPlus2)
    {
        return O::FVAR_LINEAR_CORNERS_PLUS2;
    }
    if (token == UsdGeomTokens->boundaries)
    {
        return O::FVAR_LINEAR_BOUNDARIES;
    }
    if (token == UsdGeomTokens->all)
    {
        return O::FVAR_LINEAR_ALL;
    }
    return O::FVAR_LINEAR_CORNERS_PLUS1;
}

/// Refines the control cage uniformly; faceVarying uv and vertex primvars are refined, uniform ones follow the parent
/// face, faceVarying colours/normals are dropped (normals are recomputed on subdivision surfaces).
bool Refine(const UsdGeomMesh& mesh, UsdTimeCode time, const TfToken& scheme, int level, Topology& topology, Primvars& primvars, std::string& warning)
{
    using namespace OpenSubdiv;
    if (std::any_of(topology.counts.begin(), topology.counts.end(), [](int c) { return c < 3 || c > Vtr::VALENCE_LIMIT; }))
    {
        warning = "'" + mesh.GetPath().GetString() + "' has degenerate faces; drawn unrefined.";
        return false;
    }
    Sdc::SchemeType type = Sdc::SCHEME_CATMARK;
    if (scheme == UsdGeomTokens->loop)
    {
        type = Sdc::SCHEME_LOOP;
        if (std::any_of(topology.counts.begin(), topology.counts.end(), [](int c) { return c != 3; }))
        {
            warning = "Loop subdivision needs triangles; '" + mesh.GetPath().GetString() + "' was not refined.";
            return false;
        }
    }
    else if (scheme == UsdGeomTokens->bilinear)
    {
        type = Sdc::SCHEME_BILINEAR;
    }

    Sdc::Options options;
    TfToken boundary = UsdGeomTokens->edgeAndCorner;
    mesh.GetInterpolateBoundaryAttr().Get(&boundary, time);
    options.SetVtxBoundaryInterpolation(boundary == UsdGeomTokens->none       ? Sdc::Options::VTX_BOUNDARY_NONE
                                        : boundary == UsdGeomTokens->edgeOnly ? Sdc::Options::VTX_BOUNDARY_EDGE_ONLY
                                                                              : Sdc::Options::VTX_BOUNDARY_EDGE_AND_CORNER);
    TfToken fvar = UsdGeomTokens->cornersPlus1;
    mesh.GetFaceVaryingLinearInterpolationAttr().Get(&fvar, time);
    options.SetFVarLinearInterpolation(FVarInterpolation(fvar));

    // Creases: USD stores chains; OpenSubdiv wants edges.
    VtIntArray creaseIndices, creaseLengths, cornerIndices, holeIndices;
    VtFloatArray creaseSharpness, cornerSharpness;
    mesh.GetCreaseIndicesAttr().Get(&creaseIndices, time);
    mesh.GetCreaseLengthsAttr().Get(&creaseLengths, time);
    mesh.GetCreaseSharpnessesAttr().Get(&creaseSharpness, time);
    mesh.GetCornerIndicesAttr().Get(&cornerIndices, time);
    mesh.GetCornerSharpnessesAttr().Get(&cornerSharpness, time);
    std::vector<Far::Index> creasePairs;
    std::vector<float> creaseWeights;
    {
        const bool perCrease = creaseSharpness.size() == creaseLengths.size();
        size_t offset = 0;
        size_t edgeIndex = 0;
        for (size_t c = 0; c < creaseLengths.size(); ++c)
        {
            const int length = creaseLengths[c];
            if (length < 2 || offset + static_cast<size_t>(length) > creaseIndices.size())
            {
                break;
            }
            for (int e = 0; e + 1 < length; ++e, ++edgeIndex)
            {
                const int from = creaseIndices[offset + e];
                const int to = creaseIndices[offset + e + 1];
                if (from < 0 || to < 0 || static_cast<size_t>(from) >= topology.points.size() || static_cast<size_t>(to) >= topology.points.size())
                {
                    continue; // damaged data: OpenSubdiv does not check these indices
                }
                const float sharpness = perCrease ? creaseSharpness[c] : (edgeIndex < creaseSharpness.size() ? creaseSharpness[edgeIndex] : 0.0f);
                creasePairs.push_back(from);
                creasePairs.push_back(to);
                creaseWeights.push_back(sharpness);
            }
            offset += static_cast<size_t>(length);
        }
    }
    std::vector<Far::Index> corners;
    std::vector<float> cornerWeights;
    for (size_t i = 0; i < cornerIndices.size() && i < cornerSharpness.size(); ++i)
    {
        if (cornerIndices[i] >= 0 && static_cast<size_t>(cornerIndices[i]) < topology.points.size())
        {
            corners.push_back(cornerIndices[i]);
            cornerWeights.push_back(cornerSharpness[i]);
        }
    }
    std::vector<Far::Index> holes;
    for (size_t f = 0; f < topology.holes.size(); ++f)
    {
        if (topology.holes[f] != 0)
        {
            holes.push_back(static_cast<Far::Index>(f));
        }
    }

    Far::TopologyDescriptor descriptor;
    descriptor.numVertices = static_cast<int>(topology.points.size());
    descriptor.numFaces = static_cast<int>(topology.counts.size());
    descriptor.numVertsPerFace = topology.counts.data();
    descriptor.vertIndicesPerFace = topology.indices.data();
    descriptor.numCreases = static_cast<int>(creaseWeights.size());
    descriptor.creaseVertexIndexPairs = creasePairs.data();
    descriptor.creaseWeights = creaseWeights.data();
    descriptor.numCorners = static_cast<int>(corners.size());
    descriptor.cornerVertexIndices = corners.data();
    descriptor.cornerWeights = cornerWeights.data();
    descriptor.numHoles = static_cast<int>(holes.size());
    descriptor.holeIndices = holes.data();

    // Face-varying uv: identity value indices over the expanded corner values.
    std::vector<Far::Index> fvarIndices;
    Far::TopologyDescriptor::FVarChannel channel{};
    if (primvars.uv.interp == Interp::Corner)
    {
        fvarIndices.resize(primvars.uv.values.size());
        std::iota(fvarIndices.begin(), fvarIndices.end(), 0);
        channel.numValues = static_cast<int>(primvars.uv.values.size());
        channel.valueIndices = fvarIndices.data();
        descriptor.numFVarChannels = 1;
        descriptor.fvarChannels = &channel;
    }

    using Factory = Far::TopologyRefinerFactory<Far::TopologyDescriptor>;
    std::unique_ptr<Far::TopologyRefiner> refiner(Factory::Create(descriptor, Factory::Options(type, options)));
    if (!refiner)
    {
        warning = "OpenSubdiv rejected the topology of '" + mesh.GetPath().GetString() + "'; drawn unrefined.";
        return false;
    }
    Far::TopologyRefiner::UniformOptions uniform(level);
    uniform.fullTopologyInLastLevel = true;
    refiner->RefineUniform(uniform);

    Topology refined;
    refined.points = RefineVertex(*refiner, topology.points, level);
    const Far::TopologyLevel& last = refiner->GetLevel(level);
    const int faceCount = last.GetNumFaces();
    refined.counts.reserve(static_cast<size_t>(faceCount));
    refined.holes.resize(static_cast<size_t>(faceCount));
    refined.baseFace.resize(static_cast<size_t>(faceCount));
    for (int f = 0; f < faceCount; ++f)
    {
        const Far::ConstIndexArray vertices = last.GetFaceVertices(f);
        refined.counts.push_back(vertices.size());
        for (int i = 0; i < vertices.size(); ++i)
        {
            refined.indices.push_back(vertices[i]);
        }
        refined.holes[static_cast<size_t>(f)] = last.IsFaceHole(f) ? 1 : 0;
        int parent = f;
        for (int l = level; l >= 1; --l)
        {
            parent = refiner->GetLevel(l).GetFaceParentFace(parent);
        }
        refined.baseFace[static_cast<size_t>(f)] = topology.baseFace[static_cast<size_t>(parent)];
    }

    Primvars out;
    if (primvars.uv.interp == Interp::Vertex)
    {
        out.uv.interp = Interp::Vertex;
        out.uv.values = RefineVertex(*refiner, primvars.uv.values, level);
    }
    else if (primvars.uv.interp == Interp::Corner)
    {
        const std::vector<GfVec2f> values = RefineFaceVarying(*refiner, primvars.uv.values, level);
        out.uv.interp = Interp::Corner;
        for (int f = 0; f < faceCount; ++f)
        {
            const Far::ConstIndexArray fv = last.GetFaceFVarValues(f, 0);
            for (int i = 0; i < fv.size(); ++i)
            {
                out.uv.values.push_back(values[static_cast<size_t>(fv[i])]);
            }
        }
    }
    else if (primvars.uv.interp == Interp::Constant)
    {
        out.uv = primvars.uv;
    }
    const auto refineColorLike = [&](const auto& source, auto& target) {
        if (source.interp == Interp::Vertex)
        {
            target.interp = Interp::Vertex;
            target.values = RefineVertex(*refiner, source.values, level);
        }
        else if (source.interp == Interp::Constant)
        {
            target = source;
        }
        else if (source.interp == Interp::Uniform)
        {
            target.interp = Interp::Uniform;
            target.values.resize(static_cast<size_t>(faceCount));
            for (int f = 0; f < faceCount; ++f)
            {
                target.values[static_cast<size_t>(f)] = source.values[static_cast<size_t>(refined.baseFace[static_cast<size_t>(f)])];
            }
        }
    };
    refineColorLike(primvars.color, out.color);
    refineColorLike(primvars.opacity, out.opacity);
    topology = std::move(refined);
    primvars = std::move(out);
    return true;
}

// --------------------------------------------------------------------------------------------------------------------
// Implicit gprims
// --------------------------------------------------------------------------------------------------------------------

/// Maps a Z-aligned local point to the gprim axis.
GfVec3f AxisFromZ(const GfVec3f& p, const TfToken& axis)
{
    if (axis == UsdGeomTokens->x)
    {
        return GfVec3f(p[2], p[0], p[1]);
    }
    if (axis == UsdGeomTokens->y)
    {
        return GfVec3f(p[1], p[2], p[0]);
    }
    return p;
}

/// One ring of a lathe profile: radius, height and the outward normal in the (radial, z) plane.
struct LatheRow
{
    float r = 0.0f;
    float z = 0.0f;
    float normalR = 0.0f;
    float normalZ = 0.0f;
};

/// Adds a side surface around Z: rows from bottom to top, `segments` around. Rows with r == 0 are poles, whose points
/// stay separate per segment so that each keeps its own normal. `normals` receives one analytic normal per point.
void Lathe(const std::vector<LatheRow>& rows, int segments, const TfToken& axis, Topology& topology, std::vector<GfVec3f>& normals)
{
    const int base = static_cast<int>(topology.points.size());
    for (const LatheRow& row : rows)
    {
        const float length = std::hypot(row.normalR, row.normalZ);
        for (int s = 0; s < segments; ++s)
        {
            const float angle = 2.0f * static_cast<float>(M_PI) * static_cast<float>(s) / static_cast<float>(segments);
            const float cosine = std::cos(angle), sine = std::sin(angle);
            topology.points.push_back(AxisFromZ(GfVec3f(row.r * cosine, row.r * sine, row.z), axis));
            normals.push_back(AxisFromZ(GfVec3f(row.normalR * cosine, row.normalR * sine, row.normalZ) / length, axis));
        }
    }
    for (int row = 0; row + 1 < static_cast<int>(rows.size()); ++row)
    {
        for (int s = 0; s < segments; ++s)
        {
            const int next = (s + 1) % segments;
            const int a = base + row * segments + s;
            const int b = base + row * segments + next;
            const int c = base + (row + 1) * segments + next;
            const int d = base + (row + 1) * segments + s;
            topology.counts.push_back(4);
            topology.indices.insert(topology.indices.end(), {a, b, c, d});
        }
    }
}

/// Adds a flat disc with its own points (so the rim stays a hard edge) facing +Z (top) or -Z.
void LatheCap(float radius, float z, bool top, int segments, const TfToken& axis, Topology& topology, std::vector<GfVec3f>& normals)
{
    const int base = static_cast<int>(topology.points.size());
    topology.counts.push_back(segments);
    for (int s = 0; s < segments; ++s)
    {
        const float angle = 2.0f * static_cast<float>(M_PI) * static_cast<float>(s) / static_cast<float>(segments);
        topology.points.push_back(AxisFromZ(GfVec3f(radius * std::cos(angle), radius * std::sin(angle), z), axis));
        normals.push_back(AxisFromZ(GfVec3f(0.0f, 0.0f, top ? 1.0f : -1.0f), axis));
        topology.indices.push_back(base + (top ? s : segments - 1 - s));
    }
}

/// Tessellates an implicit gprim with one analytic normal per point (hard edges have split points).
bool TessellateImplicit(const UsdPrim& prim, UsdTimeCode time, Topology& topology, std::vector<GfVec3f>& normals)
{
    constexpr int segments = 48;
    if (const UsdGeomCube cube{prim})
    {
        double size = 2.0;
        cube.GetSizeAttr().Get(&size, time);
        const float h = static_cast<float>(size * 0.5);
        const GfVec3f corners[8] = {{-h, -h, -h}, {h, -h, -h}, {h, h, -h}, {-h, h, -h}, {-h, -h, h}, {h, -h, h}, {h, h, h}, {-h, h, h}};
        const int faces[6][4] = {{0, 3, 2, 1}, {4, 5, 6, 7}, {0, 1, 5, 4}, {2, 3, 7, 6}, {1, 2, 6, 5}, {0, 4, 7, 3}};
        const GfVec3f faceNormals[6] = {{0, 0, -1}, {0, 0, 1}, {0, -1, 0}, {0, 1, 0}, {1, 0, 0}, {-1, 0, 0}};
        for (int f = 0; f < 6; ++f)
        {
            topology.counts.push_back(4);
            for (const int corner : faces[f])
            {
                topology.indices.push_back(static_cast<int>(topology.points.size()));
                topology.points.push_back(corners[corner]);
                normals.push_back(faceNormals[f]);
            }
        }
        return true;
    }
    if (const UsdGeomSphere sphere{prim})
    {
        double radius = 1.0;
        sphere.GetRadiusAttr().Get(&radius, time);
        std::vector<LatheRow> rows;
        constexpr int rings = 24;
        for (int i = 0; i <= rings; ++i)
        {
            const double phi = M_PI * (static_cast<double>(i) / rings - 0.5);
            const float cosine = i == 0 || i == rings ? 0.0f : static_cast<float>(std::cos(phi));
            const float sine = static_cast<float>(std::sin(phi));
            rows.push_back({static_cast<float>(radius) * cosine, static_cast<float>(radius) * sine, cosine, sine});
        }
        Lathe(rows, segments, UsdGeomTokens->z, topology, normals);
        return true;
    }
    if (const UsdGeomCylinder cylinder{prim})
    {
        double radius = 1.0, height = 2.0;
        TfToken axis = UsdGeomTokens->z;
        cylinder.GetRadiusAttr().Get(&radius, time);
        cylinder.GetHeightAttr().Get(&height, time);
        cylinder.GetAxisAttr().Get(&axis, time);
        const float r = static_cast<float>(radius), h = static_cast<float>(height * 0.5);
        Lathe({{r, -h, 1.0f, 0.0f}, {r, h, 1.0f, 0.0f}}, segments, axis, topology, normals);
        LatheCap(r, -h, false, segments, axis, topology, normals);
        LatheCap(r, h, true, segments, axis, topology, normals);
        return true;
    }
    if (const UsdGeomCone cone{prim})
    {
        double radius = 1.0, height = 2.0;
        TfToken axis = UsdGeomTokens->z;
        cone.GetRadiusAttr().Get(&radius, time);
        cone.GetHeightAttr().Get(&height, time);
        cone.GetAxisAttr().Get(&axis, time);
        const float r = static_cast<float>(radius), h = static_cast<float>(height * 0.5);
        // The side normal is perpendicular to the slope (r, -h) -> (0, h).
        const bool flat = !(r > 0.0f) && !(h > 0.0f);
        const float normalR = flat ? 1.0f : 2.0f * h, normalZ = flat ? 0.0f : r;
        Lathe({{r, -h, normalR, normalZ}, {0.0f, h, normalR, normalZ}}, segments, axis, topology, normals);
        LatheCap(r, -h, false, segments, axis, topology, normals);
        return true;
    }
    if (const UsdGeomCapsule capsule{prim})
    {
        double radius = 0.5, height = 1.0;
        TfToken axis = UsdGeomTokens->z;
        capsule.GetRadiusAttr().Get(&radius, time);
        capsule.GetHeightAttr().Get(&height, time);
        capsule.GetAxisAttr().Get(&axis, time);
        std::vector<LatheRow> rows;
        constexpr int half = 8;
        for (const double side : {-1.0, 1.0})
        {
            for (int i = 0; i <= half; ++i)
            {
                const double phi = M_PI * 0.5 * (static_cast<double>(i) / half - (side < 0 ? 1.0 : 0.0));
                const bool pole = side < 0 ? i == 0 : i == half;
                const float cosine = pole ? 0.0f : static_cast<float>(std::cos(phi));
                const float sine = static_cast<float>(std::sin(phi));
                rows.push_back({static_cast<float>(radius) * cosine, static_cast<float>(radius) * sine + static_cast<float>(side * height * 0.5), cosine, sine});
            }
        }
        Lathe(rows, segments, axis, topology, normals);
        return true;
    }
    if (const UsdGeomPlane plane{prim})
    {
        double width = 2.0, length = 2.0;
        TfToken axis = UsdGeomTokens->z;
        plane.GetWidthAttr().Get(&width, time);
        plane.GetLengthAttr().Get(&length, time);
        plane.GetAxisAttr().Get(&axis, time);
        const float w = static_cast<float>(width * 0.5), l = static_cast<float>(length * 0.5);
        for (const GfVec3f& p : {GfVec3f(-w, -l, 0), GfVec3f(w, -l, 0), GfVec3f(w, l, 0), GfVec3f(-w, l, 0)})
        {
            topology.points.push_back(AxisFromZ(p, axis));
            normals.push_back(AxisFromZ(GfVec3f(0.0f, 0.0f, 1.0f), axis));
        }
        topology.counts = {4};
        topology.indices = {0, 1, 2, 3};
        return true;
    }
    return false;
}

GfVec3f TriangleNormal(const GfVec3f& a, const GfVec3f& b, const GfVec3f& c)
{
    return GfCross(b - a, c - a); // length = 2 * area (area weighting)
}

/// Fallback when a mesh's own material has textures: the uv primvar the material reads.
std::string PreferredUvSet(const ExtractionState& state, int32_t material)
{
    if (material < 0 || static_cast<size_t>(material) >= state.materials.size())
    {
        return std::string();
    }
    const pv3d_material& m = state.materials[static_cast<size_t>(material)].material;
    for (const pv3d_texture_slot* slot : {&m.base_color_texture, &m.emissive_texture, &m.normal_texture, &m.roughness_texture, &m.metallic_texture,
                                          &m.opacity_texture, &m.occlusion_texture, &m.specular_texture})
    {
        if (slot->texture_index >= 0 && static_cast<size_t>(slot->texture_index) < state.textures.size())
        {
            return state.textures[static_cast<size_t>(slot->texture_index)].uvSet;
        }
    }
    return std::string();
}

UsdGeomPrimvar FindUvPrimvar(const UsdGeomPrimvarsAPI& primvars, const std::string& preferred)
{
    for (const std::string& name : {preferred, std::string("st"), std::string("uv"), std::string("st0"), std::string("UVMap"), std::string("map1")})
    {
        if (name.empty())
        {
            continue;
        }
        const UsdGeomPrimvar primvar = primvars.GetPrimvar(TfToken(name));
        if (primvar && primvar.HasValue() && (primvar.GetTypeName().GetScalarType() == SdfValueTypeNames->TexCoord2f ||
                                              primvar.GetTypeName().GetScalarType() == SdfValueTypeNames->Float2))
        {
            return primvar;
        }
    }
    for (const UsdGeomPrimvar& primvar : primvars.GetPrimvarsWithValues())
    {
        if (primvar.GetTypeName() == SdfValueTypeNames->TexCoord2fArray)
        {
            return primvar;
        }
    }
    return UsdGeomPrimvar();
}
} // namespace

std::map<SdfPath, VtVec3fArray> ComputeSkinnedPoints(ExtractionState& state, const UsdStageRefPtr& stage, UsdTimeCode time)
{
    std::map<SdfPath, VtVec3fArray> result;
    UsdSkelCache cache;
    UsdGeomXformCache xforms(time);
    const auto predicate = UsdTraverseInstanceProxies(UsdPrimDefaultPredicate);
    for (const UsdPrim& prim : stage->Traverse(predicate))
    {
        if (!prim.IsA<UsdSkelRoot>())
        {
            continue;
        }
        const UsdSkelRoot root(prim);
        cache.Populate(root, predicate);
        std::vector<UsdSkelBinding> bindings;
        if (!cache.ComputeSkelBindings(root, &bindings, predicate))
        {
            continue;
        }
        for (const UsdSkelBinding& binding : bindings)
        {
            const UsdSkelSkeletonQuery skelQuery = cache.GetSkelQuery(binding.GetSkeleton());
            if (!skelQuery)
            {
                continue;
            }
            VtMatrix4dArray skinning;
            if (!skelQuery.ComputeSkinningTransforms(&skinning, time))
            {
                state.Warn("Cannot compute the skinning transforms of '" + binding.GetSkeleton().GetPath().GetString() + "'.");
                continue;
            }
            const bool animated = skelQuery.GetAnimQuery() && skelQuery.GetAnimQuery().JointTransformsMightBeTimeVarying();
            const GfMatrix4d skelToWorld = xforms.GetLocalToWorldTransform(binding.GetSkeleton().GetPrim());
            for (const UsdSkelSkinningQuery& skinningQuery : binding.GetSkinningTargets())
            {
                const UsdPrim target = skinningQuery.GetPrim();
                const UsdGeomMesh mesh(target);
                if (!mesh)
                {
                    continue;
                }
                VtVec3fArray points;
                mesh.GetPointsAttr().Get(&points, time);
                if (skinningQuery.IsRigidlyDeformed())
                {
                    GfMatrix4d rigid(1.0);
                    if (!skinningQuery.ComputeSkinnedTransform(skinning, &rigid, time))
                    {
                        continue;
                    }
                    for (GfVec3f& p : points)
                    {
                        p = GfVec3f(rigid.Transform(GfVec3d(p)));
                    }
                }
                else if (!skinningQuery.ComputeSkinnedPoints(skinning, &points, time))
                {
                    state.Warn("Cannot skin '" + target.GetPath().GetString() + "'; drawn in its rest pose.");
                    continue;
                }
                // Skinned points are in skeleton space; bring them into the mesh's local space.
                const GfMatrix4d skelToMesh = skelToWorld * xforms.GetLocalToWorldTransform(target).GetInverse();
                for (GfVec3f& p : points)
                {
                    p = GfVec3f(skelToMesh.Transform(GfVec3d(p)));
                }
                result[target.GetPath()] = points;
                if (animated)
                {
                    state.timeVaryingGeometry.insert(target.GetPath().GetString());
                }
            }
        }
    }
    return result;
}

/// Skinned points computed for this extraction (set by extract.cpp before meshes are extracted).
thread_local const std::map<SdfPath, VtVec3fArray>* tlsSkinned = nullptr;

void SetSkinnedPointsForThread(const std::map<SdfPath, VtVec3fArray>* skinned)
{
    tlsSkinned = skinned;
}

bool ExtractMesh(ExtractionState& state, const StageState& stage, const UsdPrim& prim, const ExtractOptions& options, MeshData& out)
{
    (void)stage;
    const UsdTimeCode time = state.time;
    Topology topology;
    Primvars primvars;
    const UsdGeomMesh mesh(prim);
    bool subdivided = false;
    bool authoredNormals = false;
    // A polygonal mesh (subdivisionScheme "none") without normals is drawn faceted (UsdGeomMesh schema); subdivision
    // surfaces and posed meshes whose rest-pose normals were smooth get averaged point normals.
    bool faceted = false;
    const UsdGeomPrimvarsAPI primvarsApi(prim);

    // Material first: its uv set decides which primvar becomes uv0.
    const UsdShadeMaterial boundMaterial = UsdShadeMaterialBindingAPI(prim).ComputeBoundMaterial();
    const int32_t meshMaterial = boundMaterial ? MaterialIndexFor(state, boundMaterial) : -1;

    if (mesh)
    {
        VtVec3fArray points;
        VtIntArray counts, indices, holes;
        const VtVec3fArray* skinnedPoints = nullptr;
        if (tlsSkinned != nullptr)
        {
            const auto found = tlsSkinned->find(prim.GetPath());
            skinnedPoints = found != tlsSkinned->end() ? &found->second : nullptr;
        }
        const bool skinned = skinnedPoints != nullptr;
        if (skinned)
        {
            points = *skinnedPoints;
            out.flags |= PV3D_MESH_SKINNED;
        }
        else
        {
            mesh.GetPointsAttr().Get(&points, time);
        }
        mesh.GetFaceVertexCountsAttr().Get(&counts, time);
        mesh.GetFaceVertexIndicesAttr().Get(&indices, time);
        mesh.GetHoleIndicesAttr().Get(&holes, time);
        if (points.empty() || counts.empty())
        {
            return false;
        }
        // Validate the topology; invalid meshes are skipped with a warning (never crash on bad data).
        size_t total = 0;
        for (const int count : counts)
        {
            if (count < 0)
            {
                state.Warn("'" + prim.GetPath().GetString() + "' has a negative face vertex count; skipped.");
                return false;
            }
            total += static_cast<size_t>(count);
        }
        if (total != indices.size())
        {
            state.Warn("'" + prim.GetPath().GetString() + "' has inconsistent faceVertexCounts/Indices; skipped.");
            return false;
        }
        for (const int index : indices)
        {
            if (index < 0 || static_cast<size_t>(index) >= points.size())
            {
                state.Warn("'" + prim.GetPath().GetString() + "' has an out-of-range face vertex index; skipped.");
                return false;
            }
        }
        topology.points.assign(points.begin(), points.end());
        topology.counts.assign(counts.begin(), counts.end());
        topology.indices.assign(indices.begin(), indices.end());
        topology.holes.assign(counts.size(), 0);
        for (const int hole : holes)
        {
            if (hole >= 0 && static_cast<size_t>(hole) < counts.size())
            {
                topology.holes[static_cast<size_t>(hole)] = 1;
            }
        }
        topology.baseFace.resize(counts.size());
        std::iota(topology.baseFace.begin(), topology.baseFace.end(), 0);

        const size_t faceCount = counts.size(), cornerCount = indices.size(), pointCount = points.size();
        TfToken scheme = UsdGeomTokens->catmullClark;
        mesh.GetSubdivisionSchemeAttr().Get(&scheme, time);
        if (scheme == UsdGeomTokens->none)
        {
            UsdGeomPrimvar normalsPrimvar = primvarsApi.GetPrimvar(UsdGeomTokens->normals);
            if (normalsPrimvar && normalsPrimvar.HasValue())
            {
                primvars.normals = ReadPrimvar<GfVec3f>(normalsPrimvar, time, faceCount, cornerCount, pointCount);
            }
            else if (!skinned)
            {
                VtVec3fArray normals;
                if (mesh.GetNormalsAttr().Get(&normals, time) && !normals.empty())
                {
                    const Interp interp = ToInterp(mesh.GetNormalsInterpolation());
                    const size_t expected = interp == Interp::Constant ? 1 : interp == Interp::Uniform ? faceCount : interp == Interp::Vertex ? pointCount : cornerCount;
                    if (interp != Interp::None && normals.size() >= expected)
                    {
                        primvars.normals.interp = interp;
                        primvars.normals.values.assign(normals.begin(), normals.begin() + static_cast<std::ptrdiff_t>(expected));
                    }
                }
            }
            authoredNormals = primvars.normals.interp != Interp::None;
            if (skinned && authoredNormals)
            {
                primvars.normals = {}; // rest-pose normals do not match the posed points; recompute.
                authoredNormals = false;
            }
            else
            {
                faceted = !authoredNormals && !(skinned && mesh.GetNormalsAttr().HasAuthoredValue());
            }
        }
        primvars.uv = ReadPrimvar<GfVec2f>(FindUvPrimvar(primvarsApi, PreferredUvSet(state, meshMaterial)), time, faceCount, cornerCount, pointCount);
        primvars.color = ReadPrimvar<GfVec3f>(mesh.GetDisplayColorPrimvar(), time, faceCount, cornerCount, pointCount);
        primvars.opacity = ReadPrimvar<float>(mesh.GetDisplayOpacityPrimvar(), time, faceCount, cornerCount, pointCount);

        if (options.refineLevel > 0 && scheme != UsdGeomTokens->none)
        {
            std::string warning;
            if (Refine(mesh, time, scheme, options.refineLevel, topology, primvars, warning))
            {
                subdivided = true;
                out.refineLevel = static_cast<uint32_t>(options.refineLevel);
                out.flags |= PV3D_MESH_SUBDIVIDED;
            }
            else if (!warning.empty())
            {
                state.Warn(warning);
            }
        }
        TfToken orientation = UsdGeomTokens->rightHanded;
        mesh.GetOrientationAttr().Get(&orientation, time);
        if (orientation == UsdGeomTokens->leftHanded)
        {
            out.flags |= PV3D_MESH_LEFT_HANDED;
        }
        if (mesh.GetPointsAttr().ValueMightBeTimeVarying())
        {
            state.timeVaryingGeometry.insert(prim.GetPath().GetString());
        }
    }
    else
    {
        if (!TessellateImplicit(prim, time, topology, primvars.normals.values))
        {
            return false;
        }
        primvars.normals.interp = Interp::Vertex;
        authoredNormals = true;
        topology.holes.assign(topology.counts.size(), 0);
        topology.baseFace.resize(topology.counts.size());
        std::iota(topology.baseFace.begin(), topology.baseFace.end(), 0);
        out.flags |= PV3D_MESH_GPRIM_CONVERTED | PV3D_MESH_NORMALS_COMPUTED;
        const UsdGeomGprim gprim(prim);
        const size_t faces = topology.counts.size(), corners = topology.indices.size(), pts = topology.points.size();
        primvars.color = ReadPrimvar<GfVec3f>(gprim.GetDisplayColorPrimvar(), time, faces, corners, pts);
        primvars.opacity = ReadPrimvar<float>(gprim.GetDisplayOpacityPrimvar(), time, faces, corners, pts);
    }

    bool doubleSided = false;
    UsdGeomGprim(prim).GetDoubleSidedAttr().Get(&doubleSided, time);
    if (doubleSided)
    {
        out.flags |= PV3D_MESH_DOUBLE_SIDED;
    }
    const bool flip = (out.flags & PV3D_MESH_LEFT_HANDED) != 0;

    // Triangulate (fan) and remember each triangle's face and corner offsets.
    struct Triangle
    {
        int face;
        size_t corners[3];
    };
    std::vector<Triangle> triangles;
    std::vector<size_t> faceStart(topology.counts.size());
    {
        size_t offset = 0;
        for (size_t f = 0; f < topology.counts.size(); ++f)
        {
            faceStart[f] = offset;
            const int count = topology.counts[f];
            if (count >= 3 && topology.holes[f] == 0)
            {
                for (int i = 1; i + 1 < count; ++i)
                {
                    Triangle t{static_cast<int>(f), {offset, offset + static_cast<size_t>(i), offset + static_cast<size_t>(i + 1)}};
                    if (flip)
                    {
                        std::swap(t.corners[1], t.corners[2]);
                    }
                    triangles.push_back(t);
                }
            }
            offset += static_cast<size_t>(count);
        }
    }
    if (triangles.empty())
    {
        return false;
    }

    // Normals when none are authored: per face (faceted), else averaged per point. Every corner of a face receives the same
    // area-weighted face normal, so the fan triangulation of a polygon does not favour the fan's first corner.
    std::vector<GfVec3f> pointNormals;
    std::vector<GfVec3f> faceNormals;
    if (!authoredNormals || subdivided)
    {
        faceNormals.assign(topology.counts.size(), GfVec3f(0.0f));
        for (const Triangle& t : triangles)
        {
            const auto point = [&](int corner) { return topology.points[static_cast<size_t>(topology.indices[t.corners[corner]])]; };
            faceNormals[static_cast<size_t>(t.face)] += TriangleNormal(point(0), point(1), point(2));
        }
        if (!faceted)
        {
            pointNormals.assign(topology.points.size(), GfVec3f(0.0f));
            for (size_t f = 0; f < topology.counts.size(); ++f)
            {
                for (size_t corner = faceStart[f]; corner < faceStart[f] + static_cast<size_t>(topology.counts[f]); ++corner)
                {
                    pointNormals[static_cast<size_t>(topology.indices[corner])] += faceNormals[f];
                }
            }
            faceNormals.clear();
        }
        for (GfVec3f& n : faceNormals)
        {
            const float length = n.GetLength();
            n = length > 1e-20f ? n / length : GfVec3f(0.0f, 0.0f, 1.0f);
        }
        for (GfVec3f& n : pointNormals)
        {
            const float length = n.GetLength();
            n = length > 1e-20f ? n / length : GfVec3f(0.0f, 0.0f, 1.0f);
        }
        primvars.normals = {};
        out.flags |= PV3D_MESH_NORMALS_COMPUTED;
    }
    out.flags |= PV3D_MESH_HAS_NORMALS;

    const bool welded = faceNormals.empty() && !primvars.normals.PerCornerOrFace() && !primvars.uv.PerCornerOrFace() && !primvars.color.PerCornerOrFace() &&
                        !primvars.opacity.PerCornerOrFace();
    const bool hasUv = primvars.uv.interp != Interp::None;
    const bool hasColor = primvars.color.interp != Interp::None || primvars.opacity.interp != Interp::None;
    if (hasUv)
    {
        out.flags |= PV3D_MESH_HAS_UV0;
    }
    if (hasColor)
    {
        out.flags |= PV3D_MESH_HAS_COLORS;
    }

    const auto emitVertex = [&](size_t face, size_t corner, size_t point) {
        out.positions.push_back(topology.points[point]);
        GfVec3f normal = !faceNormals.empty() ? faceNormals[face] : !pointNormals.empty() ? pointNormals[point] : GfVec3f(0.0f, 0.0f, 1.0f);
        if (const GfVec3f* authored = primvars.normals.Get(face, corner, point))
        {
            normal = *authored;
            const float length = normal.GetLength();
            normal = length > 1e-20f ? normal / length : GfVec3f(0.0f, 0.0f, 1.0f);
            if (flip && mesh)
            {
                normal = -normal; // left-handed meshes author normals for the flipped winding
            }
        }
        out.normals.push_back(normal);
        if (hasUv)
        {
            const GfVec2f* uv = primvars.uv.Get(face, corner, point);
            out.uv0.push_back(uv != nullptr ? *uv : GfVec2f(0.0f));
        }
        if (hasColor)
        {
            const GfVec3f* color = primvars.color.Get(face, corner, point);
            const float* opacity = primvars.opacity.Get(face, corner, point);
            const GfVec3f c = color != nullptr ? *color : GfVec3f(0.18f);
            out.colors.emplace_back(c[0], c[1], c[2], opacity != nullptr ? *opacity : 1.0f);
        }
    };

    std::vector<uint32_t> triangleIndices; // 3 per triangle, before part sorting
    triangleIndices.reserve(triangles.size() * 3);
    if (welded)
    {
        for (size_t p = 0; p < topology.points.size(); ++p)
        {
            emitVertex(0, 0, p);
        }
        for (const Triangle& t : triangles)
        {
            for (const size_t corner : t.corners)
            {
                triangleIndices.push_back(static_cast<uint32_t>(topology.indices[corner]));
            }
        }
    }
    else
    {
        // One vertex per face corner (keeps faceVarying/uniform data exact).
        std::vector<uint32_t> cornerVertex(topology.indices.size(), UINT32_MAX);
        for (const Triangle& t : triangles)
        {
            for (const size_t corner : t.corners)
            {
                if (cornerVertex[corner] == UINT32_MAX)
                {
                    cornerVertex[corner] = static_cast<uint32_t>(out.positions.size());
                    emitVertex(static_cast<size_t>(t.face), corner, static_cast<size_t>(topology.indices[corner]));
                }
                triangleIndices.push_back(cornerVertex[corner]);
            }
        }
    }
    Require(out.positions.size() < UINT32_MAX, PV3D_E_BUDGET, "Mesh '" + prim.GetPath().GetString() + "' has too many vertices.");

    // Parts: materialBind GeomSubsets (by control face), then the remainder with the mesh's material.
    std::vector<int> triangleSubset(triangles.size(), -1);
    std::vector<UsdGeomSubset> subsets;
    if (mesh)
    {
        subsets = UsdShadeMaterialBindingAPI(prim).GetMaterialBindSubsets();
        std::vector<int> baseFaceSubset;
        VtIntArray baseCounts;
        mesh.GetFaceVertexCountsAttr().Get(&baseCounts, time);
        baseFaceSubset.assign(baseCounts.size(), -1);
        for (size_t s = 0; s < subsets.size(); ++s)
        {
            TfToken elementType;
            subsets[s].GetElementTypeAttr().Get(&elementType);
            if (elementType != UsdGeomTokens->face)
            {
                continue;
            }
            VtIntArray faces;
            subsets[s].GetIndicesAttr().Get(&faces, time);
            for (const int f : faces)
            {
                if (f >= 0 && static_cast<size_t>(f) < baseFaceSubset.size() && baseFaceSubset[static_cast<size_t>(f)] < 0)
                {
                    baseFaceSubset[static_cast<size_t>(f)] = static_cast<int>(s);
                }
            }
        }
        for (size_t t = 0; t < triangles.size(); ++t)
        {
            const int base = topology.baseFace[static_cast<size_t>(triangles[t].face)];
            if (base >= 0 && static_cast<size_t>(base) < baseFaceSubset.size())
            {
                triangleSubset[t] = baseFaceSubset[static_cast<size_t>(base)];
            }
        }
    }
    out.indices.reserve(triangleIndices.size());
    const auto emitPart = [&](int subset, int32_t material, const std::string& subsetPath) {
        MeshData::Part part;
        part.start = static_cast<uint32_t>(out.indices.size());
        for (size_t t = 0; t < triangles.size(); ++t)
        {
            if (triangleSubset[t] == subset)
            {
                out.indices.insert(out.indices.end(), triangleIndices.begin() + static_cast<std::ptrdiff_t>(t * 3),
                                   triangleIndices.begin() + static_cast<std::ptrdiff_t>(t * 3 + 3));
            }
        }
        part.count = static_cast<uint32_t>(out.indices.size()) - part.start;
        part.material = material;
        part.subsetPath = subsetPath;
        if (part.count > 0)
        {
            out.parts.push_back(part);
        }
    };
    for (size_t s = 0; s < subsets.size(); ++s)
    {
        const UsdShadeMaterial subsetMaterial = UsdShadeMaterialBindingAPI(subsets[s].GetPrim()).ComputeBoundMaterial();
        emitPart(static_cast<int>(s), subsetMaterial ? MaterialIndexFor(state, subsetMaterial) : meshMaterial, subsets[s].GetPath().GetString());
    }
    emitPart(-1, meshMaterial, std::string());

    out.primPath = prim.GetPath().GetString();
    out.transformPath = out.primPath;
    out.bounds = GfRange3f();
    for (const GfVec3f& p : out.positions)
    {
        out.bounds.UnionWith(p);
    }
    return !out.indices.empty();
}

} // namespace pv3d
