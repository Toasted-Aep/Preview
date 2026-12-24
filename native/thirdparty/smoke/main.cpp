// Acceptance smoke test for the native third-party stack (docs/M4-DESIGN.md section 2).
//
// Links the installed monolithic OpenUSD library (usd_ms) and OpenVDB, then:
//   1. writes and opens a generated USDA root layer;
//   2. checks that a reference and a variant selection compose;
//   3. writes USDC (layer export and flattened stage export) and USDZ, and reads them back;
//   4. writes OpenVDB grids (zip and blosc compression) and reads them back;
//   5. registers the staged "<exe folder>/usd/" resource tree explicitly (as pv3d_init does) and checks that the
//      plug-in registry sees the Storm / HgiGL / OpenVDB imaging plug-ins;
//   6. prints OK as the last line (exit code 0), or FAIL: <reason> (exit code 1).
//
// Usage: pv3d_thirdparty_smoke <empty-working-folder>

#include <pxr/pxr.h>
#include <pxr/base/arch/systemInfo.h>
#include <pxr/base/plug/plugin.h>
#include <pxr/base/plug/registry.h>
#include <pxr/base/tf/type.h>
#include <pxr/usd/sdf/assetPath.h>
#include <pxr/usd/sdf/fileFormat.h>
#include <pxr/usd/sdf/layer.h>
#include <pxr/usd/usd/prim.h>
#include <pxr/usd/usd/stage.h>
#include <pxr/usd/usd/variantSets.h>
#include <pxr/usd/usdGeom/sphere.h>
#include <pxr/usd/usdUtils/usdzPackage.h>

#include <openvdb/openvdb.h>
#include <openvdb/io/File.h>

#include <cmath>
#include <exception>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <stdexcept>
#include <string>
#include <vector>

PXR_NAMESPACE_USING_DIRECTIVE

namespace
{
namespace fs = std::filesystem;

void Require(bool condition, const std::string& what)
{
    if (!condition)
    {
        throw std::runtime_error(what);
    }
}

void WriteText(const fs::path& path, const char* text)
{
    std::ofstream stream(path, std::ios::binary | std::ios::trunc);
    stream << text;
    Require(stream.good(), "cannot write " + path.string());
}

// Base asset with a variant set "shape" (cube | sphere); the root layer references it and selects "sphere".
constexpr const char* kBaseLayer = R"(#usda 1.0
(
    defaultPrim = "Model"
)

def Xform "Model" (
    variants = {
        string shape = "cube"
    }
    prepend variantSets = "shape"
)
{
    variantSet "shape" = {
        "cube" {
            def Cube "Geom"
            {
                double size = 2
            }
        }
        "sphere" {
            def Sphere "Geom"
            {
                double radius = 1.5
            }
        }
    }
}
)";

constexpr const char* kRootLayer = R"(#usda 1.0
(
    defaultPrim = "World"
    upAxis = "Y"
    metersPerUnit = 1
)

def Xform "World"
{
    def "Ref" (
        prepend references = @./base.usda@
        variants = {
            string shape = "sphere"
        }
    )
    {
    }
}
)";

// Verifies the composed result: /World/Ref comes from the reference, the "sphere" variant is selected.
void CheckComposed(const UsdStageRefPtr& stage, const std::string& label, bool expectVariantSet)
{
    Require(stage, label + ": stage did not open");
    const UsdPrim ref = stage->GetPrimAtPath(SdfPath("/World/Ref"));
    Require(ref.IsValid(), label + ": /World/Ref missing");
    if (expectVariantSet)
    {
        Require(ref.HasVariantSets(), label + ": variant set missing");
        Require(ref.GetVariantSet("shape").GetVariantSelection() == "sphere", label + ": variant selection is not 'sphere'");
    }
    const UsdGeomSphere sphere(stage->GetPrimAtPath(SdfPath("/World/Ref/Geom")));
    Require(static_cast<bool>(sphere), label + ": /World/Ref/Geom is not a Sphere (reference or variant not composed)");
    double radius = 0.0;
    Require(sphere.GetRadiusAttr().Get(&radius) && std::abs(radius - 1.5) < 1e-9, label + ": radius is not 1.5");
    std::cout << "  " << label << ": reference + variant composed (radius " << radius << ")\n";
}

void UsdChecks(const fs::path& work)
{
    const fs::path base = work / "base.usda";
    const fs::path root = work / "root.usda";
    WriteText(base, kBaseLayer);
    WriteText(root, kRootLayer);

    const UsdStageRefPtr stage = UsdStage::Open(root.string());
    CheckComposed(stage, "usda", true);

    // USDC: the root layer exported as a binary crate keeps its arcs; the flattened stage export bakes them.
    const fs::path rootUsdc = work / "root.usdc";
    Require(stage->GetRootLayer()->Export(rootUsdc.string()), "layer export to USDC failed");
    CheckComposed(UsdStage::Open(rootUsdc.string()), "usdc (layer)", true);
    const fs::path flatUsdc = work / "flat.usdc";
    Require(stage->Export(flatUsdc.string()), "flattened export to USDC failed");
    const SdfLayerRefPtr flatLayer = SdfLayer::FindOrOpen(flatUsdc.string());
    Require(flatLayer && flatLayer->GetFileFormat()->GetFormatId() == TfToken("usdc"), "flat.usdc is not a crate file");
    CheckComposed(UsdStage::Open(flatUsdc.string()), "usdc (flattened)", false);

    // USDZ: packages the root layer and its referenced dependency.
    const fs::path usdz = work / "packaged.usdz";
    Require(UsdUtilsCreateNewUsdzPackage(SdfAssetPath(root.string()), usdz.string()), "USDZ packaging failed");
    Require(fs::exists(usdz) && fs::file_size(usdz) > 0, "USDZ file missing");
    CheckComposed(UsdStage::Open(usdz.string()), "usdz", true);
}

