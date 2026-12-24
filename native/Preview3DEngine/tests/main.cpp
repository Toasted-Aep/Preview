// pv3d_tests: native tests of Preview3DEngine.dll through its C ABI (one group per CTest test).
// Usage: pv3d_tests --group <name> --work <folder>
#include "fixtures.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <d3d12.h>
#include <dxgi1_6.h>
#include <windows.h>
#include <wrl/client.h>

using namespace pv3dtest;
using Microsoft::WRL::ComPtr;

namespace
{
const double kDefaultTime = std::nan("");

std::vector<std::string> Children(pv3d_stage stage, const std::string& path)
{
    return PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_prim_children(stage, path.c_str(), b, c, r, n); });
}

std::vector<std::string> PrimInfo(pv3d_stage stage, const std::string& path, pv3d_prim_info& info, double time = kDefaultTime)
{
    return TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_prim_get_info(stage, path.c_str(), time, &info, t, c, r); });
}

bool PrimExists(pv3d_stage stage, const std::string& path)
{
    pv3d_prim_info info{};
    uint32_t required = 0;
    return pv3d_prim_get_info(stage, path.c_str(), kDefaultTime, &info, nullptr, 0, &required) == PV3D_OK;
}

pv3d_xform GetXform(pv3d_stage stage, const std::string& path, uint32_t* flags = nullptr)
{
    pv3d_xform value{};
    uint32_t ignored = 0;
    CHECK_OK(pv3d_xform_get(stage, path.c_str(), kDefaultTime, &value, flags != nullptr ? flags : &ignored));
    return value;
}

pv3d_material_value GetChannel(pv3d_stage stage, const std::string& material, uint32_t channel, std::vector<std::string>* text = nullptr)
{
    pv3d_material_value value{};
    const std::vector<std::string> list =
        TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_material_get_channel(stage, material.c_str(), channel, &value, t, c, r); });
    if (text != nullptr)
    {
        *text = list;
    }
    return value;
}

std::string ExportText(pv3d_stage stage, const std::string& name, uint32_t flags = 0)
{
    const std::filesystem::path path = Work(name);
    CHECK_OK(pv3d_stage_export(stage, U8(path).c_str(), PV3D_FORMAT_USDA, flags));
    return ReadFile(path);
}

std::string Duplicate(pv3d_stage stage, const std::string& source, uint64_t* token)
{
    uint32_t required = 0;
    CHECK_OK(pv3d_prim_duplicate(stage, source.c_str(), nullptr, nullptr, 0, &required, token));
    std::vector<char> buffer(required);
    CHECK_OK(pv3d_prim_duplicate(stage, source.c_str(), nullptr, buffer.data(), required, &required, token));
    return std::string(buffer.data());
}

pv3d_camera DefaultCamera()
{
    pv3d_camera camera{};
    camera.projection = PV3D_PROJECTION_PERSPECTIVE;
    camera.kind = PV3D_CAMERA_STANDARD;
    camera.focal_length_mm = 50;
    camera.horizontal_aperture_mm = 36;
    camera.vertical_aperture_mm = 24;
    camera.clipping_near = 1;
    camera.clipping_far = 10000;
    camera.ipd_mm = 63;
    camera.resolution_width = 1920;
    camera.resolution_height = 1080;
    return camera;
}

std::array<float, 16> Translation(float x, float y, float z)
{
    return {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, z, 1};
}

std::vector<std::string> TextureText(pv3d_extraction extraction, uint32_t index, pv3d_texture& texture)
{
    return TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_texture(extraction, index, &texture, t, c, r); });
}
} // namespace

// =====================================================================================================================
// abi
// =====================================================================================================================

PV3D_TEST(abi, version_and_capabilities)
{
    CHECK(pv3d_abi_version() == PV3D_ABI_VERSION);
    const std::vector<std::string> version = TextList([](char* t, uint32_t c, uint32_t* r) { return pv3d_version(t, c, r); });
    CHECK(version.size() == 1);
    CHECK_MSG(version[0].find("OpenUSD 0.26.11") != std::string::npos && version[0].find("OpenVDB 14.0.0") != std::string::npos, version[0]);
    uint32_t caps = 0;
    CHECK_OK(pv3d_capabilities(&caps));
    CHECK((caps & (PV3D_CAP_USD | PV3D_CAP_OPENVDB | PV3D_CAP_ASSET_GUARD)) == (PV3D_CAP_USD | PV3D_CAP_OPENVDB | PV3D_CAP_ASSET_GUARD));
    CHECK_OK(pv3d_init(nullptr)); // idempotent
}

PV3D_TEST(abi, invalid_and_stale_handles_fail_cleanly)
{
    pv3d_stage_info info{};
    CHECK_STATUS(pv3d_stage_get_info(0, &info), PV3D_E_INVALID_HANDLE);
    CHECK(std::strlen(pv3d_last_error_utf8()) > 0);
    CHECK_STATUS(pv3d_stage_get_info(0x0100000100000007ull, &info), PV3D_E_INVALID_HANDLE);
    pv3d_stage stage = 0;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 0.01, &stage));
    CHECK(std::strlen(pv3d_last_error_utf8()) == 0); // success clears the last error
    pv3d_extraction extraction = 0;
    CHECK_OK(pv3d_extract_begin(stage, kDefaultTime, 0, 0, nullptr, 0, 0, &extraction, nullptr));
    CHECK_STATUS(pv3d_stage_get_info(static_cast<pv3d_stage>(extraction), &info), PV3D_E_INVALID_HANDLE); // wrong handle type
    CHECK_OK(pv3d_stage_close(stage));
    CHECK_STATUS(pv3d_stage_get_info(stage, &info), PV3D_E_INVALID_HANDLE);           // stale
    CHECK_STATUS(pv3d_extract_warnings(extraction, nullptr, 0, nullptr, nullptr), PV3D_E_INVALID_HANDLE); // released with its stage
    CHECK_OK(pv3d_stage_close(0));
    pv3d_stage reused = 0;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 0.01, &reused));
    CHECK(reused != stage); // same slot, new generation
    CHECK_STATUS(pv3d_stage_get_info(stage, &info), PV3D_E_INVALID_HANDLE);
    CHECK_OK(pv3d_stage_close(reused));
}

PV3D_TEST(abi, wrong_thread_is_refused)
{
    Stage stage;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 0.01, stage.Out()));
    pv3d_status status = PV3D_OK;
    std::thread other([&] {
        pv3d_stage_info info{};
        status = pv3d_stage_get_info(stage, &info);
    });
    other.join();
    CHECK(status == PV3D_E_WRONG_THREAD);
}

PV3D_TEST(abi, two_call_buffer_protocol)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    uint32_t required = 0;
    CHECK_OK(pv3d_stage_default_prim(stage, nullptr, 0, &required));
    CHECK(required == std::strlen("/World") + 1);
    char tooSmall[3] = {};
    CHECK_STATUS(pv3d_stage_default_prim(stage, tooSmall, sizeof(tooSmall), &required), PV3D_E_BUFFER_TOO_SMALL);
    CHECK(required == 7);
    std::vector<char> exact(required);
    CHECK_OK(pv3d_stage_default_prim(stage, exact.data(), required, &required));
    CHECK(std::string(exact.data()) == "/World");
    CHECK_STATUS(pv3d_stage_default_prim(stage, nullptr, 0, nullptr), PV3D_OK);
    pv3d_prim_info info{};
    CHECK_STATUS(pv3d_prim_get_info(stage, "World", kDefaultTime, &info, nullptr, 0, &required), PV3D_E_INVALID_ARGUMENT); // relative path
    CHECK_STATUS(pv3d_prim_get_info(stage, "/Nope", kDefaultTime, &info, nullptr, 0, &required), PV3D_E_NOT_FOUND);
}

PV3D_TEST(abi, bad_files_report_errors_without_crashing)
{
    Stage stage;
    CHECK_STATUS(pv3d_stage_open(U8(Work("missing.usda")).c_str(), PV3D_LOAD_ALL, stage.Out()), PV3D_E_NOT_FOUND);
    WriteFile(Work("model.obj"), "v 0 0 0\n");
    CHECK_STATUS(pv3d_stage_open(U8(Work("model.obj")).c_str(), PV3D_LOAD_ALL, stage.Out()), PV3D_E_UNSUPPORTED);
    WriteFile(Work("garbled.usda"), "#usda 1.0\ndef Xform \"A\" { double3 xformOp:translate = (1, 2\n");
    CHECK_STATUS(pv3d_stage_open(U8(Work("garbled.usda")).c_str(), PV3D_LOAD_ALL, stage.Out()), PV3D_E_IO);
    WriteFile(Work("noise.usdc"), std::string(4096, '\x5A'));
    CHECK_STATUS(pv3d_stage_open(U8(Work("noise.usdc")).c_str(), PV3D_LOAD_ALL, stage.Out()), PV3D_E_IO);
    // A truncated crate file.
    Stage scene;
    OpenStage(scene, WriteScene(Work("scene")));
    CHECK_OK(pv3d_stage_export(scene, U8(Work("full.usdc")).c_str(), PV3D_FORMAT_USDC, PV3D_EXPORT_FLATTEN));
    const std::string crate = ReadFile(Work("full.usdc"));
    CHECK(crate.rfind("PXR-USDC", 0) == 0);
    for (const size_t cut : {size_t{16}, crate.size() / 3, crate.size() - 40})
    {
        WriteFile(Work("truncated.usdc"), crate.substr(0, cut));
        const pv3d_status status = pv3d_stage_open(U8(Work("truncated.usdc")).c_str(), PV3D_LOAD_ALL, stage.Out());
        CHECK_MSG(status == PV3D_E_IO || status == PV3D_OK, StatusText(status));
        stage.Reset();
    }
    WriteFile(Work("empty.vdb"), "not a vdb");
    CHECK_STATUS(pv3d_stage_open(U8(Work("empty.vdb")).c_str(), PV3D_LOAD_ALL, stage.Out()), PV3D_E_IO);
}

// =====================================================================================================================
// open / compose / traverse
// =====================================================================================================================

PV3D_TEST(open, stage_info_reflects_metadata)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    pv3d_stage_info info{};
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK(info.up_axis == PV3D_UP_AXIS_Y);
    CHECK(info.source_format == PV3D_FORMAT_USDA);
    CHECK_NEAR(info.meters_per_unit, 0.01, 1e-12);
    CHECK_NEAR(info.end_time_code, 10, 0);
    CHECK_NEAR(info.time_codes_per_second, 24, 0);
    CHECK((info.flags & PV3D_STAGE_HAS_ANIMATION) != 0);
    CHECK((info.flags & (PV3D_STAGE_MULTILAYER | PV3D_STAGE_SYNTHETIC | PV3D_STAGE_DIRTY)) == 0);
    CHECK(info.root_prim_count == 1);
    int32_t multi = -1;
    CHECK_OK(pv3d_stage_is_multilayer(stage, &multi));
    CHECK(multi == 0);
    const std::vector<std::string> layers = PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_stage_layers(stage, b, c, r, n); });
    CHECK(layers.size() == 1 && layers[0].find("scene.usda") != std::string::npos);
}

PV3D_TEST(open, non_ascii_paths)
{
    const std::string folder = "unicode-\xC3\xBCn\xC3\xAF-\xE8\xB7\xAF\xE5\xBE\x84"; // "unicode-üñï-路径" in UTF-8
    Stage stage;
    OpenStage(stage, WriteScene(Work(folder)));
    Extraction extraction(stage);
    pv3d_texture texture{};
    const std::vector<std::string> text = TextureText(extraction, 0, texture);
    CHECK_MSG((texture.flags & PV3D_TEXTURE_RESOLVED) != 0 && text[2].find(folder) != std::string::npos, text[2]);
    CHECK_OK(pv3d_stage_export(stage, U8(Work(folder + "/copy.usdz")).c_str(), PV3D_FORMAT_USDZ, 0));
    Stage package;
    OpenStage(package, Work(folder + "/copy.usdz"));
    const int32_t dims[3] = {2, 2, 2};
    const float density[8] = {1, 0, 1, 0, 1, 0, 1, 0};
    const double origin[3] = {0, 0, 0};
    CHECK_OK(pv3d_vdb_write_dense(U8(Work(folder + "/fog.vdb")).c_str(), nullptr, dims, density, 1.0, origin));
    Stage volume;
    OpenStage(volume, Work(folder + "/fog.vdb"));
    Extraction volumeExtraction(volume);
    CHECK(volumeExtraction.Counts().volume_count == 1);
}

