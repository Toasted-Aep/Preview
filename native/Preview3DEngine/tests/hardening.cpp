// Hardening tests: the asset guard against path tricks (observed with named pipe listeners, so nothing leaves the
// machine), crash- and conflict-safe saving, computed normals, extreme VDB grids and corrupted documents.
#include "fixtures.h"

#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <windows.h>

#include <atomic>
#include <map>
#include <memory>
#include <mutex>
#include <random>
#include <thread>

/// Writes a FloatGrid with two active voxels at (low, low, low) and (high, high, high) (vdb_fixture.cpp).
void WriteTwoVoxelVdb(const std::filesystem::path& path, int low, int high);

using namespace pv3dtest;

namespace
{
const double kNow = std::nan("");

bool Allowed(const std::string& path)
{
    int32_t result = -1;
    CHECK_OK(pv3d_asset_path_allowed(path.c_str(), &result));
    return result == 1;
}

/// A named pipe that records whether anybody opened it. Device and UNC asset paths can reach \\.\pipe, so a contacted
/// pipe proves that the guard let such a path through to the file system.
class PipeProbe
{
public:
    explicit PipeProbe(const std::string& name) : name_("pv3d-guard-" + std::to_string(GetCurrentProcessId()) + "-" + name)
    {
        const std::string full = "\\\\.\\pipe\\" + name_;
        pipe_ = CreateNamedPipeA(full.c_str(), PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED, PIPE_TYPE_BYTE, 4, 512, 512, 0, nullptr);
        CHECK(pipe_ != INVALID_HANDLE_VALUE);
        event_ = CreateEventW(nullptr, TRUE, FALSE, nullptr);
        overlapped_.hEvent = event_;
        if (!ConnectNamedPipe(pipe_, &overlapped_) && GetLastError() == ERROR_PIPE_CONNECTED)
        {
            SetEvent(event_);
        }
    }
    ~PipeProbe()
    {
        CancelIo(pipe_);
        CloseHandle(pipe_);
        CloseHandle(event_);
    }
    PipeProbe(const PipeProbe&) = delete;
    PipeProbe& operator=(const PipeProbe&) = delete;

    const std::string& Name() const { return name_; }
    bool Contacted() const { return WaitForSingleObject(event_, 0) == WAIT_OBJECT_0; }

private:
    std::string name_;
    HANDLE pipe_ = INVALID_HANDLE_VALUE;
    HANDLE event_ = nullptr;
    OVERLAPPED overlapped_{};
};

using PipeMap = std::map<std::string, std::unique_ptr<PipeProbe>>;

/// A document that names `prefix`<pipe> in every kind of asset path.
std::string GuardDocument(const std::string& prefix, const PipeMap& pipes)
{
    const auto at = [&](const char* key) { return prefix + pipes.at(key)->Name(); };
    std::string udim = at("udim.1001.png");
    udim = udim.substr(0, udim.size() - 8) + "<UDIM>.png";
    return "#usda 1.0\n(\n    defaultPrim = \"Root\"\n    startTimeCode = 0\n    endTimeCode = 4\n    subLayers = [@" + at("sublayer.usda") +
           "@]\n)\ndef Xform \"Root\"\n{\n    def \"Ref\" (\n        prepend references = @" + at("reference.usda") +
           "@\n    )\n    {\n    }\n    def \"Pay\" (\n        prepend payload = @" + at("payload.usda") +
           "@\n    )\n    {\n    }\n    def \"Clip\" (\n        clips = {\n            dictionary default = {\n                asset[] assetPaths = [@" +
           at("clip.usda") + "@]\n                asset manifestAssetPath = @" + at("manifest.usda") + R"(@
                double2[] active = [(0, 0)]
                double2[] times = [(0, 0), (4, 4)]
                string primPath = "/A"
            }
        }
    )
    {
        double x
    }
    def Mesh "Quad" (
        prepend apiSchemas = ["MaterialBindingAPI"]
    )
    {
        int[] faceVertexCounts = [4]
        int[] faceVertexIndices = [0, 1, 2, 3]
        point3f[] points = [(-1, -1, 0), (1, -1, 0), (1, 1, 0), (-1, 1, 0)]
        texCoord2f[] primvars:st = [(0, 0), (1, 0), (1, 1), (0, 1)] (
            interpolation = "vertex"
        )
        uniform token subdivisionScheme = "none"
        rel material:binding = </Root/Mat>
    }
    def Material "Mat"
    {
        token outputs:surface.connect = </Root/Mat/Surface.outputs:surface>
        def Shader "Surface"
        {
            uniform token info:id = "UsdPreviewSurface"
            color3f inputs:diffuseColor.connect = </Root/Mat/Tex.outputs:rgb>
            color3f inputs:emissiveColor.connect = </Root/Mat/Udim.outputs:rgb>
            token outputs:surface
        }
        def Shader "Reader"
        {
            uniform token info:id = "UsdPrimvarReader_float2"
            string inputs:varname = "st"
            float2 outputs:result
        }
        def Shader "Tex"
        {
            uniform token info:id = "UsdUVTexture"
            float2 inputs:st.connect = </Root/Mat/Reader.outputs:result>
            float3 outputs:rgb
            asset inputs:file = @)" +
           at("texture.png") + R"(@
        }
        def Shader "Udim"
        {
            uniform token info:id = "UsdUVTexture"
            float2 inputs:st.connect = </Root/Mat/Reader.outputs:result>
            float3 outputs:rgb
            asset inputs:file = @)" +
           udim + R"(@
        }
    }
    def Volume "Smoke"
    {
        rel field:density = </Root/Smoke/density>
        def OpenVDBAsset "density"
        {
            token fieldName = "density"
            asset filePath = @)" +
           at("volume.vdb") + "@\n        }\n    }\n}\n";
}