template <typename CompressionFlags>
void VdbRoundTrip(const fs::path& path, CompressionFlags compression, const std::string& label)
{
    openvdb::FloatGrid::Ptr grid = openvdb::FloatGrid::create(0.0f);
    grid->setName("density");
    grid->setGridClass(openvdb::GRID_FOG_VOLUME);
    grid->setTransform(openvdb::math::Transform::createLinearTransform(0.25));
    openvdb::FloatGrid::Accessor accessor = grid->getAccessor();
    for (int x = 0; x < 16; ++x)
    {
        for (int y = 0; y < 16; ++y)
        {
            for (int z = 0; z < 16; ++z)
            {
                accessor.setValue(openvdb::Coord(x, y, z), static_cast<float>(x + y + z) / 45.0f);
            }
        }
    }
    const openvdb::Index64 expectedActive = grid->activeVoxelCount();
    {
        openvdb::io::File file(path.string());
        file.setCompression(compression);
        openvdb::GridPtrVec grids{grid};
        file.write(grids);
        file.close();
    }
    openvdb::io::File file(path.string());
    file.open();
    openvdb::FloatGrid::Ptr read = openvdb::gridPtrCast<openvdb::FloatGrid>(file.readGrid("density"));
    file.close();
    Require(read != nullptr, label + ": grid 'density' missing after read");
    Require(read->activeVoxelCount() == expectedActive, label + ": active voxel count differs");
    const float sample = read->getConstAccessor().getValue(openvdb::Coord(15, 15, 15));
    Require(std::abs(sample - 1.0f) < 1e-6f, label + ": voxel value differs");
    Require(std::abs(read->voxelSize()[0] - 0.25) < 1e-12, label + ": transform differs");
    std::cout << "  openvdb " << label << ": " << read->activeVoxelCount() << " active voxels round-tripped\n";
}

void VdbChecks(const fs::path& work)
{
    openvdb::initialize();
    VdbRoundTrip(work / "grid_zip.vdb", openvdb::io::COMPRESS_ZIP | openvdb::io::COMPRESS_ACTIVE_MASK, "zip");
    VdbRoundTrip(work / "grid_blosc.vdb", openvdb::io::COMPRESS_BLOSC | openvdb::io::COMPRESS_ACTIVE_MASK, "blosc");
    std::cout << "  openvdb library version " << openvdb::getLibraryVersionString() << "\n";
}

void PluginChecks()
{
    PlugRegistry& registry = PlugRegistry::GetInstance();
    const fs::path resources = fs::path(ArchGetExecutablePath()).parent_path() / "usd";
    Require(fs::exists(resources / "plugInfo.json"), "staged resource tree missing: " + resources.string());
    registry.RegisterPlugins(resources.generic_string() + "/");
    const std::vector<std::string> required = {"usdGeom", "usdShade", "usdVol", "usdSkel", "usdImaging", "usdImagingGL",
                                               "hdStorm", "hgiGL", "hioOpenVDB", "usdVolImaging"};
    for (const std::string& name : required)
    {
        const PlugPluginPtr plugin = registry.GetPluginWithName(name);
        Require(static_cast<bool>(plugin), "plug-in '" + name + "' is not registered");
    }
    Require(!PlugRegistry::FindTypeByName("HdStormRendererPlugin").IsUnknown(), "HdStormRendererPlugin type unknown");
    Require(!PlugRegistry::FindTypeByName("HgiGL").IsUnknown(), "HgiGL type unknown");
    std::cout << "  plug-ins: " << registry.GetAllPlugins().size() << " registered (Storm, HgiGL, hioOpenVDB present)\n";
}
} // namespace

int main(int argc, char** argv)
{
    try
    {
        Require(argc == 2, "usage: pv3d_thirdparty_smoke <empty-working-folder>");
        const fs::path work = fs::absolute(fs::path(argv[1]));
        fs::create_directories(work);
        std::cout << "OpenUSD " << PXR_MAJOR_VERSION << "." << PXR_MINOR_VERSION << "." << PXR_PATCH_VERSION << "\n";
        PluginChecks();
        UsdChecks(work);
        VdbChecks(work);
        std::cout << "OK" << std::endl;
        return 0;
    }
    catch (const std::exception& ex)
    {
        std::cout << "FAIL: " << ex.what() << std::endl;
        return 1;
    }
}