PV3D_TEST(open, in_memory_stage)
{
    Stage stage;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Z, 1.0, stage.Out()));
    pv3d_stage_info info{};
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK(info.up_axis == PV3D_UP_AXIS_Z && info.meters_per_unit == 1.0 && info.source_format == PV3D_FORMAT_MEMORY);
    CHECK((info.flags & PV3D_STAGE_SYNTHETIC) != 0);
    CHECK_STATUS(pv3d_stage_create_in_memory(7, 1.0, stage.Out()), PV3D_E_INVALID_ARGUMENT);
    CHECK_STATUS(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 0.0, stage.Out()), PV3D_E_INVALID_ARGUMENT);
}

PV3D_TEST(compose, references_variants_sublayers_payloads)
{
    WriteFile(Work("compose/root.usda"), kComposeRoot);
    WriteFile(Work("compose/sub.usda"), kComposeSub);
    WriteFile(Work("compose/ref.usda"), kComposeRef);
    WriteFile(Work("compose/payload.usda"), kComposePayload);
    Stage stage;
    OpenStage(stage, Work("compose/root.usda"));
    pv3d_stage_info info{};
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK((info.flags & PV3D_STAGE_MULTILAYER) != 0);
    CHECK(info.layer_count >= 4);
    pv3d_prim_info prim{};
    CHECK(PrimInfo(stage, "/Root/Ref/Geo", prim)[1] == "Sphere"); // variant selection "sphere"
    CHECK(PrimExists(stage, "/Root/FromSub"));                    // sublayer opinion
    CHECK(PrimExists(stage, "/Root/Payloaded/Geo"));              // payload loaded
    PrimInfo(stage, "/Root/Ref", prim);
    CHECK((prim.flags & PV3D_PRIM_FILE_REFERENCE_ROOT) != 0);
    const std::vector<std::string> layers = PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_stage_layers(stage, b, c, r, n); });
    CHECK(layers.size() >= 4 && layers[0].find("root.usda") != std::string::npos);

    Stage unloaded;
    OpenStage(unloaded, Work("compose/root.usda"), PV3D_LOAD_NONE);
    CHECK(!PrimExists(unloaded, "/Root/Payloaded/Geo"));
    PrimInfo(unloaded, "/Root/Payloaded", prim);
    CHECK((prim.flags & PV3D_PRIM_HAS_PAYLOAD) != 0 && (prim.flags & PV3D_PRIM_LOADED) == 0);
}

PV3D_TEST(traverse, children_info_properties_transforms)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    CHECK(Children(stage, "/") == std::vector<std::string>{"/World"});
    const std::vector<std::string> children = Children(stage, "/World");
    CHECK(children.size() == 9); // the inactive prim is not listed
    CHECK(std::find(children.begin(), children.end(), "/World/Inactive") == children.end());
    pv3d_prim_info info{};
    std::vector<std::string> text = PrimInfo(stage, "/World", info);
    CHECK(text.size() == 4 && text[0] == "World" && text[1] == "Xform" && text[2] == "assembly");
    CHECK(info.child_count == 9 && (info.flags & PV3D_PRIM_XFORMABLE) != 0);
    text = PrimInfo(stage, "/World/Quad", info);
    CHECK(text[1] == "Mesh" && text[3] == "/World/Looks/Red");
    CHECK((info.flags & PV3D_PRIM_HAS_LOCAL_BOUNDS) != 0);
    CHECK_NEAR(info.local_bounds_max[0], 2.0, 1e-6);
    CHECK_NEAR(info.local_bounds_max[1], 1.0, 1e-6);
    PrimInfo(stage, "/World/Hidden", info);
    CHECK((info.flags & PV3D_PRIM_INVISIBLE) != 0 && (info.flags & PV3D_PRIM_EFFECTIVELY_INVISIBLE) != 0);
    text = PrimInfo(stage, "/", info);
    CHECK(text[0] == "/");

    uint32_t required = 0;
    uint32_t count = 0;
    CHECK_OK(pv3d_prim_properties(stage, "/World/Quad", kDefaultTime, nullptr, 0, &required, nullptr, 0, &count));
    std::vector<char> buffer(required);
    std::vector<uint32_t> flags(count);
    CHECK_OK(pv3d_prim_properties(stage, "/World/Quad", kDefaultTime, buffer.data(), required, &required, flags.data(), count, &count));
    const std::vector<std::string> properties = SplitPacked(buffer);
    CHECK(properties.size() == count * 3);
    bool sawPoints = false;
    bool sawBinding = false;
    for (uint32_t i = 0; i < count; ++i)
    {
        if (properties[i * 3] == "points")
        {
            sawPoints = properties[i * 3 + 1] == "point3f[]" && properties[i * 3 + 2].find("(2, 1, 0)") != std::string::npos;
        }
        if (properties[i * 3] == "material:binding")
        {
            sawBinding = (flags[i] & PV3D_PROPERTY_RELATIONSHIP) != 0 && properties[i * 3 + 2] == "</World/Looks/Red>";
        }
    }
    CHECK(sawPoints && sawBinding);

    CHECK_NEAR(WorldTransform(stage, "/World/Box")[12], 5.0, 1e-6);
    uint8_t varying = 0;
    CHECK_NEAR(WorldTransform(stage, "/World/Animated/Tri", 10.0, &varying)[12], 10.0, 1e-6);
    CHECK(varying == 1);
    CHECK_NEAR(WorldTransform(stage, "/World/Matrix")[13], 2.0, 1e-6);
    CHECK_NEAR(WorldTransform(stage, "/Nope")[0], 1.0, 0); // unknown paths give identity
    const std::string query = Packed({"/World/Animated/Tri", "/World/Box", "/World/Animated"});
    uint8_t flags3[3] = {9, 9, 9};
    CHECK_OK(pv3d_time_varying(stage, query.data(), static_cast<uint32_t>(query.size()), 3, flags3));
    CHECK(flags3[0] == 1 && flags3[1] == 0 && flags3[2] == 1);
    CHECK_STATUS(pv3d_time_varying(stage, query.data(), static_cast<uint32_t>(query.size()), 4, flags3), PV3D_E_INVALID_ARGUMENT); // count mismatch
}

// =====================================================================================================================
// extract
// =====================================================================================================================

PV3D_TEST(extract, meshes_parts_and_flags)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    Extraction extraction(stage);
    const pv3d_extract_counts& counts = extraction.Counts();
    CHECK(counts.mesh_count == 4);
    CHECK(counts.material_count == 2 && counts.texture_count == 1);
    CHECK(counts.camera_count == 1 && counts.light_count == 1);
    CHECK(counts.triangle_count == 4 + 12 + 1 + 1);

    const MeshCopy quad = GetMesh(extraction, FindMesh(extraction, counts, "/World/Quad"));
    CHECK(quad.info.index_count == 12 && quad.info.part_count == 2);
    CHECK((quad.info.flags & (PV3D_MESH_HAS_NORMALS | PV3D_MESH_NORMALS_COMPUTED | PV3D_MESH_HAS_UV0 | PV3D_MESH_HAS_TANGENTS)) ==
          (PV3D_MESH_HAS_NORMALS | PV3D_MESH_NORMALS_COMPUTED | PV3D_MESH_HAS_UV0 | PV3D_MESH_HAS_TANGENTS));
    CHECK(quad.text.size() == 4 && quad.text[1] == "/World/Quad");
    CHECK(quad.text[2] == "/World/Quad/Right" && quad.text[3].empty());
    CHECK(quad.parts[0].index_count == 6 && quad.parts[1].index_count == 6);
    CHECK(quad.parts[0].material_index >= 0 && quad.parts[1].material_index >= 0 && quad.parts[0].material_index != quad.parts[1].material_index);
    for (size_t v = 0; v < quad.normals.size(); v += 3)
    {
        CHECK_NEAR(quad.normals[v + 2], 1.0, 1e-5); // computed +Z normals
    }
    CHECK_NEAR(quad.info.bounds_max[0], 2.0, 1e-6);

    const MeshCopy box = GetMesh(extraction, FindMesh(extraction, counts, "/World/Box"));
    CHECK((box.info.flags & PV3D_MESH_GPRIM_CONVERTED) != 0 && box.info.index_count == 36);
    CHECK_NEAR(box.info.bounds_max[0], 1.0, 1e-6);
    const MeshCopy hidden = GetMesh(extraction, FindMesh(extraction, counts, "/World/Hidden"));
    CHECK((hidden.info.flags & PV3D_MESH_INVISIBLE) != 0);

    const std::vector<std::string> varying =
        PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_extract_time_varying(extraction, PV3D_VARYING_TRANSFORMS, b, c, r, n); });
    CHECK(std::find(varying.begin(), varying.end(), "/World/Animated/Tri") != varying.end());
    CHECK(std::find(varying.begin(), varying.end(), "/World/Box") == varying.end());

    Extraction visibleOnly(stage, kDefaultTime, 0, PV3D_EXTRACT_SKIP_INVISIBLE);
    CHECK(visibleOnly.Counts().mesh_count == 3);
    Extraction filtered(stage, kDefaultTime, 0, 0, {"/World/Box"});
    CHECK(filtered.Counts().mesh_count == 1);
    CHECK_STATUS(pv3d_extract_mesh_info(filtered, 1, nullptr, nullptr, 0, nullptr), PV3D_E_NOT_FOUND);
    pv3d_extraction bad = 0;
    CHECK_STATUS(pv3d_extract_begin(stage, kDefaultTime, 9, 0, nullptr, 0, 0, &bad, nullptr), PV3D_E_INVALID_ARGUMENT);
}

PV3D_TEST(extract, subdivision_refinement)
{
    WriteFile(Work("subdiv.usda"), kSubdivUsda);
    Stage stage;
    OpenStage(stage, Work("subdiv.usda"));
    Extraction level0(stage, kDefaultTime, 0);
    CHECK(GetMesh(level0, 0).info.index_count == 6);
    Extraction level2(stage, kDefaultTime, 2);
    const MeshCopy refined = GetMesh(level2, 0);
    CHECK(refined.info.index_count == 16 * 6);
    CHECK((refined.info.flags & PV3D_MESH_SUBDIVIDED) != 0 && refined.info.refine_level == 2);
    // Catmull-Clark pulls the boundary inwards only at corners; the patch stays inside the unit square.
    CHECK(refined.info.bounds_max[0] <= 1.0001f && refined.info.bounds_min[0] >= -0.0001f);
}

PV3D_TEST(extract, cameras_and_lights)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    Extraction extraction(stage);
    pv3d_camera camera{};
    const std::vector<std::string> cameraPath = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_camera(extraction, 0, &camera, t, c, r); });
    CHECK(cameraPath[0] == "/World/Cam");
    CHECK_NEAR(camera.focal_length_mm, 35.0, 1e-4);
    CHECK_NEAR(camera.horizontal_aperture_mm, 36.0, 1e-4);
    CHECK_NEAR(camera.clipping_near, 0.1, 1e-6);
    CHECK(camera.kind == PV3D_CAMERA_IMMERSIVE && camera.resolution_width == 3840 && camera.resolution_height == 2160);
    CHECK_NEAR(camera.ipd_mm, 64.0, 1e-9);
    CHECK_NEAR(camera.convergence_distance, 200.0, 1e-9);
    pv3d_light light{};
    const std::vector<std::string> lightPath = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_light(extraction, 0, &light, t, c, r); });
    CHECK(lightPath[0] == "/World/Light" && light.kind == PV3D_LIGHT_SPHERE);
    CHECK_NEAR(light.intensity, 10.0, 1e-6);
    CHECK_NEAR(light.radius, 0.5, 1e-6);
}