void WriteCloudDocument(const std::filesystem::path& path)
{
    std::string points;
    for (int i = 0; i < 4096; ++i)
    {
        points += (i == 0 ? "(" : ", (") + std::to_string(i % 97) + ", " + std::to_string(i % 13) + ", " + std::to_string(i) + ")";
    }
    WriteFile(path, "#usda 1.0\n(\n    defaultPrim = \"Root\"\n)\ndef Xform \"Root\"\n{\n    double3 xformOp:translate = (1, 2, 3)\n"
                    "    uniform token[] xformOpOrder = [\"xformOp:translate\"]\n    def Points \"Cloud\"\n    {\n        point3f[] points = [" +
                        points + "]\n    }\n}\n");
}

/// Exports the point cloud document as a crate at `path` (.usdc or .usd).
void WriteCrate(const std::filesystem::path& path)
{
    const std::filesystem::path text = Work("crate-source.usda");
    WriteCloudDocument(text);
    Stage stage;
    OpenStage(stage, text);
    CHECK_OK(pv3d_stage_export(stage, U8(path).c_str(), path.extension() == ".usd" ? PV3D_FORMAT_USD : PV3D_FORMAT_USDC, 0));
    CHECK(ReadFile(path).rfind("PXR-USDC", 0) == 0);
}

pv3d_status Move(pv3d_stage stage, double x)
{
    pv3d_xform value{};
    uint32_t flags = 0;
    CHECK_OK(pv3d_xform_get(stage, "/Root", kNow, &value, &flags));
    value.translate[0] = x;
    return pv3d_xform_set(stage, "/Root", kNow, &value, nullptr, nullptr);
}

/// Reads the position back from a copy: OpenUSD shares one layer between all stages that open the same path.
double PositionX(const std::filesystem::path& path)
{
    static int counter = 0;
    const std::filesystem::path copy = Work("readback" + std::to_string(counter++) + path.extension().string());
    std::filesystem::copy_file(path, copy);
    Stage stage;
    OpenStage(stage, copy);
    pv3d_xform value{};
    uint32_t flags = 0;
    CHECK_OK(pv3d_xform_get(stage, "/Root", kNow, &value, &flags));
    Extraction extraction(stage);
    CHECK(extraction.Counts().point_count == 4096); // the arrays are readable, not only the structure
    return value.translate[0];
}

float Dot(const float* a, const float* b)
{
    return a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
}

// ---- corrupted documents ----------------------------------------------------------------------------------------------

std::filesystem::path CheckProgram()
{
    wchar_t buffer[MAX_PATH] = {};
    GetModuleFileNameW(nullptr, buffer, MAX_PATH);
    return std::filesystem::path(buffer).parent_path() / L"Preview3DEngineCheck.exe";
}

enum class Verdict
{
    Safe,
    Damaged,
    OutOfMemory,
    Hung,
};

/// Runs the check program the way the App does: it limits its own memory and time.
Verdict CheckDocument(const std::filesystem::path& document, unsigned seconds)
{
    std::wstring command = L"\"" + CheckProgram().native() + L"\" \"" + document.native() + L"\" 4096 " + std::to_wstring(seconds);
    STARTUPINFOW startup{};
    startup.cb = sizeof(startup);
    PROCESS_INFORMATION process{};
    CHECK(CreateProcessW(nullptr, command.data(), nullptr, nullptr, FALSE, CREATE_NO_WINDOW, nullptr, nullptr, &startup, &process));
    const bool ended = WaitForSingleObject(process.hProcess, (seconds + 60) * 1000) == WAIT_OBJECT_0;
    DWORD exitCode = 1;
    GetExitCodeProcess(process.hProcess, &exitCode);
    if (!ended)
    {
        TerminateProcess(process.hProcess, 1);
    }
    CloseHandle(process.hThread);
    CloseHandle(process.hProcess);
    CHECK_MSG(ended, "the check program ignored its time limit");
    return exitCode == 0 ? Verdict::Safe : exitCode == 5 ? Verdict::Hung : exitCode == 4 ? Verdict::OutOfMemory : Verdict::Damaged;
}
} // namespace

// =====================================================================================================================
// guard
// =====================================================================================================================

