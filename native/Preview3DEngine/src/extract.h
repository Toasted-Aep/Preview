// Extraction state behind pv3d_extraction handles: render-ready copies of meshes, materials, textures, cameras,
// lights, points/splats and volume descriptions at one time code.
#pragma once

#include "internal.h"

#include <pxr/base/gf/range3f.h>
#include <pxr/base/gf/vec2f.h>
#include <pxr/base/gf/vec3f.h>
#include <pxr/base/gf/vec4f.h>
#include <pxr/usd/usdGeom/mesh.h>
#include <pxr/usd/usdShade/material.h>

#include <set>

namespace pv3d
{
struct MeshData
{
    std::string primPath;
    std::string transformPath;
    std::vector<GfVec3f> positions;
    std::vector<GfVec3f> normals;
    std::vector<GfVec2f> uv0;
    std::vector<GfVec4f> tangents;
    std::vector<GfVec4f> colors;
    std::vector<uint32_t> indices;
    struct Part
    {
        uint32_t start = 0;
        uint32_t count = 0;
        int32_t material = -1;
        std::string subsetPath;
    };
    std::vector<Part> parts;
    std::vector<GfMatrix4f> instances; // empty = one instance at identity
    uint32_t flags = 0;
    uint32_t refineLevel = 0;
    GfRange3f bounds;
};

struct TextureData
{
    std::string key;          // shader prim path
    std::string assetPath;    // authored
    std::string resolvedPath; // resolved ("" when unresolved/refused)
    std::string uvSet = "st";
    pv3d_texture info{};
};

struct MaterialData
{
    std::string path;
    pv3d_material material{};
};

struct CameraData
{
    std::string path;
    pv3d_camera camera{};
};

struct LightData
{
    std::string path;
    pv3d_light light{};
};

struct PointsData
{
    std::string path;
    pv3d_points_info info{};
    std::vector<float> positions;
    std::vector<float> widths;
    std::vector<float> colors;
    std::vector<float> scales;
    std::vector<float> rotations;
    std::vector<float> opacities;
    std::vector<float> sh;
};

struct VolumeData
{
    std::string path;
    std::string densityFieldPath;
    std::string densityGrid;
    std::string densityFile;     // resolved file path (may be a package member)
    std::string emissionGrid;
    std::string emissionFile;
    GfMatrix4d densityFieldToVolume{1.0}; // field prim space -> volume prim space
    GfMatrix4d localToWorld{1.0};
    int32_t material = -1;
    bool timeVarying = false;
};

struct ExtractionState
{
    const StageState* owner = nullptr;
    std::thread::id thread;
    UsdTimeCode time;
    std::vector<MeshData> meshes;
    std::vector<MaterialData> materials;
    std::vector<TextureData> textures;
    std::vector<CameraData> cameras;
    std::vector<LightData> lights;
    std::vector<PointsData> points;
    std::vector<VolumeData> volumes;
    std::vector<std::string> warnings;
    std::set<std::string> timeVaryingTransforms;
    std::set<std::string> timeVaryingGeometry;
    std::map<std::string, int32_t> materialIndex; // by material path
    std::map<std::string, int32_t> textureIndex;  // by shader path
    uint64_t triangleCount = 0;
    uint64_t pointCount = 0;

    void Warn(const std::string& message)
    {
        if (warnings.size() < 200)
        {
            warnings.push_back(message);
        }
    }
};

/// Options of one extraction.
struct ExtractOptions
{
    int refineLevel = 0;
    uint32_t flags = 0;
};

// extract_mesh.cpp
/// Extracts a UsdGeomMesh (or an implicit gprim) into `out`. Returns false when the prim has no drawable geometry.
bool ExtractMesh(ExtractionState& state, const StageState& stage, const UsdPrim& prim, const ExtractOptions& options, MeshData& out);
/// Poses skinned meshes (UsdSkel) under the skel roots of the stage: returns posed points (mesh local space) by mesh path.
std::map<SdfPath, VtVec3fArray> ComputeSkinnedPoints(ExtractionState& state, const UsdStageRefPtr& stage, UsdTimeCode time);
/// Makes skinned points visible to ExtractMesh on the calling thread (NULL clears).
void SetSkinnedPointsForThread(const std::map<SdfPath, VtVec3fArray>* skinned);

// extract_shading.cpp
/// Returns the material index for a bound material (resolving it once), or -1.
int32_t MaterialIndexFor(ExtractionState& state, const UsdShadeMaterial& material);
/// Returns the texture index for a UsdUVTexture shader (resolving it once), or -1.
int32_t TextureIndexForAsset(ExtractionState& state, const std::string& key, const SdfAssetPath& asset);
/// Material for meshes with displayColor only (no binding): returns -1 (default material) and lets colors carry it.
void ExtractCamera(ExtractionState& state, const UsdPrim& prim, double metersPerUnit);
void ExtractLight(ExtractionState& state, const UsdPrim& prim);

// vdb.cpp
struct VolumeSample
{
    int dims[3] = {0, 0, 0};
    int sourceDims[3] = {0, 0, 0};
    int downsample = 1;
    GfMatrix4d localFromIndex{1.0};
    bool hasEmission = false;
};
/// Plans (and, when density is not NULL, performs) the dense sampling of a volume.
VolumeSample SampleVolume(const VolumeData& volume, uint64_t maxVoxels, float* density, uint64_t densityCapacity, float* emission, uint64_t emissionCapacity);

} // namespace pv3d
