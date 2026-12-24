// OpenVDB support: .vdb files as synthetic UsdVol stages, UsdVolVolume authoring from a .vdb, the default volume
// material, dense (box-filtered, budgeted) sampling of density/emission grids, and dense grid writing for fixtures.
#include "extract.h"

#include <pxr/base/tf/stringUtils.h>
#include <pxr/usd/ar/asset.h>
#include <pxr/usd/ar/packageUtils.h>
#include <pxr/usd/ar/resolver.h>
#include <pxr/usd/sdf/types.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdGeom/scope.h>
#include <pxr/usd/usdGeom/tokens.h>
#include <pxr/usd/usdShade/material.h>
#include <pxr/usd/usdShade/materialBindingAPI.h>
#include <pxr/usd/usdVol/openVDBAsset.h>
#include <pxr/usd/usdVol/volume.h>

#include <openvdb/io/File.h>
#include <openvdb/io/Stream.h>
#include <openvdb/openvdb.h>

#include <windows.h>

#include <fstream>
#include <sstream>

namespace pv3d
{
namespace
{
using GridPtrs = std::vector<openvdb::GridBase::Ptr>;

/// The grids of the most recently loaded .vdb file (synthetic stage creation and the following extractions read the
/// same file several times).
struct VdbCache
{
    std::mutex mutex;
    std::string key;
    std::shared_ptr<const GridPtrs> grids;
};

VdbCache& Cache()
{
    static auto* cache = new VdbCache();
    return *cache;
}

bool IsAscii(const std::string& text)
{
    return std::all_of(text.begin(), text.end(), [](char c) { return static_cast<unsigned char>(c) < 0x80; });
}

std::string CacheKey(const std::string& path)
{
    if (ArIsPackageRelativePath(path))
    {
        return path;
    }
    std::error_code ec;
    const std::filesystem::path native = PathFromUtf8(path);
    const auto size = std::filesystem::file_size(native, ec);
    const auto time = std::filesystem::last_write_time(native, ec);
    return path + "|" + std::to_string(size) + "|" + std::to_string(time.time_since_epoch().count());
}

/// Loads every grid of a .vdb file (a plain path or a package member such as "a.usdz[v.vdb]") after the asset guard.
std::shared_ptr<const GridPtrs> LoadGrids(const std::string& path)
{
    Require(IsAssetPathAllowed(path), PV3D_E_ACCESS_DENIED, "The volume file '" + path + "' is not allowed by the asset policy.");
    const std::string key = CacheKey(path);
    VdbCache& cache = Cache();
    {
        std::lock_guard lock(cache.mutex);
        if (cache.grids && cache.key == key)
        {
            return cache.grids;
        }
    }
    auto grids = std::make_shared<GridPtrs>();
    try
    {
        if (ArIsPackageRelativePath(path))
        {
            const std::shared_ptr<ArAsset> asset = ArGetResolver().OpenAsset(ArResolvedPath(path));
            Require(asset != nullptr, PV3D_E_NOT_FOUND, "Cannot open the volume asset '" + path + "'.");
            const std::shared_ptr<const char> buffer = asset->GetBuffer();
            Require(buffer != nullptr, PV3D_E_IO, "Cannot read the volume asset '" + path + "'.");
            std::istringstream stream(std::string(buffer.get(), asset->GetSize()), std::ios::binary);
            openvdb::io::Stream vdb(stream);
            *grids = *vdb.getGrids();
        }
        else
        {
            Require(!CrossesRemoteLink(path), PV3D_E_ACCESS_DENIED, "The volume file '" + path + "' is a link to a location the asset policy refuses.");
            std::ifstream stream(PathFromUtf8(path), std::ios::binary);
            Require(stream.good(), PV3D_E_NOT_FOUND, "Cannot open the volume file '" + path + "'.");
            openvdb::io::Stream vdb(stream);
            const openvdb::GridPtrVecPtr read = vdb.getGrids();
            Require(read != nullptr, PV3D_E_IO, "'" + path + "' is not a valid OpenVDB file.");
            *grids = *read;
        }
    }
    catch (const openvdb::Exception& ex)
    {
        Fail(PV3D_E_IO, "Cannot read the OpenVDB file '" + path + "': " + ex.what());
    }
    std::lock_guard lock(cache.mutex);
    cache.key = key;
    cache.grids = grids;
    return grids;
}

openvdb::GridBase::Ptr FindGrid(const GridPtrs& grids, const std::string& name)
{
    for (const openvdb::GridBase::Ptr& grid : grids)
    {
        if (grid && (name.empty() || grid->getName() == name))
        {
            return grid;
        }
    }
    return nullptr;
}

TfToken DataTypeToken(const openvdb::GridBase& grid)
{
    const std::string type = grid.valueType();
    if (type == "float")
    {
        return TfToken("float");
    }
    if (type == "double")
    {
        return TfToken("double");
    }
    if (type == "vec3s")
    {
        return TfToken("float3");
    }
    if (type == "vec3d")
    {
        return TfToken("double3");
    }
    if (type == "int32")
    {
        return TfToken("int");
    }
    if (type == "int64")
    {
        return TfToken("int64");
    }
    if (type == "bool")
    {
        return TfToken("bool");
    }
    if (type == "half")
    {
        return TfToken("half");
    }
    return TfToken(type);
}

TfToken ClassToken(const openvdb::GridBase& grid)
{
    switch (grid.getGridClass())
    {
    case openvdb::GRID_LEVEL_SET: return TfToken("GRID_LEVEL_SET");
    case openvdb::GRID_FOG_VOLUME: return TfToken("GRID_FOG_VOLUME");
    case openvdb::GRID_STAGGERED: return TfToken("GRID_STAGGERED");
    default: return TfToken("GRID_UNKNOWN");
    }
}

GfMatrix4d IndexToWorld(const openvdb::GridBase& grid)
{
    const openvdb::math::Transform& transform = grid.transform();
    Require(transform.isLinear(), PV3D_E_UNSUPPORTED, "The grid '" + grid.getName() + "' uses a non-linear (frustum) transform.");
    const openvdb::math::Mat4d m = transform.baseMap()->getAffineMap()->getMat4();
    GfMatrix4d result;
    for (int r = 0; r < 4; ++r)
    {
        for (int c = 0; c < 4; ++c)
        {
            result[r][c] = m(r, c);
        }
    }
    return result;
}

/// World-space bounds of a grid's active voxels (empty range when the grid has none).
GfRange3d WorldBounds(const openvdb::GridBase& grid)
{
    GfRange3d range;
    const openvdb::CoordBBox box = grid.evalActiveVoxelBoundingBox();
    if (box.empty() || !grid.transform().isLinear())
    {
        return range;
    }
    const GfMatrix4d indexToWorld = IndexToWorld(grid);
    for (int corner = 0; corner < 8; ++corner)
    {
        const GfVec3d p((corner & 1) ? box.max().x() + 0.5 : box.min().x() - 0.5, (corner & 2) ? box.max().y() + 0.5 : box.min().y() - 0.5,
                        (corner & 4) ? box.max().z() + 0.5 : box.min().z() - 0.5);
        range.UnionWith(indexToWorld.Transform(p));
    }
    return range;
}

bool IsScalarType(const std::string& type)
{
    return type == "float" || type == "double" || type == "int32" || type == "int64" || type == "bool";
}

/// Adds value * overlap into the dense bins covered by the source index box [lo, hi] (inclusive).
void AddBox(std::vector<double>& sums, const int dims[3], int factor, const openvdb::Coord& origin, const openvdb::CoordBBox& box, double value)
{
    if (value == 0.0)
    {
        return;
    }
    // 64-bit: active voxels may lie anywhere in the int32 index space.
    int64_t lo[3];
    int64_t hi[3];
    int binLo[3];
    int binHi[3];
    for (int a = 0; a < 3; ++a)
    {
        const int64_t covered = static_cast<int64_t>(dims[a]) * factor;
        lo[a] = static_cast<int64_t>(box.min()[a]) - origin[a];
        hi[a] = static_cast<int64_t>(box.max()[a]) - origin[a];
        if (hi[a] < 0 || lo[a] >= covered)
        {
            return;
        }
        lo[a] = std::max<int64_t>(lo[a], 0);
        hi[a] = std::min<int64_t>(hi[a], covered - 1);
        binLo[a] = static_cast<int>(lo[a] / factor);
        binHi[a] = static_cast<int>(hi[a] / factor);
    }
    for (int z = binLo[2]; z <= binHi[2]; ++z)
    {
        const int64_t startZ = static_cast<int64_t>(z) * factor;
        const int64_t oz = std::min<int64_t>(hi[2], startZ + factor - 1) - std::max<int64_t>(lo[2], startZ) + 1;
        for (int y = binLo[1]; y <= binHi[1]; ++y)
        {
            const int64_t startY = static_cast<int64_t>(y) * factor;
            const int64_t oy = std::min<int64_t>(hi[1], startY + factor - 1) - std::max<int64_t>(lo[1], startY) + 1;
            for (int x = binLo[0]; x <= binHi[0]; ++x)
            {
                const int64_t startX = static_cast<int64_t>(x) * factor;
                const int64_t ox = std::min<int64_t>(hi[0], startX + factor - 1) - std::max<int64_t>(lo[0], startX) + 1;
                sums[static_cast<size_t>(x) + static_cast<size_t>(dims[0]) * (static_cast<size_t>(y) + static_cast<size_t>(dims[1]) * z)] +=
                    value * static_cast<double>(ox) * static_cast<double>(oy) * static_cast<double>(oz);
            }
        }
    }
}

template <typename GridT, typename Convert>
void AccumulateGrid(const GridT& grid, const Convert& convert, std::vector<double>& sums, const int dims[3], int factor, const openvdb::Coord& origin)
{
    for (auto it = grid.cbeginValueOn(); it; ++it)
    {
        openvdb::CoordBBox box;
        it.getBoundingBox(box);
        AddBox(sums, dims, factor, origin, box, convert(*it));
    }
}

/// Accumulates any supported scalar or vector grid (vectors contribute their Rec.709 luminance).
bool Accumulate(const openvdb::GridBase& base, std::vector<double>& sums, const int dims[3], int factor, const openvdb::Coord& origin)
{
    if (const auto* g = dynamic_cast<const openvdb::FloatGrid*>(&base))
    {
        AccumulateGrid(*g, [](float v) { return static_cast<double>(v); }, sums, dims, factor, origin);
    }
    else if (const auto* d = dynamic_cast<const openvdb::DoubleGrid*>(&base))
    {
        AccumulateGrid(*d, [](double v) { return v; }, sums, dims, factor, origin);
    }
    else if (const auto* i32 = dynamic_cast<const openvdb::Int32Grid*>(&base))
    {
        AccumulateGrid(*i32, [](int32_t v) { return static_cast<double>(v); }, sums, dims, factor, origin);
    }
    else if (const auto* i64 = dynamic_cast<const openvdb::Int64Grid*>(&base))
    {
        AccumulateGrid(*i64, [](int64_t v) { return static_cast<double>(v); }, sums, dims, factor, origin);
    }
    else if (const auto* b = dynamic_cast<const openvdb::BoolGrid*>(&base))
    {
        AccumulateGrid(*b, [](bool v) { return v ? 1.0 : 0.0; }, sums, dims, factor, origin);
    }
    else if (const auto* v3s = dynamic_cast<const openvdb::Vec3SGrid*>(&base))
    {
        AccumulateGrid(*v3s, [](const openvdb::Vec3s& v) { return 0.2126 * v.x() + 0.7152 * v.y() + 0.0722 * v.z(); }, sums, dims, factor, origin);
    }
    else if (const auto* v3d = dynamic_cast<const openvdb::Vec3DGrid*>(&base))
    {
        AccumulateGrid(*v3d, [](const openvdb::Vec3d& v) { return 0.2126 * v.x() + 0.7152 * v.y() + 0.0722 * v.z(); }, sums, dims, factor, origin);
    }
    else
    {
        return false;
    }
    return true;
}

/// Chooses the density field: "density" first, then the first scalar field; emission: "emission", "emissive",
/// "heat", "temperature", "Cd" in that order.
void DefineFields(const UsdStageRefPtr& stage, const UsdVolVolume& volume, const std::string& authoredPath, const GridPtrs& grids, GfRange3d& bounds)
{
    std::set<std::string> used;
    for (const openvdb::GridBase::Ptr& grid : grids)
    {
        if (!grid)
        {
            continue;
        }
        std::string name = TfMakeValidIdentifier(grid->getName().empty() ? std::string("grid") : grid->getName());
        for (int n = 2; used.count(name) != 0 || stage->GetPrimAtPath(volume.GetPath().AppendChild(TfToken(name))); ++n)
        {
            name = TfMakeValidIdentifier(grid->getName()) + "_" + std::to_string(n);
        }
        used.insert(name);
        const SdfPath fieldPath = volume.GetPath().AppendChild(TfToken(name));
        const UsdVolOpenVDBAsset field = UsdVolOpenVDBAsset::Define(stage, fieldPath);
        Require(static_cast<bool>(field), PV3D_E_INTERNAL, "Cannot define the field '" + fieldPath.GetString() + "'.");
        field.CreateFilePathAttr().Set(SdfAssetPath(authoredPath));
        field.CreateFieldNameAttr().Set(TfToken(grid->getName()));
        field.CreateFieldDataTypeAttr().Set(DataTypeToken(*grid));
        field.CreateFieldClassAttr().Set(ClassToken(*grid));
        volume.CreateFieldRelationship(TfToken(name), fieldPath);
        bounds.UnionWith(WorldBounds(*grid));
    }
}

void AuthorVolume(const UsdStageRefPtr& stage, const SdfPath& primPath, const std::string& readPath, const std::string& authoredPath, std::vector<std::string>* warnings)
{
    const std::shared_ptr<const GridPtrs> grids = LoadGrids(readPath);
    Require(!grids->empty(), PV3D_E_IO, "The OpenVDB file '" + readPath + "' has no grids.");
    EnsureXformAncestors(stage, primPath);
    const UsdVolVolume volume = UsdVolVolume::Define(stage, primPath);
    Require(static_cast<bool>(volume), PV3D_E_INTERNAL, "Cannot define a volume at '" + primPath.GetString() + "'.");
    GfRange3d bounds;
    DefineFields(stage, volume, authoredPath, *grids, bounds);
    if (!bounds.IsEmpty())
    {
        VtVec3fArray extent = {GfVec3f(bounds.GetMin()), GfVec3f(bounds.GetMax())};
        volume.CreateExtentAttr().Set(extent);
    }
    else if (warnings != nullptr)
    {
        warnings->push_back("The OpenVDB file has no active voxels.");
    }
    if (warnings != nullptr)
    {
        for (const openvdb::GridBase::Ptr& grid : *grids)
        {
            if (grid && !grid->transform().isLinear())
            {
                warnings->push_back("The grid '" + grid->getName() + "' uses a frustum transform and cannot be sampled.");
            }
        }
    }
    const SdfPath looks = primPath.AppendChild(TfToken("Looks"));
    UsdGeomScope::Define(stage, looks);
    const SdfPath materialPath = looks.AppendChild(TfToken("VolumeMaterial"));
    DefineDefaultVolumeMaterial(stage, materialPath);
    UsdShadeMaterialBindingAPI::Apply(volume.GetPrim()).Bind(UsdShadeMaterial(stage->GetPrimAtPath(materialPath)));
}

std::string ForwardSlashes(std::string path)
{
    std::replace(path.begin(), path.end(), '\\', '/');
    return path;
}
} // namespace

void DefineDefaultVolumeMaterial(const UsdStageRefPtr& stage, const SdfPath& materialPath)
{
    const UsdShadeMaterial material = UsdShadeMaterial::Define(stage, materialPath);
    Require(static_cast<bool>(material), PV3D_E_INTERNAL, "Cannot define the volume material '" + materialPath.GetString() + "'.");
    // Engine convention (read back by the extraction): interface inputs on the Material prim.
    material.CreateInput(TfToken("densityScale"), SdfValueTypeNames->Float).Set(1.0f);
    material.CreateInput(TfToken("albedo"), SdfValueTypeNames->Color3f).Set(GfVec3f(0.8f));
    material.CreateInput(TfToken("emission"), SdfValueTypeNames->Color3f).Set(GfVec3f(0.0f));
}

UsdStageRefPtr CreateVdbStage(const std::string& vdbPath, std::vector<std::string>& warnings)
{
    const UsdStageRefPtr stage = UsdStage::CreateInMemory("PreviewCloneVdb.usda");
    Require(static_cast<bool>(stage), PV3D_E_INTERNAL, "UsdStage::CreateInMemory failed.");
    // OpenVDB scenes are y-up and usually authored in metres (Houdini).
    UsdGeomSetStageUpAxis(stage, UsdGeomTokens->y);
    UsdGeomSetStageMetersPerUnit(stage, 1.0);
    const std::string absolute = ForwardSlashes(PathToUtf8(std::filesystem::absolute(PathFromUtf8(vdbPath))));
    const SdfPath root("/Volume");
    AuthorVolume(stage, root, absolute, absolute, &warnings);
    stage->SetDefaultPrim(stage->GetPrimAtPath(root));
    return stage;
}

void AuthorVolumeFromVdb(const UsdStageRefPtr& stage, const SdfPath& primPath, const std::string& vdbPath, const std::string& authoredPath)
{
    AuthorVolume(stage, primPath, vdbPath, authoredPath, nullptr);
}

VolumeSample SampleVolume(const VolumeData& volume, uint64_t maxVoxels, float* density, uint64_t densityCapacity, float* emission, uint64_t emissionCapacity)
{
    VolumeSample sample;
    if (volume.densityFile.empty())
    {
        return sample;
    }
    const std::shared_ptr<const GridPtrs> grids = LoadGrids(volume.densityFile);
    const openvdb::GridBase::Ptr densityGrid = FindGrid(*grids, volume.densityGrid);
    Require(densityGrid != nullptr, PV3D_E_NOT_FOUND, "The grid '" + volume.densityGrid + "' is not in '" + volume.densityFile + "'.");
    Require(IsScalarType(densityGrid->valueType()) || densityGrid->valueType() == "vec3s" || densityGrid->valueType() == "vec3d", PV3D_E_UNSUPPORTED,
            "The grid '" + densityGrid->getName() + "' has the unsupported value type '" + densityGrid->valueType() + "'.");
    const openvdb::CoordBBox box = densityGrid->evalActiveVoxelBoundingBox();
    if (box.empty())
    {
        return sample;
    }
    openvdb::GridBase::Ptr emissionGrid;
    if (!volume.emissionGrid.empty())
    {
        const std::shared_ptr<const GridPtrs> emissionGrids = volume.emissionFile == volume.densityFile ? grids : LoadGrids(volume.emissionFile);
        emissionGrid = FindGrid(*emissionGrids, volume.emissionGrid);
        if (emissionGrid && (!emissionGrid->transform().isLinear() || emissionGrid->transform() != densityGrid->transform()))
        {
            emissionGrid.reset(); // emission must share the density grid's index space
        }
    }
    int64_t size[3];
    for (int a = 0; a < 3; ++a)
    {
        size[a] = static_cast<int64_t>(box.max()[a]) - box.min()[a] + 1; // CoordBBox::dim() is 32-bit and may overflow
        Require(size[a] <= PV3D_MAX_VOLUME_EXTENT, PV3D_E_BUDGET,
                "The grid '" + densityGrid->getName() + "' spans " + std::to_string(size[a]) + " voxels along one axis (limit " +
                    std::to_string(PV3D_MAX_VOLUME_EXTENT) + ").");
        sample.sourceDims[a] = static_cast<int>(size[a]);
    }
    const uint64_t budget = maxVoxels == 0 ? PV3D_MAX_VOLUME_VOXELS : std::min<uint64_t>(maxVoxels, PV3D_MAX_VOLUME_VOXELS);
    const uint64_t bytesPerVoxel = emissionGrid ? 8u : 4u;
    int factor = 1;
    for (;; ++factor)
    {
        uint64_t count = 1;
        bool fits = true;
        for (int a = 0; a < 3; ++a)
        {
            const int dim = static_cast<int>((size[a] + factor - 1) / factor);
            sample.dims[a] = dim;
            fits &= dim <= 512;
            count *= static_cast<uint64_t>(dim);
        }
        if (fits && count <= budget && count * bytesPerVoxel <= PV3D_MAX_VOLUME_BYTES)
        {
            break;
        }
        Require(factor < (1 << 20), PV3D_E_BUDGET, "The volume cannot be down-sampled to the voxel budget.");
    }
    sample.downsample = factor;
    sample.hasEmission = static_cast<bool>(emissionGrid);
    // Dense voxel u spans [u, u+1); it covers source voxels [min + u*f, min + u*f + f - 1], whose continuous index
    // extent starts at min + u*f - 0.5 (OpenVDB voxel centres are at integer coordinates).
    GfMatrix4d scale(1.0);
    scale.SetScale(static_cast<double>(factor));
    GfMatrix4d offset(1.0);
    offset.SetTranslate(GfVec3d(box.min().x() - 0.5, box.min().y() - 0.5, box.min().z() - 0.5));
    sample.localFromIndex = scale * offset * IndexToWorld(*densityGrid) * volume.densityFieldToVolume;

    const uint64_t voxels = static_cast<uint64_t>(sample.dims[0]) * sample.dims[1] * sample.dims[2];
    if (density == nullptr)
    {
        return sample;
    }
    Require(densityCapacity >= voxels, PV3D_E_BUFFER_TOO_SMALL, "The density buffer is too small.");
    Require(emission == nullptr || !sample.hasEmission || emissionCapacity >= voxels, PV3D_E_BUFFER_TOO_SMALL, "The emission buffer is too small.");
    const double norm = 1.0 / (static_cast<double>(factor) * factor * factor);
    std::vector<double> sums(voxels, 0.0);
    Accumulate(*densityGrid, sums, sample.dims, factor, box.min());
    for (uint64_t i = 0; i < voxels; ++i)
    {
        density[i] = static_cast<float>(sums[i] * norm);
    }
    if (emission != nullptr)
    {
        if (sample.hasEmission)
        {
            std::fill(sums.begin(), sums.end(), 0.0);
            if (!Accumulate(*emissionGrid, sums, sample.dims, factor, box.min()))
            {
                std::fill(sums.begin(), sums.end(), 0.0);
            }
            for (uint64_t i = 0; i < voxels; ++i)
            {
                emission[i] = static_cast<float>(sums[i] * norm);
            }
        }
        else
        {
            std::fill(emission, emission + std::min<uint64_t>(emissionCapacity, voxels), 0.0f);
        }
    }
    return sample;
}

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_author_volume_from_vdb(pv3d_stage stage, const char* primPathUtf8, const char* vdbPathUtf8) noexcept
{
    return Guarded("pv3d_author_volume_from_vdb", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const SdfPath path = ParsePrimPath(primPathUtf8);
        const std::string vdbPath = ArgString(vdbPathUtf8, "vdbPath");
        // Relative paths are anchored to the root layer when it is a file; the authored value keeps the caller's text.
        std::string readPath = vdbPath;
        const std::filesystem::path native = PathFromUtf8(vdbPath);
        if (native.is_relative() && !state->stage->GetRootLayer()->IsAnonymous())
        {
            readPath = PathToUtf8(PathFromUtf8(state->stage->GetRootLayer()->GetRealPath()).parent_path() / native);
        }
        AuthorVolumeFromVdb(state->stage, path, readPath, ForwardSlashes(vdbPath));
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_vdb_write_dense(const char* vdbPathUtf8, const char* gridName, const int32_t dims[3], const float* density, double voxelSize, const double origin[3]) noexcept
{
    return Guarded("pv3d_vdb_write_dense", [&] {
        RequireInitialized();
        const std::string path = ArgString(vdbPathUtf8, "vdbPath");
        RequireArg(dims, "dims");
        RequireArg(density, "density");
        RequireArg(origin, "origin");
        Require(dims[0] > 0 && dims[1] > 0 && dims[2] > 0 && dims[0] <= 4096 && dims[1] <= 4096 && dims[2] <= 4096, PV3D_E_INVALID_ARGUMENT,
                "dims must be within 1..4096.");
        Require(static_cast<uint64_t>(dims[0]) * dims[1] * dims[2] <= 1024ull * 1024 * 1024, PV3D_E_BUDGET, "The grid is too large.");
        Require(std::isfinite(voxelSize) && voxelSize > 0, PV3D_E_INVALID_ARGUMENT, "voxelSize must be positive.");
        Require(std::isfinite(origin[0]) && std::isfinite(origin[1]) && std::isfinite(origin[2]), PV3D_E_INVALID_ARGUMENT, "origin must be finite.");
        const std::string name = gridName != nullptr && *gridName != '\0' ? std::string(gridName) : std::string("density");

        openvdb::FloatGrid::Ptr grid = openvdb::FloatGrid::create(0.0f);
        grid->setName(name);
        grid->setGridClass(openvdb::GRID_FOG_VOLUME);
        openvdb::math::Transform::Ptr transform = openvdb::math::Transform::createLinearTransform(voxelSize);
        transform->postTranslate(openvdb::Vec3d(origin[0], origin[1], origin[2]));
        grid->setTransform(transform);
        openvdb::FloatGrid::Accessor accessor = grid->getAccessor();
        for (int z = 0; z < dims[2]; ++z)
        {
            for (int y = 0; y < dims[1]; ++y)
            {
                for (int x = 0; x < dims[0]; ++x)
                {
                    const float value = density[static_cast<size_t>(x) + static_cast<size_t>(dims[0]) * (static_cast<size_t>(y) + static_cast<size_t>(dims[1]) * z)];
                    Require(std::isfinite(value), PV3D_E_INVALID_ARGUMENT, "density contains a non-finite value.");
                    if (value > 0.0f)
                    {
                        accessor.setValue(openvdb::Coord(x, y, z), value);
                    }
                }
            }
        }
        openvdb::GridPtrVec grids{grid};
        try
        {
            if (IsAscii(path))
            {
                openvdb::io::File file(path);
                file.write(grids);
                file.close();
            }
            else
            {
                std::ofstream stream(PathFromUtf8(path), std::ios::binary | std::ios::trunc);
                Require(stream.good(), PV3D_E_IO, "Cannot create '" + path + "'.");
                openvdb::io::Stream(stream).write(grids);
                Require(stream.good(), PV3D_E_IO, "Cannot write '" + path + "'.");
            }
        }
        catch (const openvdb::Exception& ex)
        {
            Fail(PV3D_E_IO, "Cannot write the OpenVDB file '" + path + "': " + ex.what());
        }
        std::lock_guard lock(Cache().mutex);
        Cache().grids.reset();
        Cache().key.clear();
    });
}

} // extern "C"