PV3D_TEST(guard, prefixed_and_escaping_paths_are_refused)
{
    // Win32 lets ".." remove the drive of a \\?\ path: these all leave the local drives.
    for (const char* path :
         {"//?/C:/../UNC/server/share/x.png", "\\\\?\\C:\\..\\UNC\\server\\share\\x.png", "//?/C:/../GLOBALROOT/Device/Mup/server/share/x.png", "//?/C:/../pipe/x",
          "/??/C:/../UNC/server/share/x.png", "\\??\\UNC\\server\\share\\x.png", "//?/GLOBALROOT/Device/x", "//?/pipe/x", "//./pipe/x", "//./C:/x.png",
          "//?/unc/server/share/x.png", "//server/share/../../other/share/x.png", "//server/../other/share/x.png", "//./../server/x.png", "\\/server/share/x.png",
          " //server/share/x.png", "//?/C:/../UNC/server/share/pack.usdz[x.png]", "//server/share/a.usdz[b.usdz[c.png]]", "con", "C:/models/nul", "COM1"})
    {
        CHECK_MSG(!Allowed(path), path);
    }
    for (const char* path : {"//?/C:/models/a.png", "C:/models/../textures/a.png", "C:/../../models/a.png", "../textures/a.png", "a/../../b.png", "/models/a.png",
                             "C:/models/a[1].png", "C:/models/console.png", "C:/models/v[2].usdz[tex/a.png]"})
    {
        CHECK_MSG(Allowed(path), path);
    }
    // A share is allowed as a whole folder tree only; ".." never climbs above it, in any spelling.
    CHECK_OK(pv3d_set_asset_policy("//server/share", PV3D_POLICY_DEFAULT));
    CHECK(Allowed("//server/share/tex/../a.png"));
    CHECK(Allowed("//?/UNC/server/share/a.png"));
    CHECK(!Allowed("//server/share/a/../../../evil/s/t.png"));
    CHECK(!Allowed("//server/share2/a.png"));
    CHECK(!Allowed("//server/share/x[/../../../../evil/s/t.png"));
    CHECK(!Allowed("//?/UNC/server/share/../../evil/s/t.png"));
    CHECK_OK(pv3d_set_asset_policy(nullptr, PV3D_POLICY_DEFAULT));
}

PV3D_TEST(guard, no_entry_point_contacts_a_device_or_share)
{
    {
        // The probe itself works.
        PipeProbe control("control");
        const HANDLE client = CreateFileA(("\\\\.\\pipe\\" + control.Name()).c_str(), GENERIC_READ, 0, nullptr, OPEN_EXISTING, 0, nullptr);
        CHECK(client != INVALID_HANDLE_VALUE);
        CloseHandle(client);
        CHECK(control.Contacted());
    }
    pv3d_storm_caps caps{};
    TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_storm_probe(&caps, t, c, r); });
    int variant = 0;
    for (const std::string prefix : {"//?/C:/../pipe/", "//?/C:/../UNC/localhost/pipe/", "//localhost/pipe/", "//./pipe/", "a/../../../../../../../../../../localhost/pipe/"})
    {
        PipeMap pipes;
        for (const char* key : {"sublayer.usda", "reference.usda", "payload.usda", "clip.usda", "manifest.usda", "texture.png", "udim.1001.png", "volume.vdb"})
        {
            pipes.emplace(key, std::make_unique<PipeProbe>(std::to_string(variant) + "-" + key));
        }
        const std::string stem = "variant" + std::to_string(variant++);
        const std::filesystem::path document = Work(stem + ".usda");
        WriteFile(document, GuardDocument(prefix, pipes));
        const auto check = [&](const std::string& step) {
            for (const auto& [key, pipe] : pipes)
            {
                CHECK_MSG(!pipe->Contacted(), prefix + " reached " + key + " during " + step);
            }
        };
        Stage stage;
        OpenStage(stage, document);
        check("open");
        for (const double time : {kNow, 2.0})
        {
            pv3d_extraction extraction = 0;
            if (pv3d_extract_begin(stage, time, 1, 0, nullptr, 0, 0, &extraction, nullptr) == PV3D_OK)
            {
                pv3d_volume_info volume{};
                uint32_t required = 0;
                (void)pv3d_extract_volume_info(extraction, 0, 0, &volume, nullptr, 0, &required);
                pv3d_extract_end(extraction);
            }
        }
        check("extract");
        if (caps.available != 0)
        {
            pv3d_storm storm = 0;
            CHECK_OK(pv3d_storm_create(stage, &storm));
            const double view[16] = {1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, -5, 1};
            const double projection[16] = {2, 0, 0, 0, 0, 2, 0, 0, 0, 0, -1.02, -1, 0, 0, -0.202, 0};
            pv3d_storm_settings settings{};
            settings.enable_lighting = 1;
            settings.enable_scene_materials = 1;
            std::vector<uint16_t> pixels(32 * 32 * 4);
            CHECK_OK(pv3d_storm_render(storm, 32, 32, view, projection, kNow, &settings, pixels.data(), pixels.size()));
            CHECK_OK(pv3d_storm_destroy(storm));
            check("Storm rendering");
        }
        for (const uint32_t flags : {0u, PV3D_EXPORT_FLATTEN, PV3D_EXPORT_COMPRESS_TEXTURES, PV3D_EXPORT_FLATTEN | PV3D_EXPORT_COMPRESS_TEXTURES,
                                     PV3D_EXPORT_FLATTEN | PV3D_EXPORT_COMPRESS_TEXTURES | PV3D_EXPORT_COMPRESS_GEOMETRY})
        {
            (void)pv3d_stage_export(stage, U8(Work(stem + "-out.usdz")).c_str(), PV3D_FORMAT_USDZ, flags);
            check("USDZ export with flags " + std::to_string(flags));
            (void)pv3d_stage_export(stage, U8(Work(stem + "-out.usdc")).c_str(), PV3D_FORMAT_USDC, flags & PV3D_EXPORT_FLATTEN);
            check("USDC export with flags " + std::to_string(flags));
        }
    }
}