// =====================================================================================================================
// materials
// =====================================================================================================================

PV3D_TEST(materials, preview_surface_and_textures)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    Extraction extraction(stage);
    int red = -1;
    int textured = -1;
    for (uint32_t i = 0; i < extraction.Counts().material_count; ++i)
    {
        pv3d_material material{};
        const std::vector<std::string> path = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_material(extraction, i, &material, t, c, r); });
        CHECK((material.flags & PV3D_MATERIAL_PREVIEW_SURFACE) != 0);
        if (path[0] == "/World/Looks/Red")
        {
            red = static_cast<int>(i);
            CHECK_NEAR(material.base_color[0], 1.0, 1e-6);
            CHECK_NEAR(material.base_color[1], 0.0, 1e-6);
            CHECK_NEAR(material.metallic, 0.5, 1e-6);
            CHECK_NEAR(material.roughness, 0.25, 1e-6);
            CHECK(material.base_color_texture.texture_index == -1);
        }
        else if (path[0] == "/World/Looks/Textured")
        {
            textured = static_cast<int>(i);
            CHECK(material.base_color_texture.texture_index == 0 && material.base_color_texture.channel == PV3D_CHANNEL_RGB);
        }
    }
    CHECK(red >= 0 && textured >= 0);
    pv3d_texture texture{};
    const std::vector<std::string> text = TextureText(extraction, 0, texture);
    CHECK(text.size() == 4 && text[0] == "/World/Looks/Textured/Tex" && text[1] == "./tex.png" && text[3] == "st");
    CHECK((texture.flags & PV3D_TEXTURE_RESOLVED) != 0 && texture.wrap_s == PV3D_WRAP_REPEAT && texture.wrap_t == PV3D_WRAP_CLAMP);
    const std::string bytes = ReadFile(Work("scene/tex.png"));
    CHECK(texture.byte_size == bytes.size());
    uint64_t required = 0;
    CHECK_OK(pv3d_stage_read_asset(stage, text[2].c_str(), nullptr, 0, &required));
    CHECK(required == bytes.size());
    std::vector<uint8_t> read(required);
    CHECK_OK(pv3d_stage_read_asset(stage, text[2].c_str(), read.data(), required, &required));
    CHECK(std::memcmp(read.data(), bytes.data(), bytes.size()) == 0);
}

// =====================================================================================================================
// skel / instancer / points
// =====================================================================================================================

PV3D_TEST(skel, skinning_follows_the_animation)
{
    WriteFile(Work("skel.usda"), kSkelUsda);
    Stage stage;
    OpenStage(stage, Work("skel.usda"));
    Extraction rest(stage, 0.0);
    CHECK(rest.Counts().mesh_count == 1);
    const MeshCopy atRest = GetMesh(rest, 0);
    CHECK((atRest.info.flags & PV3D_MESH_SKINNED) != 0 && (atRest.info.flags & PV3D_MESH_TIME_VARYING) != 0);
    CHECK(HasVertex(atRest.positions, 1.0f, 1.0f, 0.0f));
    Extraction posed(stage, 1.0);
    const MeshCopy atOne = GetMesh(posed, 0);
    CHECK_MSG(HasVertex(atOne.positions, 0.0f, 2.0f, 0.0f, 1e-3f) && HasVertex(atOne.positions, -0.5f, 2.0f, 0.0f, 1e-3f), "posed vertices");
    Extraction unskinned(stage, 1.0, 0, PV3D_EXTRACT_NO_SKINNING);
    CHECK(HasVertex(GetMesh(unskinned, 0).positions, 1.0f, 1.0f, 0.0f));
}

PV3D_TEST(instancer, point_instancer_expansion)
{
    WriteFile(Work("instancer.usda"), kInstancerUsda);
    Stage stage;
    OpenStage(stage, Work("instancer.usda"));
    Extraction extraction(stage);
    CHECK(extraction.Counts().mesh_count == 1); // the unused prototype has no instances
    CHECK(extraction.Counts().triangle_count == 3);
    const MeshCopy mesh = GetMesh(extraction, 0);
    CHECK(mesh.text[0] == "/Inst/Protos/Tri" && mesh.text[1] == "/Inst");
    CHECK((mesh.info.flags & PV3D_MESH_INSTANCED) != 0 && mesh.info.instance_count == 3);
    CHECK_NEAR(mesh.instances[16 + 12], 10.0, 1e-5); // instance 1: x = 10
    CHECK_NEAR(mesh.instances[16 + 13], 1.0, 1e-5);  // prototype root translate (0, 1, 0) included
    CHECK_NEAR(mesh.instances[32 + 12], 20.0, 1e-5);
    Extraction noInstancers(stage, kDefaultTime, 0, PV3D_EXTRACT_NO_INSTANCERS);
    CHECK(noInstancers.Counts().mesh_count == 0);
}

PV3D_TEST(points, primvar_splats_and_plain_points)
{
    WriteFile(Work("points.usda"), kPointsUsda);
    Stage stage;
    OpenStage(stage, Work("points.usda"));
    Extraction extraction(stage);
    CHECK(extraction.Counts().points_count == 2 && extraction.Counts().point_count == 4);
    for (uint32_t i = 0; i < 2; ++i)
    {
        pv3d_points_info info{};
        const std::vector<std::string> path = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_points_info(extraction, i, &info, t, c, r); });
        std::vector<float> positions(info.count * 3), widths(info.count), colors(info.count * 3), scales(info.count * 3), rotations(info.count * 4),
            opacities(info.count), sh(static_cast<size_t>(info.count) * (info.sh_degree + 1) * (info.sh_degree + 1) * 3);
        pv3d_points_buffers buffers{positions.data(), widths.data(), colors.data(), scales.data(), rotations.data(), opacities.data(), sh.data(), sh.size(), info.count, 0};
        CHECK_OK(pv3d_extract_points_data(extraction, i, &buffers));
        if (path[0] == "/Plain")
        {
            CHECK(info.kind == PV3D_POINTS_PLAIN && (info.flags & (PV3D_POINTS_HAS_WIDTHS | PV3D_POINTS_HAS_COLORS)) == (PV3D_POINTS_HAS_WIDTHS | PV3D_POINTS_HAS_COLORS));
            CHECK_NEAR(widths[1], 0.25, 1e-6);
            CHECK_NEAR(colors[3], 1.0, 1e-6); // constant colour broadcast to point 1
        }
        else
        {
            CHECK(path[0] == "/Splats" && info.kind == PV3D_POINTS_GAUSSIAN_SPLATS && info.sh_degree == 0);
            CHECK_NEAR(scales[2], 0.3, 1e-6);
            CHECK_NEAR(rotations[4], 0.70710677, 1e-5); // x of splat 1 (x, y, z, w)
            CHECK_NEAR(rotations[7], 0.70710677, 1e-5); // w of splat 1
            CHECK_NEAR(opacities[0], 0.5, 1e-6);
            CHECK_NEAR(sh[3], 4.0, 1e-6);
            CHECK_NEAR(info.bounds_max[1], 1.0, 1e-6);
        }
    }
}

PV3D_TEST(points, native_gaussian_splat_schema_round_trip)
{
    Stage stage;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 1.0, stage.Out()));
    const float positions[] = {0, 0, 0, 1, 0, 0, 0, 2, 0};
    const float scales[] = {0.1f, 0.1f, 0.1f, 0.2f, 0.2f, 0.2f, 0.3f, 0.3f, 0.3f};
    const float rotations[] = {0, 0, 0, 1, 0, 0, 0, 1, 0, 0.70710677f, 0, 0.70710677f};
    const float opacities[] = {0.25f, 0.5f, 1.0f};
    std::vector<float> sh(3 * 4 * 3);
    for (size_t i = 0; i < sh.size(); ++i)
    {
        sh[i] = static_cast<float>(i) * 0.01f;
    }
    pv3d_author_splats_desc desc{positions, scales, rotations, opacities, sh.data(), nullptr, 3, 1};
    CHECK_OK(pv3d_author_points_splats(stage, "/World/Splats", &desc));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("splats.usdc")).c_str(), PV3D_FORMAT_USDC, 0));
    Stage reopened;
    OpenStage(reopened, Work("splats.usdc"));
    Extraction extraction(reopened);
    CHECK(extraction.Counts().points_count == 1);
    pv3d_points_info info{};
    TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_points_info(extraction, 0, &info, t, c, r); });
    CHECK(info.kind == PV3D_POINTS_GAUSSIAN_SPLATS && (info.flags & PV3D_POINTS_NATIVE_SCHEMA) != 0 && info.sh_degree == 1 && info.count == 3);
    std::vector<float> outScales(9), outRotations(12), outOpacities(3), outSh(sh.size());
    pv3d_points_buffers buffers{};
    buffers.scales = outScales.data();
    buffers.rotations = outRotations.data();
    buffers.opacities = outOpacities.data();
    buffers.sh = outSh.data();
    buffers.sh_capacity = outSh.size();
    buffers.capacity = 3;
    CHECK_OK(pv3d_extract_points_data(extraction, 0, &buffers));
    CHECK_NEAR(outScales[8], 0.3, 1e-6);
    CHECK_NEAR(outRotations[9], 0.70710677, 1e-5);
    CHECK_NEAR(outOpacities[1], 0.5, 1e-6);
    CHECK_NEAR(outSh[35], 0.35, 1e-6);
    buffers.sh_capacity = 4;
    CHECK_STATUS(pv3d_extract_points_data(extraction, 0, &buffers), PV3D_E_BUFFER_TOO_SMALL);

    // Colours only: the DC term is derived (colour = 0.5 + C0 * dc).
    const float colors[] = {1.0f, 0.5f, 0.0f};
    pv3d_author_splats_desc colored{positions, nullptr, nullptr, nullptr, nullptr, colors, 1, 0};
    CHECK_OK(pv3d_author_points_splats(stage, "/World/Colored", &colored));
    Extraction second(stage, kDefaultTime, 0, 0, {"/World/Colored"});
    float dc[3] = {};
    pv3d_points_buffers dcBuffers{};
    dcBuffers.sh = dc;
    dcBuffers.sh_capacity = 3;
    CHECK_OK(pv3d_extract_points_data(second, 0, &dcBuffers));
    CHECK_NEAR(0.5 + 0.28209479177387814 * dc[0], 1.0, 1e-5);
    pv3d_author_splats_desc bad{positions, nullptr, nullptr, nullptr, nullptr, nullptr, 1, 2};
    CHECK_STATUS(pv3d_author_points_splats(stage, "/World/Bad", &bad), PV3D_E_INVALID_ARGUMENT);
}

// =====================================================================================================================
// vdb
// =====================================================================================================================