PV3D_TEST(guard, link_to_a_share_is_not_followed)
{
    WriteFile(Work("links/real/part.usda"), "#usda 1.0\n(\n    defaultPrim = \"P\"\n)\ndef Xform \"P\"\n{\n}\n");
    WriteFile(Work("links/root.usda"), "#usda 1.0\ndef \"Local\" (\n    prepend references = @./local/part.usda@\n)\n{\n}\n"
                                       "def \"Remote\" (\n    prepend references = @./remote/part.usda@\n)\n{\n}\n");
    std::error_code ec;
    std::filesystem::create_directory_symlink(Work("links/real"), Work("links/local"), ec);
    if (ec)
    {
        SKIP_TEST("creating symbolic links needs Developer Mode or administrator rights");
    }
    std::filesystem::create_directory_symlink(L"\\\\pv3d-guard-test.invalid\\share", Work("links/remote"), ec);
    CHECK(!ec);
    Stage stage;
    OpenStage(stage, Work("links/root.usda"));
    const std::vector<std::string> warnings = PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_stage_warnings(stage, b, c, r, n); });
    CHECK_MSG(!warnings.empty() && warnings[0].find("Skipped 1 external reference ") != std::string::npos, warnings.empty() ? std::string("no warnings") : warnings[0]);
    pv3d_prim_info info{};
    const std::vector<std::string> local = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_prim_get_info(stage, "/Local", kNow, &info, t, c, r); });
    CHECK(local[1] == "Xform"); // the link to a local folder still works
}

PV3D_TEST(guard, documents_on_different_threads_keep_their_own_warnings)
{
    WriteFile(Work("one.usda"), "#usda 1.0\ndef \"A\" (references = @http://pv3d-guard-test.invalid/a.usda@) {}\n");
    WriteFile(Work("none.usda"), "#usda 1.0\ndef \"A\" {}\n");
    const auto count = [](const std::filesystem::path& path, const char* expected, std::atomic<int>& wrong) {
        for (int i = 0; i < 100; ++i)
        {
            Stage stage;
            OpenStage(stage, path);
            const std::vector<std::string> warnings = StageWarnings(stage);
            wrong += expected == nullptr ? (warnings.empty() ? 0 : 1) : (AnyContains(warnings, expected) ? 0 : 1);
        }
    };
    std::atomic<int> wrong = 0;
    std::thread other(count, Work("none.usda"), nullptr, std::ref(wrong));
    count(Work("one.usda"), "Skipped 1 external reference ", wrong);
    other.join();
    CHECK_MSG(wrong == 0, std::to_string(wrong) + " of 200 documents lost their warnings or got foreign ones");
}

PV3D_TEST(guard, layer_budget_stops_the_load)
{
    std::string layers;
    for (int i = 0; i < 2050; ++i)
    {
        const std::string name = "l" + std::to_string(i) + ".usda";
        WriteFile(Work("budget/" + name), "#usda 1.0\n");
        layers += (i == 0 ? "@./" : ", @./") + name + "@";
    }
    WriteFile(Work("budget/root.usda"), "#usda 1.0\n(\n    subLayers = [" + layers + "]\n)\n");
    Stage stage;
    CHECK_STATUS(pv3d_stage_open(U8(Work("budget/root.usda")).c_str(), PV3D_LOAD_ALL, stage.Out()), PV3D_E_BUDGET);
}

// =====================================================================================================================
// save
// =====================================================================================================================

PV3D_TEST(save, crate_is_replaced_not_rewritten)
{
    for (const char* name : {"plain.usdc", "either.usd"})
    {
        const std::filesystem::path path = Work(name);
        WriteCrate(path);
        // A second hard link keeps the old file content: an in-place rewrite would change it too.
        const std::filesystem::path link = Work(std::string(name) + ".link");
        std::filesystem::create_hard_link(path, link);
        const std::string before = ReadFile(path);
        Stage stage;
        OpenStage(stage, path);
        pv3d_stage_info info{};
        CHECK_OK(pv3d_stage_get_info(stage, &info));
        CHECK(info.source_format == PV3D_FORMAT_USDC);
        for (const double x : {5.0, 6.0}) // the second save starts from the reloaded layer
        {
            CHECK_OK(Move(stage, x));
            CHECK_OK(pv3d_stage_save(stage));
            CHECK_OK(pv3d_stage_get_info(stage, &info));
            CHECK((info.flags & PV3D_STAGE_DIRTY) == 0);
            CHECK_NEAR(PositionX(path), x, 0);
        }
        CHECK(ReadFile(link) == before);
        CHECK(ReadFile(path).rfind("PXR-USDC", 0) == 0);
    }
}

PV3D_TEST(save, a_file_changed_by_another_program_is_a_conflict)
{
    const std::pair<const char*, uint32_t> documents[] = {{"doc.usdc", PV3D_FORMAT_USDC}, {"doc.usda", PV3D_FORMAT_USDA}, {"doc.usdz", PV3D_FORMAT_USDZ}};
    for (const auto& [name, format] : documents)
    {
        const std::filesystem::path path = Work(name);
        const std::filesystem::path text = Work("conflict-source.usda");
        WriteCloudDocument(text);
        Stage source;
        OpenStage(source, text);
        CHECK_OK(pv3d_stage_export(source, U8(path).c_str(), format, 0));
        Stage stage;
        OpenStage(stage, path);
        int32_t changed = -1;
        CHECK_OK(pv3d_stage_source_changed(stage, &changed));
        CHECK(changed == 0);
        CHECK_OK(Move(stage, 7));

        CHECK_OK(Move(source, 100)); // "another program" replaces the document with a different valid one
        CHECK_OK(pv3d_stage_export(source, U8(path).c_str(), format, 0));
        const std::string theirs = ReadFile(path);
        CHECK_OK(pv3d_stage_source_changed(stage, &changed));
        CHECK(changed == 1);
        CHECK_STATUS(pv3d_stage_save(stage), PV3D_E_CONFLICT);
        CHECK(ReadFile(path) == theirs);
        CHECK_NEAR(PositionX(path), 100, 0);

        CHECK_OK(pv3d_stage_accept_source(stage)); // the user chose to overwrite
        CHECK_OK(pv3d_stage_save(stage));
        CHECK_NEAR(PositionX(path), 7, 0);
    }
}

PV3D_TEST(save, a_failed_save_leaves_the_original)
{
    const std::filesystem::path path = Work("locked/locked.usdc");
    std::filesystem::create_directories(path.parent_path());
    WriteCrate(path);
    const std::string before = ReadFile(path);
    Stage stage;
    OpenStage(stage, path);
    CHECK_OK(Move(stage, 9));
    const HANDLE lock = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING, 0, nullptr); // no write, no delete sharing
    CHECK(lock != INVALID_HANDLE_VALUE);
    const pv3d_status status = pv3d_stage_save(stage);
    CloseHandle(lock);
    CHECK_MSG(status == PV3D_E_IO || status == PV3D_E_ACCESS_DENIED, StatusText(status));
    CHECK(ReadFile(path) == before);
    CHECK(std::distance(std::filesystem::directory_iterator(path.parent_path()), std::filesystem::directory_iterator()) == 1); // no temporary left behind
    CHECK_OK(pv3d_stage_save(stage)); // and it works once the file is free
    CHECK_NEAR(PositionX(path), 9, 0);
}

PV3D_TEST(save, named_streams_survive)
{
    const std::filesystem::path text = Work("marked-source.usda");
    WriteCloudDocument(text);
    Stage source;
    OpenStage(source, text);
    const std::pair<const char*, uint32_t> documents[] = {{"marked.usdc", PV3D_FORMAT_USDC}, {"marked.usda", PV3D_FORMAT_USDA}, {"marked.usdz", PV3D_FORMAT_USDZ}};
    for (const auto& [name, format] : documents)
    {
        const std::filesystem::path path = Work(name);
        CHECK_OK(pv3d_stage_export(source, U8(path).c_str(), format, 0));
        const std::filesystem::path stream = path.native() + L":Zone.Identifier";
        WriteFile(stream, "[ZoneTransfer]\r\nZoneId=3\r\n");
        Stage stage;
        OpenStage(stage, path);
        CHECK_OK(Move(stage, 3));
        CHECK_OK(pv3d_stage_save(stage));
        CHECK_MSG(ReadFile(stream).find("ZoneId=3") != std::string::npos, name);
        CHECK_NEAR(PositionX(path), 3, 0);
    }
}

PV3D_TEST(save, a_text_file_stays_text)
{
    for (const char* name : {"text.usda", "text.usd"})
    {
        const std::filesystem::path path = Work(name);
        WriteCloudDocument(path);
        Stage stage;
        OpenStage(stage, path);
        CHECK_OK(Move(stage, 4));
        CHECK_OK(pv3d_stage_save(stage));
        CHECK_MSG(ReadFile(path).rfind("#usda 1.0", 0) == 0, name);
        CHECK_OK(Move(stage, 5)); // the reloaded layer can be edited and saved again
        CHECK_OK(pv3d_stage_save(stage));
        CHECK_NEAR(PositionX(path), 5, 0);
    }
}

// =====================================================================================================================
// usdz: missing files
// =====================================================================================================================