PV3D_TEST(vdb, synthetic_stage_and_dense_sampling)
{
    const int32_t dims[3] = {8, 8, 8};
    std::vector<float> density(512);
    double total = 0;
    for (int z = 0; z < 8; ++z)
    {
        for (int y = 0; y < 8; ++y)
        {
            for (int x = 0; x < 8; ++x)
            {
                const float value = (x + y + z) % 3 == 0 ? 0.0f : 0.25f * static_cast<float>(1 + (x % 4));
                density[static_cast<size_t>(x + 8 * (y + 8 * z))] = value;
                total += value;
            }
        }
    }
    const double origin[3] = {10.0, 0.0, 0.0};
    CHECK_OK(pv3d_vdb_write_dense(U8(Work("smoke.vdb")).c_str(), nullptr, dims, density.data(), 0.5, origin));
    Stage stage;
    OpenStage(stage, Work("smoke.vdb"));
    pv3d_stage_info info{};
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK(info.source_format == PV3D_FORMAT_VDB && (info.flags & PV3D_STAGE_SYNTHETIC) != 0);
    const std::vector<std::string> children = Children(stage, "/Volume");
    CHECK(std::find(children.begin(), children.end(), "/Volume/density") != children.end());
    CHECK(std::find(children.begin(), children.end(), "/Volume/Looks") != children.end());

    Extraction extraction(stage);
    CHECK(extraction.Counts().volume_count == 1);
    pv3d_volume_info volume{};
    const std::vector<std::string> text =
        TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_volume_info(extraction, 0, 0, &volume, t, c, r); });
    CHECK(text[0] == "/Volume" && text[1] == "/Volume/density" && text[2] == "density");
    CHECK(volume.dims[0] == 8 && volume.dims[1] == 8 && volume.dims[2] == 8 && volume.downsample == 1);
    CHECK(volume.material_index >= 0);
    pv3d_material material{};
    CHECK_OK(pv3d_extract_material(extraction, static_cast<uint32_t>(volume.material_index), &material, nullptr, 0, nullptr));
    CHECK((material.flags & PV3D_MATERIAL_VOLUME) != 0 && material.volume_density_scale == 1.0f);
    // Voxel (0,0,0) is inactive but (1,0,0), (0,1,0) and (0,0,1) are active, so the active box is [0, 7] on every axis;
    // continuous index 0 is the lower face of voxel 0: origin - half a voxel.
    CHECK_NEAR(volume.world_from_index[12], 10.0 - 0.25, 1e-5);
    CHECK_NEAR(volume.world_from_index[0], 0.5, 1e-6);
    std::vector<float> dense(512);
    CHECK_OK(pv3d_extract_volume_data(extraction, 0, 0, dense.data(), dense.size(), nullptr, 0));
    double sum = 0;
    for (const float v : dense)
    {
        sum += v;
    }
    CHECK_NEAR(sum, total, 1e-3);
    CHECK_NEAR(dense[1], density[1], 1e-6);

    // A 64-voxel budget halves every axis; the box filter preserves the mean.
    TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_volume_info(extraction, 0, 64, &volume, t, c, r); });
    CHECK(volume.dims[0] == 4 && volume.downsample == 2);
    CHECK_NEAR(volume.local_from_index[0], 1.0, 1e-6); // two voxels of 0.5
    std::vector<float> reduced(64);
    CHECK_OK(pv3d_extract_volume_data(extraction, 0, 64, reduced.data(), reduced.size(), nullptr, 0));
    double smallSum = 0;
    for (const float v : reduced)
    {
        smallSum += v;
    }
    CHECK_NEAR(smallSum * 8.0, total, 1e-3);
    CHECK_STATUS(pv3d_extract_volume_data(extraction, 0, 0, reduced.data(), reduced.size(), nullptr, 0), PV3D_E_BUFFER_TOO_SMALL);
}

PV3D_TEST(vdb, author_volume_on_a_memory_stage)
{
    const int32_t dims[3] = {2, 2, 2};
    const float density[8] = {1, 1, 1, 1, 1, 1, 1, 1};
    const double origin[3] = {0, 0, 0};
    CHECK_OK(pv3d_vdb_write_dense(U8(Work("cube.vdb")).c_str(), "density", dims, density, 1.0, origin));
    Stage stage;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 1.0, stage.Out()));
    CHECK_OK(pv3d_author_volume_from_vdb(stage, "/World/Smoke", U8(Work("cube.vdb")).c_str()));
    Extraction extraction(stage);
    CHECK(extraction.Counts().volume_count == 1);
    pv3d_volume_info volume{};
    TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_volume_info(extraction, 0, 0, &volume, t, c, r); });
    CHECK(volume.dims[0] == 2 && volume.dims[1] == 2 && volume.dims[2] == 2);
    CHECK_STATUS(pv3d_author_volume_from_vdb(stage, "/World/Missing", U8(Work("missing.vdb")).c_str()), PV3D_E_NOT_FOUND);
}

// =====================================================================================================================
// guard
// =====================================================================================================================

PV3D_TEST(guard, policy_classification)
{
    const auto allowed = [](const char* path) {
        int32_t result = -1;
        CHECK_OK(pv3d_asset_path_allowed(path, &result));
        return result == 1;
    };
    CHECK(allowed("C:/models/a.usda"));
    CHECK(allowed("textures/a.png"));
    CHECK(allowed("./a.png"));
    CHECK(allowed("C:/models/a.usdz[textures/a.png]"));
    CHECK(!allowed("\\\\server\\share\\a.usda"));
    CHECK(!allowed("//server/share/a.usda"));
    CHECK(!allowed("\\\\.\\PhysicalDrive0"));
    CHECK(!allowed("\\\\?\\UNC\\server\\share\\a.usda"));
    CHECK(!allowed("http://example.invalid/a.png"));
    CHECK(!allowed("https://example.invalid/a.png"));
    CHECK(!allowed("file://server/share/a.usda"));
    CHECK_OK(pv3d_set_asset_policy("\\\\server\\share\\docs", PV3D_POLICY_DEFAULT));
    CHECK(allowed("\\\\server\\share\\docs\\tex\\a.png"));
    CHECK(!allowed("\\\\server\\share\\other\\a.png"));
    CHECK_OK(pv3d_set_asset_policy(nullptr, PV3D_POLICY_DEFAULT));
    CHECK(!allowed("\\\\server\\share\\docs\\tex\\a.png"));
}

PV3D_TEST(guard, refused_assets_become_warnings)
{
    WriteFile(Work("guard.usda"), kGuardUsda);
    Stage stage;
    OpenStage(stage, Work("guard.usda"));
    const std::vector<std::string> warnings = StageWarnings(stage);
    CHECK_MSG(AnyContains(warnings, "Skipped 2 external references"), warnings.empty() ? std::string("no warnings") : warnings[0]);
    CHECK(PrimExists(stage, "/Root/Local"));
    Extraction extraction(stage);
    CHECK(extraction.Counts().mesh_count == 1 && extraction.Counts().texture_count == 1);
    pv3d_texture texture{};
    const std::vector<std::string> text = TextureText(extraction, 0, texture);
    CHECK((texture.flags & PV3D_TEXTURE_REFUSED) != 0 && (texture.flags & PV3D_TEXTURE_RESOLVED) == 0 && text[2].empty());
    const std::vector<std::string> extractWarnings =
        PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_extract_warnings(extraction, b, c, r, n); });
    CHECK_MSG(AnyContains(extractWarnings, "pv3d-guard-test.invalid"), extractWarnings.empty() ? std::string("no extraction warnings") : extractWarnings[0]);
    uint64_t required = 0;
    CHECK_STATUS(pv3d_stage_read_asset(stage, "//pv3d-guard-test.invalid/share/t.png", nullptr, 0, &required), PV3D_E_ACCESS_DENIED);
    Stage remote;
    CHECK_STATUS(pv3d_stage_open("//pv3d-guard-test.invalid/share/scene.usda", PV3D_LOAD_ALL, remote.Out()), PV3D_E_NOT_FOUND);
}

// =====================================================================================================================
// edit / undo
// =====================================================================================================================

PV3D_TEST(edit, common_transform_and_op_stack_rewrite)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    uint32_t flags = 0;
    const pv3d_xform box = GetXform(stage, "/World/Box", &flags);
    CHECK(box.translate[0] == 5.0 && (flags & PV3D_XFORM_COMMON_COMPATIBLE) != 0);
    pv3d_xform value = box;
    value.translate[1] = 2.0;
    value.rotate_xyz_degrees[2] = 45.0f;
    value.scale[0] = 2.0f;
    pv3d_xform previous{};
    uint64_t token = 0;
    CHECK_OK(pv3d_xform_set(stage, "/World/Box", kDefaultTime, &value, &previous, &token));
    CHECK(token != 0 && previous.translate[0] == 5.0);
    const pv3d_xform after = GetXform(stage, "/World/Box");
    CHECK_NEAR(after.translate[1], 2.0, 1e-9);
    CHECK_NEAR(after.rotate_xyz_degrees[2], 45.0, 1e-4);
    CHECK_NEAR(after.scale[0], 2.0, 1e-6);
    CHECK_OK(pv3d_edit_undo(stage, token));
    CHECK(GetXform(stage, "/World/Box").translate[1] == 0.0);
    CHECK_STATUS(pv3d_edit_undo(stage, token), PV3D_E_NOT_FOUND); // consumed

    // Matrix op: decomposed for reading, rewritten to the common stack, restored by undo.
    const pv3d_xform matrix = GetXform(stage, "/World/Matrix", &flags);
    CHECK((flags & PV3D_XFORM_COMMON_COMPATIBLE) == 0 && (flags & PV3D_XFORM_HAS_OPS) != 0);
    CHECK_NEAR(matrix.translate[2], 3.0, 1e-9);
    value = matrix;
    value.rotate_xyz_degrees[0] = 30.0f;
    CHECK_OK(pv3d_xform_set(stage, "/World/Matrix", kDefaultTime, &value, &previous, &token));
    GetXform(stage, "/World/Matrix", &flags);
    CHECK((flags & PV3D_XFORM_COMMON_COMPATIBLE) != 0);
    CHECK_NEAR(WorldTransform(stage, "/World/Matrix")[14], 3.0, 1e-5);
    CHECK_OK(pv3d_edit_undo(stage, token));
    GetXform(stage, "/World/Matrix", &flags);
    CHECK((flags & PV3D_XFORM_COMMON_COMPATIBLE) == 0);
    CHECK_NEAR(WorldTransform(stage, "/World/Matrix")[5], 1.0, 1e-6);

    // Animated ops get a key at the time code.
    value = GetXform(stage, "/World/Animated");
    value.translate[1] = 7.0;
    CHECK_OK(pv3d_xform_set(stage, "/World/Animated", 5.0, &value, nullptr, &token));
    CHECK_NEAR(WorldTransform(stage, "/World/Animated", 5.0)[13], 7.0, 1e-6);
    CHECK_NEAR(WorldTransform(stage, "/World/Animated", 10.0)[12], 10.0, 1e-6);
    value.translate[0] = std::nan("");
    CHECK_STATUS(pv3d_xform_set(stage, "/World/Animated", 5.0, &value, nullptr, nullptr), PV3D_E_INVALID_ARGUMENT);
}