PV3D_TEST(usdz, missing_files_are_left_out_and_reported)
{
    const auto material = [](const char* name, const char* texture) {
        const std::string path = std::string("/World/") + name;
        return "    def Material \"" + std::string(name) + "\"\n    {\n        token outputs:surface.connect = <" + path + "/S.outputs:surface>\n" +
               "        def Shader \"S\"\n        {\n            uniform token info:id = \"UsdPreviewSurface\"\n            color3f inputs:diffuseColor.connect = <" + path +
               "/T.outputs:rgb>\n            token outputs:surface\n        }\n        def Shader \"T\"\n        {\n            uniform token info:id = \"UsdUVTexture\"\n" +
               "            asset inputs:file = @" + texture + "@\n            float3 outputs:rgb\n        }\n    }\n";
    };
    WriteFile(Work("missing/here.png"), "not a picture, but a file");
    WriteFile(Work("missing/tile.1001.png"), "a tile");
    const std::string scene = "#usda 1.0\n(\n    defaultPrim = \"World\"\n)\ndef Xform \"World\"\n{\n    def Sphere \"Ball\"\n    {\n    }\n" + material("A", "./here.png") +
                              material("B", "./gone.png") + material("C", "./tile.<UDIM>.png") + material("D", "//localhost/pipe/pv3d-none.png") + "}\n";
    WriteFile(Work("missing/inner.usda"), scene);
    WriteFile(Work("missing/outer.usda"), "#usda 1.0\n(\n    defaultPrim = \"World\"\n)\ndef Xform \"World\" (\n    prepend references = @./inner.usda@\n)\n{\n}\n");
    for (const char* name : {"missing/inner.usda", "missing/outer.usda"})
    {
        for (const uint32_t flags : {0u, uint32_t{PV3D_EXPORT_FLATTEN}, uint32_t{PV3D_EXPORT_FLATTEN | PV3D_EXPORT_COMPRESS_TEXTURES}})
        {
            Stage stage;
            OpenStage(stage, Work(name));
            const std::filesystem::path package = Work("missing/out.usdz");
            CHECK_OK(pv3d_stage_export(stage, U8(package).c_str(), PV3D_FORMAT_USDZ, flags));
            const std::vector<std::string> warnings = StageWarnings(stage);
            CHECK_MSG(AnyContains(warnings, "Export left out 1 missing file: gone.png."), warnings.empty() ? std::string("no warnings") : warnings.back());
            const std::filesystem::path folder = Work("missing/unpacked");
            std::error_code ec;
            std::filesystem::remove_all(folder, ec);
            CHECK_OK(pv3d_usdz_unpack(U8(package).c_str(), U8(folder).c_str()));
            std::vector<std::string> members;
            for (const auto& item : std::filesystem::recursive_directory_iterator(folder))
            {
                members.push_back(U8(item.path().filename()));
            }
            CHECK(AnyContains(members, "here.png"));
            CHECK(AnyContains(members, "tile.1001.png"));
            Stage reopened;
            OpenStage(reopened, package);
            CHECK(!AnyContains(StageWarnings(reopened), "gone.png"));
        }
    }
}

// =====================================================================================================================
// extract: computed normals
// =====================================================================================================================

PV3D_TEST(extract, computed_normals_keep_hard_edges)
{
    WriteFile(Work("normals.usda"), R"(#usda 1.0
def Cylinder "Cylinder"
{
    uniform token axis = "Y"
    double radius = 1
    double height = 4
}
def Cone "Cone"
{
    uniform token axis = "Y"
    double radius = 1
    double height = 2
}
def Cube "Cube"
{
}
def Sphere "Sphere"
{
    double radius = 3
}
def Mesh "Faceted"
{
    uniform token subdivisionScheme = "none"
    int[] faceVertexCounts = [3, 3, 3, 3]
    int[] faceVertexIndices = [0, 2, 1, 0, 1, 3, 1, 2, 3, 0, 3, 2]
    point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1)]
}
def Mesh "Smooth"
{
    int[] faceVertexCounts = [3, 3, 3, 3]
    int[] faceVertexIndices = [0, 2, 1, 0, 1, 3, 1, 2, 3, 0, 3, 2]
    point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1)]
}
)");
    Stage stage;
    OpenStage(stage, Work("normals.usda"));
    Extraction extraction(stage);
    const auto mesh = [&](const char* path) { return GetMesh(extraction, FindMesh(extraction, extraction.Counts(), path)); };

    const MeshCopy cylinder = mesh("/Cylinder");
    int caps = 0;
    for (size_t v = 0; v < cylinder.normals.size(); v += 3)
    {
        const float* n = &cylinder.normals[v];
        const float* p = &cylinder.positions[v];
        CHECK_NEAR(Dot(n, n), 1.0, 1e-4);
        if (std::abs(n[1]) > 0.5f)
        {
            CHECK_NEAR(n[1], p[1] > 0 ? 1.0 : -1.0, 1e-5); // caps: parallel to the axis
            ++caps;
        }
        else
        {
            CHECK_NEAR(n[1], 0.0, 1e-5); // side: perpendicular to the axis, radial
            CHECK_NEAR(n[0], p[0], 1e-4);
            CHECK_NEAR(n[2], p[2], 1e-4);
        }
    }
    CHECK(caps == 96);

    const MeshCopy cone = mesh("/Cone");
    for (size_t v = 0; v < cone.normals.size(); v += 3)
    {
        const float* n = &cone.normals[v];
        if (n[1] > -0.5f)
        {
            CHECK_NEAR(n[1], 1.0 / std::sqrt(5.0), 1e-4); // the slope of radius 1 over height 2
        }
        else
        {
            CHECK_NEAR(n[1], -1.0, 1e-5);
        }
    }

    // Every triangle of the hard-edged shapes is lit with its own face normal, and winds towards it.
    for (const char* path : {"/Cube", "/Faceted"})
    {
        const MeshCopy hard = mesh(path);
        for (size_t t = 0; t < hard.indices.size(); t += 3)
        {
            const float* a = &hard.positions[hard.indices[t] * 3u];
            const float* b = &hard.positions[hard.indices[t + 1] * 3u];
            const float* c = &hard.positions[hard.indices[t + 2] * 3u];
            const float u[3] = {b[0] - a[0], b[1] - a[1], b[2] - a[2]};
            const float w[3] = {c[0] - a[0], c[1] - a[1], c[2] - a[2]};
            const float n[3] = {u[1] * w[2] - u[2] * w[1], u[2] * w[0] - u[0] * w[2], u[0] * w[1] - u[1] * w[0]};
            const float length = std::sqrt(Dot(n, n));
            for (size_t corner = 0; corner < 3; ++corner)
            {
                CHECK_NEAR(Dot(n, &hard.normals[hard.indices[t + corner] * 3u]) / length, 1.0, 1e-4);
            }
        }
    }
    CHECK(mesh("/Cube").info.vertex_count == 24);
    CHECK(mesh("/Faceted").info.vertex_count == 12);
    CHECK(mesh("/Smooth").info.vertex_count == 4); // a subdivision surface keeps averaged normals

    const MeshCopy sphere = mesh("/Sphere");
    for (size_t v = 0; v < sphere.normals.size(); v += 3)
    {
        CHECK_NEAR(Dot(&sphere.normals[v], &sphere.positions[v]), 3.0, 1e-3);
    }
}

PV3D_TEST(extract, damaged_subdivision_data_is_ignored)
{
    WriteFile(Work("creases.usda"), R"(#usda 1.0
def Mesh "BadCrease"
{
    int[] faceVertexCounts = [4]
    int[] faceVertexIndices = [0, 1, 2, 3]
    point3f[] points = [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)]
    int[] creaseIndices = [0, 1000000000, -7, 1]
    int[] creaseLengths = [4]
    float[] creaseSharpnesses = [2]
    int[] cornerIndices = [99999999]
    float[] cornerSharpnesses = [5]
}
def Mesh "Degenerate"
{
    int[] faceVertexCounts = [2, 0, 4]
    int[] faceVertexIndices = [0, 1, 0, 1, 2, 3]
    point3f[] points = [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)]
}
)");
    Stage stage;
    OpenStage(stage, Work("creases.usda"));
    Extraction extraction(stage, kNow, 2);
    CHECK(extraction.Counts().mesh_count == 2);
}

// =====================================================================================================================
// vdb
// =====================================================================================================================

PV3D_TEST(vdb, extreme_extents)
{
    WriteTwoVoxelVdb(Work("huge.vdb"), -2147483600, 2147483600);
    Stage stage;
    OpenStage(stage, Work("huge.vdb"));
    Extraction extraction(stage);
    pv3d_volume_info info{};
    uint32_t required = 0;
    CHECK_STATUS(pv3d_extract_volume_info(extraction, 0, 0, &info, nullptr, 0, &required), PV3D_E_BUDGET);

    WriteTwoVoxelVdb(Work("remote.vdb"), 2100000000, 2100001000); // far from the origin, but small
    Stage remote;
    OpenStage(remote, Work("remote.vdb"));
    Extraction remoteExtraction(remote);
    constexpr uint64_t budget = 64ull * 64 * 64;
    CHECK_OK(pv3d_extract_volume_info(remoteExtraction, 0, budget, &info, nullptr, 0, &required));
    CHECK(info.source_dims[0] == 1001 && info.downsample > 1);
    std::vector<float> density(static_cast<size_t>(info.dims[0]) * info.dims[1] * info.dims[2]);
    CHECK_OK(pv3d_extract_volume_data(remoteExtraction, 0, budget, density.data(), density.size(), nullptr, 0));
    CHECK(density.front() > 0.0f && density.back() > 0.0f);
}

// =====================================================================================================================
// fuzz: damaged documents never take the application down
// =====================================================================================================================

PV3D_TEST(fuzz, known_fatal_crates_fail_the_check)
{
    // Single damaged bytes that make OpenUSD's crate reader fault or loop forever (found by an exhaustive scan of this
    // very file), or ask for more memory than any PC has. Opened inside the application they would end it, or block its 3D
    // thread and drain the machine's memory.
    WriteFile(Work("fatal.usda"), kSkelUsda);
    {
        Stage stage;
        OpenStage(stage, Work("fatal.usda"));
        CHECK_OK(pv3d_stage_export(stage, U8(Work("fatal.usdc")).c_str(), PV3D_FORMAT_USDC, 0));
    }
    const std::string intact = ReadFile(Work("fatal.usdc"));
    CHECK(CheckDocument(Work("fatal.usdc"), 60) == Verdict::Safe);
    int damaged = 0;
    int outOfMemory = 0;
    int hung = 0;
    const std::pair<size_t, int> patches[] = {{0x58, 5}, {0x62, 93}, {0x7CC, 174}, {0x84, 84}, {0xB8, 186}, {0x55B, 181}, {0x615, 59}, {0x66A, 88}, {0x29D, 106}};
    for (const auto& [offset, value] : patches)
    {
        CHECK(offset < intact.size());
        std::string bytes = intact;
        bytes[offset] = static_cast<char>(value);
        const std::filesystem::path path = Work("fatal-" + std::to_string(offset) + ".usdc");
        WriteFile(path, bytes);
        const ULONGLONG started = GetTickCount64();
        const Verdict verdict = CheckDocument(path, 8);
        std::printf("  byte 0x%zX = %d: %s after %llu ms\n", offset, value,
                    verdict == Verdict::Safe ? "passed the check" : verdict == Verdict::Damaged ? "made the engine fail" : verdict == Verdict::OutOfMemory ? "asked for too much memory" : "never ended", GetTickCount64() - started);
        damaged += verdict == Verdict::Damaged ? 1 : 0;
        outOfMemory += verdict == Verdict::OutOfMemory ? 1 : 0;
        hung += verdict == Verdict::Hung ? 1 : 0;
    }
    CHECK_MSG(damaged > 0, "no damaged crate made the engine fail: the fault path is not exercised any more");
    CHECK_MSG(outOfMemory > 0, "no damaged crate asked for absurd memory: the memory limit is not exercised any more");
    CHECK(damaged + outOfMemory + hung == static_cast<int>(std::size(patches)));
    CHECK(CheckDocument(Work("fatal.usda"), 0) == Verdict::Safe); // 0 = no time limit
}