PV3D_TEST(edit, visibility_materials_duplicate)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    int32_t previousInvisible = -1;
    uint64_t visibilityToken = 0;
    CHECK_OK(pv3d_visibility_set(stage, "/World/Quad", 1, &previousInvisible, &visibilityToken));
    pv3d_prim_info info{};
    PrimInfo(stage, "/World/Quad", info);
    CHECK(previousInvisible == 0 && (info.flags & PV3D_PRIM_INVISIBLE) != 0);
    CHECK_OK(pv3d_edit_undo(stage, visibilityToken));
    PrimInfo(stage, "/World/Quad", info);
    CHECK((info.flags & PV3D_PRIM_INVISIBLE) == 0);

    // Colour value.
    pv3d_material_value red = GetChannel(stage, "/World/Looks/Red", PV3D_MATERIAL_CHANNEL_DIFFUSE);
    CHECK(red.kind == PV3D_MATVALUE_COLOR && red.value[0] == 1.0f);
    pv3d_material_value green{PV3D_MATVALUE_COLOR, {0.0f, 1.0f, 0.0f}, nullptr};
    pv3d_material_value previous{};
    uint64_t colorToken = 0;
    CHECK_OK(pv3d_material_set_channel(stage, "/World/Looks/Red", PV3D_MATERIAL_CHANNEL_DIFFUSE, &green, &previous, nullptr, 0, nullptr, &colorToken));
    CHECK(previous.value[0] == 1.0f && GetChannel(stage, "/World/Looks/Red", PV3D_MATERIAL_CHANNEL_DIFFUSE).value[1] == 1.0f);
    CHECK_OK(pv3d_edit_undo(stage, colorToken));
    CHECK(GetChannel(stage, "/World/Looks/Red", PV3D_MATERIAL_CHANNEL_DIFFUSE).value[0] == 1.0f);
    // Metallic workflow specular = metallic + roughness.
    const pv3d_material_value mr = GetChannel(stage, "/World/Looks/Red", PV3D_MATERIAL_CHANNEL_SPECULAR);
    CHECK(mr.kind == PV3D_MATVALUE_METALLIC_ROUGHNESS && mr.value[0] == 0.5f && mr.value[1] == 0.25f);
    pv3d_material_value outOfRange{PV3D_MATVALUE_SCALAR, {2.0f, 0, 0}, nullptr};
    CHECK_STATUS(pv3d_material_set_channel(stage, "/World/Looks/Red", PV3D_MATERIAL_CHANNEL_OPACITY, &outOfRange, nullptr, nullptr, 0, nullptr, nullptr),
                 PV3D_E_INVALID_ARGUMENT);

    // Reset Value (detach) and reconnect.
    std::vector<std::string> text;
    const pv3d_material_value connected = GetChannel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE, &text);
    CHECK(connected.kind == PV3D_MATVALUE_TEXTURE && text[0] == "/World/Looks/Textured/Tex.outputs:rgb" && text[1] == "./tex.png");
    pv3d_material_value detach{PV3D_MATVALUE_DETACH, {0, 0, 0}, nullptr};
    uint64_t detachToken = 0;
    uint32_t required = 0;
    CHECK_OK(pv3d_material_set_channel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE, &detach, &previous, nullptr, 0, &required, &detachToken));
    CHECK(previous.kind == PV3D_MATVALUE_TEXTURE && required > 0);
    const pv3d_material_value detached = GetChannel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE);
    CHECK(detached.kind == PV3D_MATVALUE_COLOR && detached.value[0] == 0.5f);
    pv3d_material_value reconnect{PV3D_MATVALUE_TEXTURE, {0, 0, 0}, "/World/Looks/Textured/Tex.outputs:rgb"};
    uint64_t reconnectToken = 0;
    CHECK_OK(pv3d_material_set_channel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE, &reconnect, nullptr, nullptr, 0, nullptr, &reconnectToken));
    CHECK(GetChannel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE).kind == PV3D_MATVALUE_TEXTURE);
    CHECK_OK(pv3d_edit_undo(stage, reconnectToken));
    CHECK(GetChannel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE).kind == PV3D_MATVALUE_COLOR);
    CHECK_OK(pv3d_edit_undo(stage, detachToken));
    CHECK(GetChannel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE).kind == PV3D_MATVALUE_TEXTURE);

    // Duplicate with unique sibling names; a size query creates nothing.
    uint32_t size = 0;
    CHECK_OK(pv3d_prim_duplicate(stage, "/World/Box", nullptr, nullptr, 0, &size, nullptr));
    CHECK(!PrimExists(stage, "/World/Box_copy"));
    uint64_t first = 0;
    uint64_t second = 0;
    CHECK(Duplicate(stage, "/World/Box", &first) == "/World/Box_copy");
    CHECK(Duplicate(stage, "/World/Box", &second) == "/World/Box_copy2");
    CHECK_NEAR(WorldTransform(stage, "/World/Box_copy")[12], 5.0, 1e-6);
    CHECK_OK(pv3d_edit_undo(stage, second));
    CHECK_OK(pv3d_edit_undo(stage, first));
    CHECK(!PrimExists(stage, "/World/Box_copy"));
}

PV3D_TEST(edit, cameras_and_up_axis)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    pv3d_camera camera = DefaultCamera();
    camera.kind = PV3D_CAMERA_IMMERSIVE;
    camera.ipd_mm = 65;
    const std::array<float, 16> placement = Translation(1, 2, 3);
    uint64_t addToken = 0;
    CHECK_OK(pv3d_camera_add(stage, "/World/NewCam", &camera, placement.data(), &addToken));
    pv3d_camera read{};
    CHECK_OK(pv3d_camera_get(stage, "/World/NewCam", &read));
    CHECK_NEAR(read.focal_length_mm, 50.0, 1e-4);
    CHECK(read.kind == PV3D_CAMERA_IMMERSIVE);
    CHECK_NEAR(read.ipd_mm, 65.0, 1e-9);
    CHECK_NEAR(WorldTransform(stage, "/World/NewCam")[13], 2.0, 1e-5);
    uint32_t flags = 0;
    GetXform(stage, "/World/NewCam", &flags);
    CHECK((flags & PV3D_XFORM_COMMON_COMPATIBLE) != 0); // cameras are authored with the common stack
    camera.focal_length_mm = 85;
    pv3d_camera previous{};
    uint64_t setToken = 0;
    CHECK_OK(pv3d_camera_set(stage, "/World/NewCam", &camera, &previous, &setToken));
    CHECK_NEAR(previous.focal_length_mm, 50.0, 1e-4);
    CHECK_OK(pv3d_camera_get(stage, "/World/NewCam", &read));
    CHECK_NEAR(read.focal_length_mm, 85.0, 1e-4);
    camera.clipping_far = 0.5;
    CHECK_STATUS(pv3d_camera_set(stage, "/World/NewCam", &camera, nullptr, nullptr), PV3D_E_INVALID_ARGUMENT);
    CHECK_STATUS(pv3d_camera_add(stage, "/World/NewCam", &camera, placement.data(), nullptr), PV3D_E_INVALID_ARGUMENT); // exists
    uint64_t removeToken = 0;
    CHECK_OK(pv3d_camera_remove(stage, "/World/Cam", &removeToken));
    CHECK(!PrimExists(stage, "/World/Cam"));
    CHECK_OK(pv3d_edit_undo(stage, removeToken));
    CHECK(PrimExists(stage, "/World/Cam"));
    CHECK_OK(pv3d_edit_undo(stage, setToken));
    CHECK_OK(pv3d_edit_undo(stage, addToken));
    CHECK(!PrimExists(stage, "/World/NewCam"));

    // Y -> Z keeps the look: +Y content moves onto +Z.
    uint32_t previousAxis = 99;
    uint64_t upToken = 0;
    CHECK_OK(pv3d_stage_set_up_axis(stage, PV3D_UP_AXIS_Z, 0, &previousAxis, &upToken));
    CHECK(previousAxis == PV3D_UP_AXIS_Y);
    pv3d_stage_info info{};
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK(info.up_axis == PV3D_UP_AXIS_Z);
    const std::array<float, 16> up = WorldTransform(stage, "/World/Up");
    CHECK_NEAR(up[13], 0.0, 1e-5);
    CHECK_NEAR(up[14], 3.0, 1e-5);
    // Z -> Y removes the compensating op again.
    uint64_t backToken = 0;
    CHECK_OK(pv3d_stage_set_up_axis(stage, PV3D_UP_AXIS_Y, 0, nullptr, &backToken));
    CHECK_NEAR(WorldTransform(stage, "/World/Up")[13], 3.0, 1e-5);
    CHECK_OK(pv3d_edit_undo(stage, backToken));
    CHECK_OK(pv3d_edit_undo(stage, upToken));
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK(info.up_axis == PV3D_UP_AXIS_Y);
    CHECK_NEAR(WorldTransform(stage, "/World/Up")[13], 3.0, 1e-5);
    CHECK_OK(pv3d_stage_set_up_axis(stage, PV3D_UP_AXIS_Z, PV3D_REORIENT_METADATA_ONLY, nullptr, nullptr));
    CHECK_NEAR(WorldTransform(stage, "/World/Up")[13], 3.0, 1e-5);
}

PV3D_TEST(undo, undo_restores_the_scene_description)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    const std::vector<std::string> before = SortedLines(ExportText(stage, "before.usda"));
    std::vector<uint64_t> tokens(7, 0);
    pv3d_xform value = GetXform(stage, "/World/Matrix");
    value.scale[1] = 3.0f;
    CHECK_OK(pv3d_xform_set(stage, "/World/Matrix", kDefaultTime, &value, nullptr, &tokens[0]));
    CHECK_OK(pv3d_visibility_set(stage, "/World/Box", 1, nullptr, &tokens[1]));
    pv3d_material_value detach{PV3D_MATVALUE_DETACH, {0, 0, 0}, nullptr};
    CHECK_OK(pv3d_material_set_channel(stage, "/World/Looks/Textured", PV3D_MATERIAL_CHANNEL_DIFFUSE, &detach, nullptr, nullptr, 0, nullptr, &tokens[2]));
    Duplicate(stage, "/World/Quad", &tokens[3]);
    const pv3d_camera camera = DefaultCamera();
    CHECK_STATUS(pv3d_camera_add(stage, "/World/Extra/Cam", &camera, nullptr, nullptr), PV3D_E_NOT_FOUND); // missing parent
    CHECK_OK(pv3d_camera_add(stage, "/World/ExtraCam", &camera, nullptr, &tokens[4]));
    CHECK_OK(pv3d_camera_remove(stage, "/World/Cam", &tokens[5]));
    CHECK_OK(pv3d_stage_set_up_axis(stage, PV3D_UP_AXIS_Z, 0, nullptr, &tokens[6]));
    const std::vector<std::string> edited = SortedLines(ExportText(stage, "edited.usda"));
    CHECK(edited != before);
    for (auto it = tokens.rbegin(); it != tokens.rend(); ++it)
    {
        CHECK_OK(pv3d_edit_undo(stage, *it));
    }
    const std::vector<std::string> after = SortedLines(ExportText(stage, "after.usda"));
    CHECK_MSG(after == before, "the exported layer differs after undo");
    uint64_t released = 0;
    CHECK_OK(pv3d_visibility_set(stage, "/World/Box", 1, nullptr, &released));
    CHECK_OK(pv3d_edit_release(stage, released));
    CHECK_STATUS(pv3d_edit_undo(stage, released), PV3D_E_NOT_FOUND);
}

// =====================================================================================================================
// save / export / usdz
// =====================================================================================================================

PV3D_TEST(save, usda_in_place)
{
    const std::filesystem::path path = WriteScene(Work("scene"));
    {
        Stage stage;
        OpenStage(stage, path);
        pv3d_xform value = GetXform(stage, "/World/Box");
        value.translate[2] = 9.0;
        CHECK_OK(pv3d_xform_set(stage, "/World/Box", kDefaultTime, &value, nullptr, nullptr));
        pv3d_stage_info info{};
        CHECK_OK(pv3d_stage_get_info(stage, &info));
        CHECK((info.flags & PV3D_STAGE_DIRTY) != 0);
        CHECK_OK(pv3d_stage_save(stage));
        CHECK_OK(pv3d_stage_get_info(stage, &info));
        CHECK((info.flags & PV3D_STAGE_DIRTY) == 0);
    }
    Stage reopened;
    OpenStage(reopened, path);
    CHECK(GetXform(reopened, "/World/Box").translate[2] == 9.0);
    Stage memory;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 0.01, memory.Out()));
    CHECK_STATUS(pv3d_stage_save(memory), PV3D_E_INVALID_OPERATION);
}

PV3D_TEST(save, usdz_is_repackaged)
{
    Stage scene;
    OpenStage(scene, WriteScene(Work("scene")));
    const std::filesystem::path package = Work("out/scene.usdz");
    std::filesystem::create_directories(package.parent_path());
    CHECK_OK(pv3d_stage_export(scene, U8(package).c_str(), PV3D_FORMAT_USDZ, PV3D_EXPORT_FLATTEN));
    {
        Stage stage;
        OpenStage(stage, package);
        pv3d_stage_info info{};
        CHECK_OK(pv3d_stage_get_info(stage, &info));
        CHECK(info.source_format == PV3D_FORMAT_USDZ);
        pv3d_xform value = GetXform(stage, "/World/Box");
        value.translate[1] = 4.0;
        CHECK_OK(pv3d_xform_set(stage, "/World/Box", kDefaultTime, &value, nullptr, nullptr));
        CHECK_OK(pv3d_stage_save(stage));
        CHECK_OK(pv3d_stage_get_info(stage, &info));
        CHECK((info.flags & PV3D_STAGE_DIRTY) == 0);
    }
    Stage reopened;
    OpenStage(reopened, package);
    CHECK(GetXform(reopened, "/World/Box").translate[1] == 4.0);
    Extraction extraction(reopened);
    pv3d_texture texture{};
    const std::vector<std::string> text = TextureText(extraction, 0, texture);
    CHECK_MSG((texture.flags & PV3D_TEXTURE_RESOLVED) != 0 && text[2].find(".usdz[") != std::string::npos, text[2]);
    uint64_t required = 0;
    CHECK_OK(pv3d_stage_read_asset(reopened, text[2].c_str(), nullptr, 0, &required));
    CHECK(required == ReadFile(Work("scene/tex.png")).size());
}