PV3D_TEST(fuzz, damaged_documents_are_contained)
{
    // Seeds: a skinned scene as text, crate and package, and a volume.
    WriteFile(Work("skel.usda"), kSkelUsda);
    {
        Stage stage;
        OpenStage(stage, Work("skel.usda"));
        CHECK_OK(pv3d_stage_export(stage, U8(Work("skel.usdc")).c_str(), PV3D_FORMAT_USDC, 0));
        CHECK_OK(pv3d_stage_export(stage, U8(Work("skel.usdz")).c_str(), PV3D_FORMAT_USDZ, 0));
    }
    const int32_t dims[3] = {8, 8, 8};
    const std::vector<float> density(512, 0.5f);
    const double origin[3] = {0, 0, 0};
    CHECK_OK(pv3d_vdb_write_dense(U8(Work("smoke.vdb")).c_str(), nullptr, dims, density.data(), 1.0, origin));

    struct Case
    {
        std::filesystem::path path;
        Verdict verdict = Verdict::Safe;
    };
    std::vector<Case> cases;
    std::mt19937 random(20261221);
    const std::pair<const char*, int> seeds[] = {{"skel.usdc", 60}, {"skel.usdz", 30}, {"skel.usda", 15}, {"smoke.vdb", 15}};
    for (const auto& [name, count] : seeds)
    {
        const std::string original = ReadFile(Work(name));
        for (int i = 0; i < count; ++i)
        {
            std::string damaged = original;
            for (int f = 0; f < (i % 3 == 2 ? 8 : 1); ++f)
            {
                damaged[random() % damaged.size()] = static_cast<char>(random() & 0xFF);
            }
            const std::filesystem::path path = Work("fuzz/" + std::to_string(i) + "-" + name);
            WriteFile(path, damaged);
            cases.push_back({path});
        }
    }
    CHECK(CheckDocument(Work("skel.usdc"), 60) == Verdict::Safe); // an intact document passes

    // Check them in parallel child processes, as the App does before it opens a document.
    std::atomic<size_t> next{0};
    std::vector<std::thread> workers;
    std::mutex failureMutex;
    std::string failure;
    for (int w = 0; w < 6; ++w)
    {
        workers.emplace_back([&] {
            for (size_t i = next++; i < cases.size(); i = next++)
            {
                try
                {
                    cases[i].verdict = CheckDocument(cases[i].path, 30);
                }
                catch (const std::exception& ex)
                {
                    std::lock_guard lock(failureMutex);
                    failure = ex.what();
                }
            }
        });
    }
    for (std::thread& worker : workers)
    {
        worker.join();
    }
    CHECK_MSG(failure.empty(), failure);

    // Whatever the check lets through must be safe in this process: open, extract, save and export.
    int safe = 0;
    int damaged = 0;
    int hung = 0;
    for (const Case& item : cases)
    {
        damaged += item.verdict == Verdict::Damaged || item.verdict == Verdict::OutOfMemory ? 1 : 0;
        hung += item.verdict == Verdict::Hung ? 1 : 0;
        if (item.verdict != Verdict::Safe)
        {
            continue;
        }
        ++safe;
        Stage stage;
        if (pv3d_stage_open(U8(item.path).c_str(), PV3D_LOAD_ALL, stage.Out()) != PV3D_OK)
        {
            continue;
        }
        for (const double time : {kNow, 0.0, 7.0})
        {
            pv3d_extraction extraction = 0;
            const pv3d_status status = pv3d_extract_begin(stage, time, 1, 0, nullptr, 0, 0, &extraction, nullptr);
            CHECK_MSG(status != PV3D_E_FAULTED, U8(item.path) + ": " + StatusText(status));
            pv3d_extract_end(extraction);
        }
        const pv3d_status exported = pv3d_stage_export(stage, U8(Work("fuzz-out.usdc")).c_str(), PV3D_FORMAT_USDC, PV3D_EXPORT_FLATTEN);
        CHECK_MSG(exported != PV3D_E_FAULTED, U8(item.path) + ": " + StatusText(exported));
        const pv3d_status saved = pv3d_stage_save(stage);
        CHECK_MSG(saved != PV3D_E_FAULTED, U8(item.path) + ": " + StatusText(saved));
    }
    std::printf("  %d documents: %d passed the check, %d made the engine fail, %d never ended\n", static_cast<int>(cases.size()), safe, damaged, hung);
    CHECK(safe > 0);
}