PV3D_TEST(export, formats_flatten_and_relative_paths)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    std::filesystem::create_directories(Work("exports/deep"));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("exports/flat.usda")).c_str(), PV3D_FORMAT_USDA, PV3D_EXPORT_FLATTEN));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("exports/deep/layer.usda")).c_str(), PV3D_FORMAT_USDA, 0));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("exports/crate.usdc")).c_str(), PV3D_FORMAT_USDC, 0));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("exports/text.usd")).c_str(), PV3D_FORMAT_USD, PV3D_EXPORT_ASCII));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("exports/binary.usd")).c_str(), PV3D_FORMAT_USD, 0));
    CHECK(ReadFile(Work("exports/text.usd")).rfind("#usda", 0) == 0);
    CHECK(ReadFile(Work("exports/binary.usd")).rfind("PXR-USDC", 0) == 0);
    CHECK(ReadFile(Work("exports/crate.usdc")).rfind("PXR-USDC", 0) == 0);
    CHECK_STATUS(pv3d_stage_export(stage, U8(Work("exports/wrong.usda")).c_str(), PV3D_FORMAT_USDC, 0), PV3D_E_INVALID_ARGUMENT);
    CHECK_STATUS(pv3d_stage_export(stage, U8(Work("missing-folder/x.usda")).c_str(), PV3D_FORMAT_USDA, 0), PV3D_E_NOT_FOUND);
    // The re-anchored texture path resolves from the new folder.
    CHECK(ReadFile(Work("exports/deep/layer.usda")).find("../../scene/tex.png") != std::string::npos);
    for (const char* name : {"exports/flat.usda", "exports/deep/layer.usda", "exports/crate.usdc"})
    {
        Stage exported;
        OpenStage(exported, Work(name));
        Extraction extraction(exported);
        CHECK(extraction.Counts().mesh_count == 4);
        pv3d_texture texture{};
        TextureText(extraction, 0, texture);
        CHECK_MSG((texture.flags & PV3D_TEXTURE_RESOLVED) != 0, name);
    }
}

PV3D_TEST(export, compress_textures_and_geometry)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    const std::filesystem::path package = Work("compressed.usdz");
    CHECK_OK(pv3d_stage_export(stage, U8(package).c_str(), PV3D_FORMAT_USDZ, PV3D_EXPORT_FLATTEN | PV3D_EXPORT_COMPRESS_TEXTURES));
    CHECK_OK(pv3d_usdz_unpack(U8(package).c_str(), U8(Work("unpacked")).c_str()));
    bool sawJpeg = false;
    bool sawAlphaPng = false;
    for (const auto& entry : std::filesystem::recursive_directory_iterator(Work("unpacked")))
    {
        const std::string name = U8(entry.path().filename());
        sawJpeg |= entry.path().extension() == ".jpg" && name.rfind("tex_", 0) == 0;
        sawAlphaPng |= name == "alpha.png";
    }
    CHECK(sawJpeg && sawAlphaPng);
    Stage opened;
    OpenStage(opened, package);
    Extraction extraction(opened);
    pv3d_texture texture{};
    const std::vector<std::string> text = TextureText(extraction, 0, texture);
    CHECK_MSG((texture.flags & PV3D_TEXTURE_RESOLVED) != 0 && text[2].find(".jpg") != std::string::npos, text[2]);

    WriteFile(Work("instancer.usda"), kInstancerUsda);
    Stage instancer;
    OpenStage(instancer, Work("instancer.usda"));
    CHECK_OK(pv3d_stage_export(instancer, U8(Work("lean.usdc")).c_str(), PV3D_FORMAT_USDC, PV3D_EXPORT_COMPRESS_GEOMETRY));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("lean-scene.usda")).c_str(), PV3D_FORMAT_USDA, PV3D_EXPORT_COMPRESS_GEOMETRY));
    Stage lean;
    OpenStage(lean, Work("lean.usdc"));
    CHECK(!PrimExists(lean, "/Inst/Protos/Unused"));
    Extraction leanExtraction(lean);
    CHECK(leanExtraction.Counts().mesh_count == 1 && GetMesh(leanExtraction, 0).info.instance_count == 3);
    const std::string leanScene = ReadFile(Work("lean-scene.usda"));
    CHECK(leanScene.find("primvars:junk") == std::string::npos && leanScene.find("primvars:st") != std::string::npos);
    CHECK(leanScene.find("Inactive") == std::string::npos);
}

PV3D_TEST(usdz, unpack_validates_members)
{
    Stage stage;
    OpenStage(stage, WriteScene(Work("scene")));
    CHECK_OK(pv3d_stage_export(stage, U8(Work("pkg.usdz")).c_str(), PV3D_FORMAT_USDZ, 0));
    CHECK_OK(pv3d_usdz_unpack(U8(Work("pkg.usdz")).c_str(), U8(Work("pkg")).c_str()));
    CHECK(std::filesystem::exists(Work("pkg/pkg.usdc")));
    WriteStoredZip(Work("evil.usdz"), {{"scene.usda", "#usda 1.0\n"}, {"../evil.txt", "nope"}});
    CHECK_STATUS(pv3d_usdz_unpack(U8(Work("evil.usdz")).c_str(), U8(Work("evil")).c_str()), PV3D_E_ACCESS_DENIED);
    CHECK(!std::filesystem::exists(Work("evil.txt")) && !std::filesystem::exists(Work("evil/scene.usda")));
    WriteStoredZip(Work("drive.usdz"), {{"C:/Windows/evil.txt", "nope"}});
    CHECK_STATUS(pv3d_usdz_unpack(U8(Work("drive.usdz")).c_str(), U8(Work("drive")).c_str()), PV3D_E_ACCESS_DENIED);
    CHECK_STATUS(pv3d_usdz_unpack("//pv3d-guard-test.invalid/share/a.usdz", U8(Work("remote")).c_str()), PV3D_E_ACCESS_DENIED);
}

// =====================================================================================================================
// author
// =====================================================================================================================

PV3D_TEST(author, importer_helpers_build_a_scene)
{
    WritePng(Work("author/base.png"), 4, 4, 3);
    Stage stage;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Z, 1.0, stage.Out()));
    const std::array<float, 16> rootMatrix = Translation(1, 0, 0);
    CHECK_OK(pv3d_author_xform(stage, "/Root", rootMatrix.data()));
    const float positions[] = {0, 0, 0, 1, 0, 0, 0, 1, 0};
    const float normals[] = {0, 0, 1, 0, 0, 1, 0, 0, 1};
    const float uv[] = {0, 0, 1, 0, 0, 1};
    const float colors[] = {1, 0, 0, 1, 0, 1, 0, 0.5f, 0, 0, 1, 1};
    const uint32_t indices[] = {0, 1, 2};
    pv3d_author_mesh_desc tri{positions, normals, uv, colors, indices, nullptr, 3, 3, 1, 0};
    CHECK_OK(pv3d_author_mesh(stage, "/Root/Tri", &tri));
    const float quadPositions[] = {0, 0, 0, 1, 0, 0, 1, 1, 0, 0, 1, 0};
    const uint32_t quadIndices[] = {0, 1, 2, 0, 2, 3};
    pv3d_author_mesh_desc quad{quadPositions, nullptr, nullptr, nullptr, quadIndices, nullptr, 4, 6, 0, 0};
    CHECK_OK(pv3d_author_mesh(stage, "/Root/Quad", &quad));
    const std::string names = Packed({"A", "B"});
    const uint32_t starts[] = {0, 1, 2};
    const uint32_t faces[] = {0, 1};
    CHECK_OK(pv3d_author_mesh_subsets(stage, "/Root/Quad", names.data(), static_cast<uint32_t>(names.size()), 2, starts, faces, 2));
    const uint32_t badFaces[] = {0, 7};
    CHECK_STATUS(pv3d_author_mesh_subsets(stage, "/Root/Quad", names.data(), static_cast<uint32_t>(names.size()), 2, starts, badFaces, 2), PV3D_E_INVALID_ARGUMENT);

    pv3d_author_material_desc material{};
    material.base_color[0] = material.base_color[1] = material.base_color[2] = 1.0f;
    material.metallic = 0.2f;
    material.roughness = 0.7f;
    material.opacity = 1.0f;
    material.ior = 1.5f;
    material.uv_scale[0] = material.uv_scale[1] = 1.0f;
    const std::string texturePath = U8(Work("author/base.png"));
    material.base_color_texture = texturePath.c_str();
    material.wrap_s = material.wrap_t = PV3D_WRAP_REPEAT;
    CHECK_OK(pv3d_author_material_pbr(stage, "/Root/Looks/Mat", &material));
    CHECK_OK(pv3d_author_bind_material(stage, "/Root/Tri", "/Root/Looks/Mat"));
    CHECK_OK(pv3d_author_bind_material(stage, "/Root/Quad/A", "/Root/Looks/Mat"));
    const pv3d_camera camera = DefaultCamera();
    const std::array<float, 16> cameraMatrix = Translation(0, 0, 5);
    CHECK_OK(pv3d_author_camera(stage, "/Root/Cam", &camera, cameraMatrix.data()));
    CHECK_OK(pv3d_author_stage_metadata(stage, "/Root", 0, 48, 24));

    pv3d_stage_info info{};
    CHECK_OK(pv3d_stage_get_info(stage, &info));
    CHECK(info.end_time_code == 48 && info.up_axis == PV3D_UP_AXIS_Z && info.meters_per_unit == 1.0);
    // cameraToWorld is a world placement: the local matrix compensates the parent's translate (1, 0, 0).
    CHECK_NEAR(WorldTransform(stage, "/Root/Cam")[14], 5.0, 1e-5);
    CHECK_NEAR(WorldTransform(stage, "/Root/Cam")[12], 0.0, 1e-5);
    pv3d_xform local{};
    uint32_t localFlags = 0;
    CHECK_OK(pv3d_xform_get(stage, "/Root/Cam", kDefaultTime, &local, &localFlags));
    CHECK_NEAR(local.translate[0], -1.0, 1e-6);
    CHECK((localFlags & PV3D_XFORM_COMMON_COMPATIBLE) != 0);

    Extraction extraction(stage);
    CHECK(extraction.Counts().mesh_count == 2 && extraction.Counts().material_count == 1 && extraction.Counts().camera_count == 1);
    const MeshCopy triMesh = GetMesh(extraction, FindMesh(extraction, extraction.Counts(), "/Root/Tri"));
    CHECK((triMesh.info.flags & (PV3D_MESH_HAS_COLORS | PV3D_MESH_DOUBLE_SIDED | PV3D_MESH_HAS_UV0 | PV3D_MESH_HAS_NORMALS)) ==
          (PV3D_MESH_HAS_COLORS | PV3D_MESH_DOUBLE_SIDED | PV3D_MESH_HAS_UV0 | PV3D_MESH_HAS_NORMALS));
    CHECK((triMesh.info.flags & PV3D_MESH_NORMALS_COMPUTED) == 0 && triMesh.parts[0].material_index == 0);
    bool translucent = false;
    for (size_t i = 3; i < triMesh.colors.size(); i += 4)
    {
        translucent |= std::abs(triMesh.colors[i] - 0.5f) < 1e-6f;
    }
    CHECK(translucent); // displayOpacity round trip
    const MeshCopy quadMesh = GetMesh(extraction, FindMesh(extraction, extraction.Counts(), "/Root/Quad"));
    CHECK(quadMesh.info.part_count == 2 && quadMesh.parts[0].material_index == 0 && quadMesh.parts[1].material_index == -1);
    CHECK(quadMesh.text[2] == "/Root/Quad/A" && quadMesh.text[3] == "/Root/Quad/B");
    pv3d_material extracted{};
    CHECK_OK(pv3d_extract_material(extraction, 0, &extracted, nullptr, 0, nullptr));
    CHECK_NEAR(extracted.roughness, 0.7, 1e-6);
    CHECK(extracted.base_color_texture.texture_index == 0);
    pv3d_texture texture{};
    TextureText(extraction, 0, texture);
    CHECK((texture.flags & PV3D_TEXTURE_RESOLVED) != 0 && texture.wrap_s == PV3D_WRAP_REPEAT);

    const uint32_t outOfRange[] = {0, 1, 5};
    pv3d_author_mesh_desc bad{positions, nullptr, nullptr, nullptr, outOfRange, nullptr, 3, 3, 0, 0};
    CHECK_STATUS(pv3d_author_mesh(stage, "/Root/Bad", &bad), PV3D_E_INVALID_ARGUMENT);
    const float nan[] = {std::nanf(""), 0, 0, 1, 0, 0, 0, 1, 0};
    pv3d_author_mesh_desc nanMesh{nan, nullptr, nullptr, nullptr, indices, nullptr, 3, 3, 0, 0};
    CHECK_STATUS(pv3d_author_mesh(stage, "/Root/Nan", &nanMesh), PV3D_E_INVALID_ARGUMENT);

    CHECK_OK(pv3d_stage_export(stage, U8(Work("author/imported.usda")).c_str(), PV3D_FORMAT_USDA, 0));
    Stage reopened;
    OpenStage(reopened, Work("author/imported.usda"));
    CHECK(PrimExists(reopened, "/Root/Quad/B"));
    std::vector<char> defaultPrim(64);
    uint32_t required = 0;
    CHECK_OK(pv3d_stage_default_prim(reopened, defaultPrim.data(), 64, &required));
    CHECK(std::string(defaultPrim.data()) == "/Root");
}

// =====================================================================================================================
// storm
// =====================================================================================================================

namespace
{
/// The Storm test camera: 10 units in front of the origin looking down -Z, 60 degree vertical FOV, near 1, far 100.
void StormCamera(double view[16], double projection[16])
{
    const double v[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -10, 1};
    const double f = 1.0 / std::tan(30.0 * 3.14159265358979 / 180.0);
    const double n = 1.0;
    const double farPlane = 100.0;
    const double p[16] = {f, 0, 0, 0, 0, f, 0, 0, 0, 0, (farPlane + n) / (n - farPlane), -1, 0, 0, 2 * farPlane * n / (n - farPlane), 0};
    std::copy(v, v + 16, view);
    std::copy(p, p + 16, projection);
}

struct HandleCloser
{
    HANDLE handle = nullptr;
    ~HandleCloser()
    {
        if (handle != nullptr)
        {
            CloseHandle(handle);
        }
    }
};

void WaitForFence(ID3D12Fence* fence, uint64_t value)
{
    if (fence->GetCompletedValue() >= value)
    {
        return;
    }
    HandleCloser event{CreateEventW(nullptr, FALSE, FALSE, nullptr)};
    CHECK(event.handle != nullptr && SUCCEEDED(fence->SetEventOnCompletion(value, event.handle)));
    CHECK_MSG(WaitForSingleObject(event.handle, 10000) == WAIT_OBJECT_0, "the shared fence was not signalled within 10 s");
}
} // namespace

PV3D_TEST(storm, availability_is_reported)
{
    pv3d_storm_caps caps{};
    const std::vector<std::string> text = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_probe(&caps, t, c, r); });
    CHECK(!text.empty() && !text[0].empty());
    std::printf("  storm probe: available=%d shared=%d GL %d.%d: %s\n", caps.available, caps.shared_texture, caps.gl_major, caps.gl_minor, text[0].c_str());
    Stage stage;
    CHECK_OK(pv3d_stage_create_in_memory(PV3D_UP_AXIS_Y, 0.01, stage.Out()));
    pv3d_storm storm = 0;
    const pv3d_status status = pv3d_storm_create(stage, &storm);
    if (caps.available == 0)
    {
        CHECK(status == PV3D_E_UNAVAILABLE && storm == 0);
        return;
    }
    CHECK_OK(status);
    CHECK(caps.gl_major > 4 || (caps.gl_major == 4 && caps.gl_minor >= 5));
    CHECK_OK(pv3d_storm_destroy(storm));
    CHECK_STATUS(pv3d_storm_destroy(storm), PV3D_E_INVALID_HANDLE);
}

PV3D_TEST(storm, render_readback_and_pick)
{
    pv3d_storm_caps caps{};
    std::vector<std::string> reason = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_probe(&caps, t, c, r); });
    if (caps.available == 0)
    {
        SKIP_TEST("Storm is unavailable on this machine: " + reason[0]);
    }
    WriteFile(Work("storm.usda"), kStormUsda);
    Stage stage;
    OpenStage(stage, Work("storm.usda"));
    pv3d_storm storm = 0;
    CHECK_OK(pv3d_storm_create(stage, &storm));
    double view[16];
    double projection[16];
    StormCamera(view, projection);
    pv3d_storm_settings settings{};
    settings.enable_lighting = 1;
    settings.enable_scene_materials = 1;
    settings.clear_color[0] = 0.0f;
    settings.clear_color[1] = 0.25f;
    settings.clear_color[2] = 0.5f;
    settings.clear_color[3] = 1.0f;
    constexpr int size = 64;
    std::vector<uint16_t> pixels(size * size * 4);
    CHECK_OK(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), pixels.size()));
    const auto pixel = [&](int x, int y, int c) { return HalfToFloat(pixels[(static_cast<size_t>(y) * size + x) * 4 + c]); };
    const auto describe = [&](int x, int y) {
        return "(" + std::to_string(pixel(x, y, 0)) + ", " + std::to_string(pixel(x, y, 1)) + ", " + std::to_string(pixel(x, y, 2)) + ", " +
               std::to_string(pixel(x, y, 3)) + ")";
    };
    // Background = the clear colour (linear, no colour correction); the red cube covers the centre.
    CHECK_MSG(std::abs(pixel(1, 1, 1) - 0.25f) < 0.01f && std::abs(pixel(1, 1, 2) - 0.5f) < 0.01f && pixel(1, 1, 3) > 0.99f, "corner " + describe(1, 1));
    CHECK_MSG(pixel(32, 32, 0) > 0.05f && pixel(32, 32, 0) > 4.0f * pixel(32, 32, 1) && pixel(32, 32, 3) > 0.99f, "centre " + describe(32, 32));
    // Rows run top to bottom: the marker cube above the origin covers row 14, its mirror row 49 is background.
    CHECK_MSG(pixel(32, 14, 0) > 4.0f * pixel(32, 14, 1), "marker row " + describe(32, 14));
    CHECK_MSG(std::abs(pixel(32, 49, 1) - 0.25f) < 0.01f, "mirrored row " + describe(32, 49));
    CHECK_STATUS(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), 16), PV3D_E_BUFFER_TOO_SMALL);

    pv3d_pick_result hit{};
    const std::vector<std::string> picked =
        TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_pick(storm, size, size, 32, 32, view, projection, kDefaultTime, &hit, t, c, r); });
    CHECK_MSG(hit.hit == 1 && picked[0] == "/Cube", picked.empty() ? std::string("no text") : picked[0]);
    CHECK_NEAR(hit.world_position[2], 1.0, 0.05);
    pv3d_pick_result miss{};
    TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_pick(storm, size, size, 1, 1, view, projection, kDefaultTime, &miss, t, c, r); });
    CHECK(miss.hit == 0);

    // Closing the stage releases its renderers.
    stage.Reset();
    CHECK_STATUS(pv3d_storm_destroy(storm), PV3D_E_INVALID_HANDLE);
}


PV3D_TEST(storm, environment_map_lights_the_scene)
{
    pv3d_storm_caps caps{};
    const std::vector<std::string> reason = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_probe(&caps, t, c, r); });
    if (caps.available == 0)
    {
        SKIP_TEST("Storm is unavailable on this machine: " + reason[0]);
    }
    // A Radiance map with a bright upper and a dark lower half (flat RGBE scanlines).
    const auto writeMap = [](const std::filesystem::path& path, unsigned char red, unsigned char blue) {
        std::string hdr = "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 64 +X 128\n";
        for (int y = 0; y < 64; ++y)
        {
            for (int x = 0; x < 128; ++x)
            {
                const unsigned char texel[4] = {red, 128, blue, static_cast<unsigned char>(y < 32 ? 130 : 0)};
                hdr.append(reinterpret_cast<const char*>(texel), 4);
            }
        }
        WriteFile(path, hdr);
    };
    writeMap(Work("env-red.hdr"), 255, 128);
    writeMap(Work("env-blue.hdr"), 128, 255);
    // A grey ball whose up axis is the stage's: the pole of the map has to follow it.
    for (const char* axis : {"Y", "Z"})
    {
        const std::filesystem::path file = Work(std::string("storm-env-") + axis + ".usda");
        WriteFile(file, std::string("#usda 1.0\n(\n    upAxis = \"") + axis +
                            "\"\n)\ndef Sphere \"Ball\"\n{\n    double radius = 2\n    color3f[] primvars:displayColor = [(0.5, 0.5, 0.5)]\n}\n");
        Stage stage;
        OpenStage(stage, file);
        pv3d_storm storm = 0;
        CHECK_OK(pv3d_storm_create(stage, &storm));
        double view[16];
        double projection[16];
        StormCamera(view, projection);
        if (*axis == 'Z')
        {
            // Look along +Y with +Z up, so that the picture is the same as on the Y-up stage.
            const double v[16] = {1, 0, 0, 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 0, -10, 1};
            std::copy(v, v + 16, view);
        }
        pv3d_storm_settings settings{};
        settings.enable_lighting = 1;
        settings.enable_scene_materials = 1;
        settings.clear_color[1] = 0.25f;
        settings.clear_color[3] = 1.0f;
        constexpr int size = 64;
        std::vector<uint16_t> pixels(size * size * 4);
        const auto pixel = [&](int x, int y, int c) { return HalfToFloat(pixels[(static_cast<size_t>(y) * size + x) * 4 + c]); };
        const auto describe = [&](int x, int y) {
            return std::string(axis) + " (" + std::to_string(pixel(x, y, 0)) + ", " + std::to_string(pixel(x, y, 1)) + ", " + std::to_string(pixel(x, y, 2)) + ")";
        };
        const std::string red = U8(Work("env-red.hdr"));
        const std::string blue = U8(Work("env-blue.hdr"));
        settings.environment_map = red.c_str();
        CHECK_OK(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), pixels.size()));
        const float top = pixel(32, 23, 0);
        CHECK_MSG(top > 0.2f && top > 1.4f * pixel(32, 23, 2), "red map, top " + describe(32, 23));
        CHECK_MSG(top > 2.0f * pixel(32, 41, 0), "red map, bottom " + describe(32, 41) + " against top " + describe(32, 23));
        // The dome lights the scene but never paints the background.
        CHECK_MSG(pixel(1, 1, 0) < 0.01f && std::abs(pixel(1, 1, 1) - 0.25f) < 0.01f, "background " + describe(1, 1));
        settings.environment_map = blue.c_str();
        CHECK_OK(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), pixels.size()));
        CHECK_MSG(pixel(32, 23, 2) > 1.4f * pixel(32, 23, 0), "blue map, top " + describe(32, 23));
        // The key light alone: irradiance pi on a surface facing it gives the surface its own colour (a bit less: Fresnel).
        settings.environment_map = nullptr;
        settings.key_light_direction[2] = 1.0f;
        settings.key_light_irradiance[0] = 3.14159265f;
        CHECK_OK(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), pixels.size()));
        CHECK_MSG(pixel(32, 32, 0) > 0.42f && pixel(32, 32, 0) < 0.6f && pixel(32, 32, 2) < 0.01f, "key light, centre " + describe(32, 32));
        CHECK_MSG(pixel(32, 20, 0) < 0.8f * pixel(32, 32, 0), "key light, rim " + describe(32, 20));
        // From above in the space of the map, which is the stage's up axis.
        settings.key_light_direction[1] = 1.0f;
        settings.key_light_direction[2] = 0.0f;
        CHECK_OK(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), pixels.size()));
        CHECK_MSG(pixel(32, 23, 0) > 0.2f && pixel(32, 41, 0) < 0.02f, "key light from above, top " + describe(32, 23) + " bottom " + describe(32, 41));
        // Without an environment the head light is back.
        settings.key_light_irradiance[0] = 0.0f;
        CHECK_OK(pv3d_storm_render(storm, size, size, view, projection, kDefaultTime, &settings, pixels.data(), pixels.size()));
        CHECK_MSG(std::abs(pixel(32, 32, 0) - pixel(32, 32, 2)) < 0.02f && pixel(32, 32, 0) > 0.05f, "head light " + describe(32, 32));
        CHECK_OK(pv3d_storm_destroy(storm));
    }
}

PV3D_TEST(storm, shared_d3d12_texture)
{
    pv3d_storm_caps caps{};
    const std::vector<std::string> reason = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_probe(&caps, t, c, r); });
    if (caps.available == 0)
    {
        SKIP_TEST("Storm is unavailable on this machine: " + reason[0]);
    }
    WriteFile(Work("storm.usda"), kStormUsda);
    Stage stage;
    OpenStage(stage, Work("storm.usda"));
    pv3d_storm storm = 0;
    CHECK_OK(pv3d_storm_create(stage, &storm));
    double view[16];
    double projection[16];
    StormCamera(view, projection);
    pv3d_storm_settings settings{};
    settings.enable_lighting = 1;
    settings.enable_scene_materials = 1;
    settings.clear_color[1] = 0.25f;
    settings.clear_color[2] = 0.5f;
    settings.clear_color[3] = 1.0f;
    uint32_t luidLow = 0;
    int32_t luidHigh = 0;
    if (caps.shared_texture == 0)
    {
        CHECK_STATUS(pv3d_storm_adapter_luid(&luidLow, &luidHigh), PV3D_E_UNAVAILABLE);
        CHECK_STATUS(pv3d_storm_render_shared(storm, reinterpret_cast<void*>(1), 1, reinterpret_cast<void*>(1), 0, 1, 64, 64, view, projection, std::nan(""), &settings),
                     PV3D_E_UNAVAILABLE);
        SKIP_TEST("The OpenGL driver has no GL_EXT_memory_object_win32 / GL_EXT_semaphore_win32 (verified: UNAVAILABLE is reported).");
    }
    if (pv3d_storm_adapter_luid(&luidLow, &luidHigh) != PV3D_OK)
    {
        SKIP_TEST(std::string("The driver does not report its adapter LUID: ") + pv3d_last_error_utf8());
    }
    ComPtr<IDXGIFactory4> factory;
    CHECK(SUCCEEDED(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory))));
    ComPtr<IDXGIAdapter1> adapter;
    LUID luid{};
    luid.LowPart = luidLow;
    luid.HighPart = luidHigh;
    if (FAILED(factory->EnumAdapterByLuid(luid, IID_PPV_ARGS(&adapter))))
    {
        SKIP_TEST("DXGI does not list the OpenGL adapter.");
    }
    ComPtr<ID3D12Device> device;
    if (FAILED(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&device))))
    {
        SKIP_TEST("The OpenGL adapter has no D3D12 device.");
    }

    constexpr int size = 64;
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    desc.Width = size;
    desc.Height = size;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.Format = DXGI_FORMAT_R16G16B16A16_FLOAT;
    desc.SampleDesc.Count = 1;
    desc.Layout = D3D12_TEXTURE_LAYOUT_UNKNOWN;
    desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET | D3D12_RESOURCE_FLAG_ALLOW_SIMULTANEOUS_ACCESS;
    D3D12_HEAP_PROPERTIES defaultHeap{};
    defaultHeap.Type = D3D12_HEAP_TYPE_DEFAULT;
    ComPtr<ID3D12Resource> texture;
    CHECK(SUCCEEDED(device->CreateCommittedResource(&defaultHeap, D3D12_HEAP_FLAG_SHARED, &desc, D3D12_RESOURCE_STATE_COMMON, nullptr, IID_PPV_ARGS(&texture))));
    const uint64_t textureBytes = device->GetResourceAllocationInfo(0, 1, &desc).SizeInBytes;
    ComPtr<ID3D12Fence> fence;
    CHECK(SUCCEEDED(device->CreateFence(0, D3D12_FENCE_FLAG_SHARED, IID_PPV_ARGS(&fence))));
    HandleCloser textureHandle;
    HandleCloser fenceHandle;
    CHECK(SUCCEEDED(device->CreateSharedHandle(texture.Get(), nullptr, GENERIC_ALL, nullptr, &textureHandle.handle)));
    CHECK(SUCCEEDED(device->CreateSharedHandle(fence.Get(), nullptr, GENERIC_ALL, nullptr, &fenceHandle.handle)));

    D3D12_COMMAND_QUEUE_DESC queueDesc{};
    queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    ComPtr<ID3D12CommandQueue> queue;
    CHECK(SUCCEEDED(device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&queue))));
    CHECK(SUCCEEDED(queue->Signal(fence.Get(), 1)));

    // GL waits for 1, renders, signals 2; a second frame reuses the cached imports (waits 2, signals 3).
    CHECK_OK(pv3d_storm_render_shared(storm, textureHandle.handle, textureBytes, fenceHandle.handle, 1, 2, size, size, view, projection, std::nan(""), &settings));
    CHECK_OK(pv3d_storm_render_shared(storm, textureHandle.handle, textureBytes, fenceHandle.handle, 2, 3, size, size, view, projection, std::nan(""), &settings));
    WaitForFence(fence.Get(), 3);

    D3D12_PLACED_SUBRESOURCE_FOOTPRINT footprint{};
    UINT rows = 0;
    UINT64 rowBytes = 0;
    UINT64 totalBytes = 0;
    device->GetCopyableFootprints(&desc, 0, 1, 0, &footprint, &rows, &rowBytes, &totalBytes);
    D3D12_HEAP_PROPERTIES readbackHeap{};
    readbackHeap.Type = D3D12_HEAP_TYPE_READBACK;
    D3D12_RESOURCE_DESC bufferDesc{};
    bufferDesc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    bufferDesc.Width = totalBytes;
    bufferDesc.Height = 1;
    bufferDesc.DepthOrArraySize = 1;
    bufferDesc.MipLevels = 1;
    bufferDesc.SampleDesc.Count = 1;
    bufferDesc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    ComPtr<ID3D12Resource> readback;
    CHECK(SUCCEEDED(device->CreateCommittedResource(&readbackHeap, D3D12_HEAP_FLAG_NONE, &bufferDesc, D3D12_RESOURCE_STATE_COPY_DEST, nullptr, IID_PPV_ARGS(&readback))));
    ComPtr<ID3D12CommandAllocator> allocator;
    CHECK(SUCCEEDED(device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator))));
    ComPtr<ID3D12GraphicsCommandList> list;
    CHECK(SUCCEEDED(device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator.Get(), nullptr, IID_PPV_ARGS(&list))));
    D3D12_TEXTURE_COPY_LOCATION destination{};
    destination.pResource = readback.Get();
    destination.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
    destination.PlacedFootprint = footprint;
    D3D12_TEXTURE_COPY_LOCATION source{};
    source.pResource = texture.Get();
    source.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
    source.SubresourceIndex = 0;
    list->CopyTextureRegion(&destination, 0, 0, 0, &source, nullptr); // COMMON is implicitly promoted to COPY_SOURCE
    CHECK(SUCCEEDED(list->Close()));
    ID3D12CommandList* lists[] = {list.Get()};
    queue->ExecuteCommandLists(1, lists);
    CHECK(SUCCEEDED(queue->Signal(fence.Get(), 4)));
    WaitForFence(fence.Get(), 4);
    void* mapped = nullptr;
    const D3D12_RANGE readRange{0, static_cast<SIZE_T>(totalBytes)};
    CHECK(SUCCEEDED(readback->Map(0, &readRange, &mapped)));
    const auto* bytes = static_cast<const uint8_t*>(mapped);
    const auto pixel = [&](int x, int y, int c) {
        uint16_t half = 0;
        std::memcpy(&half, bytes + footprint.Offset + static_cast<size_t>(y) * footprint.Footprint.RowPitch + (static_cast<size_t>(x) * 4 + c) * 2, 2);
        return HalfToFloat(half);
    };
    const float corner[4] = {pixel(1, 1, 0), pixel(1, 1, 1), pixel(1, 1, 2), pixel(1, 1, 3)};
    const float centre[4] = {pixel(32, 32, 0), pixel(32, 32, 1), pixel(32, 32, 2), pixel(32, 32, 3)};
    const float marker[4] = {pixel(32, 14, 0), pixel(32, 14, 1), pixel(32, 14, 2), pixel(32, 14, 3)};
    const float mirrored[4] = {pixel(32, 49, 0), pixel(32, 49, 1), pixel(32, 49, 2), pixel(32, 49, 3)};
    const D3D12_RANGE noWrite{0, 0};
    readback->Unmap(0, &noWrite);
    const auto describe = [](const float* p) {
        return "(" + std::to_string(p[0]) + ", " + std::to_string(p[1]) + ", " + std::to_string(p[2]) + ", " + std::to_string(p[3]) + ")";
    };
    CHECK_MSG(std::abs(corner[1] - 0.25f) < 0.01f && std::abs(corner[2] - 0.5f) < 0.01f && corner[3] > 0.99f, "corner " + describe(corner));
    CHECK_MSG(centre[0] > 0.05f && centre[0] > 4.0f * centre[1] && centre[3] > 0.99f, "centre " + describe(centre));
    CHECK_MSG(marker[0] > 4.0f * marker[1], "marker row " + describe(marker)); // D3D12 rows run top to bottom
    CHECK_MSG(std::abs(mirrored[1] - 0.25f) < 0.01f, "mirrored row " + describe(mirrored));
    CHECK_OK(pv3d_storm_destroy(storm));
}

// =====================================================================================================================

int main(int argc, char** argv)
{
    std::string group;
    std::filesystem::path work = std::filesystem::temp_directory_path() / "pv3d-tests";
    for (int i = 1; i + 1 < argc; i += 2)
    {
        const std::string key = argv[i];
        if (key == "--group")
        {
            group = argv[i + 1];
        }
        else if (key == "--work")
        {
            const std::string value = argv[i + 1];
            work = std::filesystem::path(std::u8string(value.begin(), value.end()));
        }
    }
    std::error_code ec;
    std::filesystem::remove_all(work, ec);
    std::filesystem::create_directories(work, ec);
    WorkDir() = std::filesystem::absolute(work);
    const pv3d_status init = pv3d_init(nullptr);
    if (init != PV3D_OK)
    {
        std::printf("pv3d_init failed: %s\n", StatusText(init).c_str());
        return 1;
    }
    int passed = 0;
    int failed = 0;
    int skipped = 0;
    for (const TestCase& test : Registry())
    {
        if (!group.empty() && group != test.group)
        {
            continue;
        }
        try
        {
            test.body();
            ++passed;
            std::printf("[PASS] %s.%s\n", test.group, test.name);
        }
        catch (const Skip& skip)
        {
            ++skipped;
            std::printf("[SKIP] %s.%s: %s\n", test.group, test.name, skip.what());
        }
        catch (const std::exception& ex)
        {
            ++failed;
            std::printf("[FAIL] %s.%s: %s\n", test.group, test.name, ex.what());
        }
        std::fflush(stdout);
    }
    std::printf("%d passed, %d failed, %d skipped\n", passed, failed, skipped);
    if (failed > 0 || passed + skipped == 0)
    {
        return 1;
    }
    return passed == 0 ? 77 : 0;
}
