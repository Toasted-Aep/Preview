// Fixtures and helpers for pv3d_tests: hand-written USDA scenes, generated PNG textures, a minimal stored-zip writer
// (for hostile USDZ packages), RAII handles and two-call protocol helpers. Every fixture is generated at run time.
#pragma once

#include "test_framework.h"

#pragma warning(push, 0)
#define STB_IMAGE_WRITE_IMPLEMENTATION
#define STB_IMAGE_WRITE_STATIC
#define STBIW_WINDOWS_UTF8
#include "stb_image_write.h"
#pragma warning(pop)

#include <algorithm>
#include <array>
#include <cstring>
#include <fstream>
#include <sstream>
#include <thread>

namespace pv3dtest
{
inline std::string U8(const std::filesystem::path& path)
{
    const std::u8string text = path.u8string();
    std::string result(text.begin(), text.end());
    std::replace(result.begin(), result.end(), '\\', '/');
    return result;
}

inline std::filesystem::path Work(const std::string& relative)
{
    return WorkDir() / std::filesystem::path(std::u8string(relative.begin(), relative.end()));
}

inline void WriteFile(const std::filesystem::path& path, const std::string& content)
{
    std::filesystem::create_directories(path.parent_path());
    std::ofstream file(path, std::ios::binary | std::ios::trunc);
    file.write(content.data(), static_cast<std::streamsize>(content.size()));
    if (!file.good())
    {
        throw Failure(__FILE__, __LINE__, "Cannot write " + U8(path));
    }
}

inline std::string ReadFile(const std::filesystem::path& path)
{
    std::ifstream file(path, std::ios::binary);
    std::ostringstream content;
    content << file.rdbuf();
    return content.str();
}

/// Writes a w x h PNG; channels 3 = opaque RGB gradient, 4 = RGBA with alpha 128.
inline void WritePng(const std::filesystem::path& path, int width, int height, int channels)
{
    std::vector<uint8_t> pixels(static_cast<size_t>(width) * height * channels);
    for (int y = 0; y < height; ++y)
    {
        for (int x = 0; x < width; ++x)
        {
            uint8_t* p = &pixels[(static_cast<size_t>(y) * width + x) * channels];
            p[0] = static_cast<uint8_t>(x * 255 / std::max(1, width - 1));
            p[1] = static_cast<uint8_t>(y * 255 / std::max(1, height - 1));
            p[2] = 64;
            if (channels == 4)
            {
                p[3] = 128;
            }
        }
    }
    std::filesystem::create_directories(path.parent_path());
    if (stbi_write_png(U8(path).c_str(), width, height, channels, pixels.data(), width * channels) == 0)
    {
        throw Failure(__FILE__, __LINE__, "Cannot write " + U8(path));
    }
}

/// Builds a packed string list ("a\0b\0").
inline std::string Packed(const std::vector<std::string>& items)
{
    std::string bytes;
    for (const std::string& item : items)
    {
        bytes += item;
        bytes.push_back('\0');
    }
    return bytes;
}

inline std::vector<std::string> SplitPacked(const std::vector<char>& bytes)
{
    std::vector<std::string> items;
    size_t start = 0;
    for (size_t i = 0; i < bytes.size(); ++i)
    {
        if (bytes[i] == '\0')
        {
            items.emplace_back(bytes.data() + start, i - start);
            start = i + 1;
        }
    }
    return items;
}

/// Two-call helper for functions of the shape f(char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count).
template <typename F>
std::vector<std::string> PackedList(F&& call)
{
    uint32_t required = 0;
    uint32_t count = 0;
    CHECK_OK(call(nullptr, 0u, &required, &count));
    std::vector<char> buffer(required);
    CHECK_OK(call(buffer.data(), required, &required, &count));
    std::vector<std::string> items = SplitPacked(buffer);
    CHECK(items.size() == count);
    return items;
}

/// Two-call helper for functions of the shape f(char* text, uint32_t capacity, uint32_t* required) (packed or plain).
template <typename F>
std::vector<std::string> TextList(F&& call)
{
    uint32_t required = 0;
    CHECK_OK(call(nullptr, 0u, &required));
    std::vector<char> buffer(required);
    CHECK_OK(call(buffer.data(), required, &required));
    return SplitPacked(buffer);
}

inline std::vector<std::string> StageWarnings(pv3d_stage stage)
{
    return PackedList([&](char* b, uint32_t c, uint32_t* r, uint32_t* n) { return pv3d_stage_warnings(stage, b, c, r, n); });
}

inline bool AnyContains(const std::vector<std::string>& items, const std::string& needle)
{
    return std::any_of(items.begin(), items.end(), [&](const std::string& s) { return s.find(needle) != std::string::npos; });
}

class Stage
{
public:
    Stage() = default;
    explicit Stage(pv3d_stage handle) : handle_(handle) {}
    ~Stage() { Reset(); }
    Stage(const Stage&) = delete;
    Stage& operator=(const Stage&) = delete;
    void Reset()
    {
        if (handle_ != 0)
        {
            pv3d_stage_close(handle_);
            handle_ = 0;
        }
    }
    pv3d_stage* Out() { Reset(); return &handle_; }
    operator pv3d_stage() const { return handle_; }

private:
    pv3d_stage handle_ = 0;
};

inline void OpenStage(Stage& stage, const std::filesystem::path& path, uint32_t policy = PV3D_LOAD_ALL)
{
    CHECK_OK(pv3d_stage_open(U8(path).c_str(), policy, stage.Out()));
}

class Extraction
{
public:
    explicit Extraction(pv3d_stage stage, double time = std::nan(""), int refine = 0, uint32_t flags = 0, const std::vector<std::string>& filter = {})
    {
        const std::string packed = Packed(filter);
        CHECK_OK(pv3d_extract_begin(stage, time, refine, flags, filter.empty() ? nullptr : packed.data(), static_cast<uint32_t>(packed.size()),
                                    static_cast<uint32_t>(filter.size()), &handle_, &counts_));
    }
    ~Extraction() { pv3d_extract_end(handle_); }
    Extraction(const Extraction&) = delete;
    Extraction& operator=(const Extraction&) = delete;
    operator pv3d_extraction() const { return handle_; }
    const pv3d_extract_counts& Counts() const { return counts_; }

private:
    pv3d_extraction handle_ = 0;
    pv3d_extract_counts counts_{};
};

/// A mesh copied out of an extraction.
struct MeshCopy
{
    std::vector<std::string> text; // prim path, transform path, subset paths...
    pv3d_mesh_info info{};
    std::vector<float> positions, normals, uv0, tangents, colors, instances;
    std::vector<uint32_t> indices;
    std::vector<pv3d_mesh_part> parts;
};

inline MeshCopy GetMesh(pv3d_extraction extraction, uint32_t index)
{
    MeshCopy mesh;
    mesh.text = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_mesh_info(extraction, index, &mesh.info, t, c, r); });
    const pv3d_mesh_info& info = mesh.info;
    mesh.positions.resize(info.vertex_count * 3u);
    mesh.normals.resize(info.vertex_count * 3u);
    mesh.uv0.resize(info.vertex_count * 2u);
    mesh.tangents.resize(info.vertex_count * 4u);
    mesh.colors.resize(info.vertex_count * 4u);
    mesh.indices.resize(info.index_count);
    mesh.parts.resize(info.part_count);
    mesh.instances.resize(info.instance_count * 16u);
    pv3d_mesh_buffers buffers{};
    buffers.positions = mesh.positions.data();
    buffers.normals = mesh.normals.data();
    buffers.uv0 = mesh.uv0.data();
    buffers.tangents = mesh.tangents.data();
    buffers.colors = mesh.colors.data();
    buffers.indices = mesh.indices.data();
    buffers.parts = mesh.parts.data();
    buffers.instance_transforms = mesh.instances.data();
    buffers.vertex_capacity = info.vertex_count;
    buffers.index_capacity = info.index_count;
    buffers.part_capacity = info.part_count;
    buffers.instance_capacity = info.instance_count;
    CHECK_OK(pv3d_extract_mesh_data(extraction, index, &buffers));
    return mesh;
}

/// Finds a mesh by prim path (UINT32_MAX when absent).
inline uint32_t FindMesh(pv3d_extraction extraction, const pv3d_extract_counts& counts, const std::string& path)
{
    for (uint32_t i = 0; i < counts.mesh_count; ++i)
    {
        const std::vector<std::string> text = TextList([&](char* t, uint32_t c, uint32_t* r) { return pv3d_extract_mesh_info(extraction, i, nullptr, t, c, r); });
        if (!text.empty() && text[0] == path)
        {
            return i;
        }
    }
    return UINT32_MAX;
}

inline bool HasVertex(const std::vector<float>& positions, float x, float y, float z, float tolerance = 1e-4f)
{
    for (size_t i = 0; i + 2 < positions.size(); i += 3)
    {
        if (std::abs(positions[i] - x) < tolerance && std::abs(positions[i + 1] - y) < tolerance && std::abs(positions[i + 2] - z) < tolerance)
        {
            return true;
        }
    }
    return false;
}

inline std::array<float, 16> WorldTransform(pv3d_stage stage, const std::string& path, double time = std::nan(""), uint8_t* varying = nullptr)
{
    std::array<float, 16> matrix{};
    const std::string packed = Packed({path});
    CHECK_OK(pv3d_world_transforms(stage, time, packed.data(), static_cast<uint32_t>(packed.size()), 1, matrix.data(), varying));
    return matrix;
}

inline float HalfToFloat(uint16_t h)
{
    const uint32_t sign = (h & 0x8000u) << 16;
    uint32_t exponent = (h >> 10) & 0x1Fu;
    uint32_t mantissa = h & 0x3FFu;
    uint32_t bits;
    if (exponent == 0)
    {
        if (mantissa == 0)
        {
            bits = sign;
        }
        else
        {
            exponent = 127 - 15 + 1;
            while ((mantissa & 0x400u) == 0)
            {
                mantissa <<= 1;
                --exponent;
            }
            mantissa &= 0x3FFu;
            bits = sign | (exponent << 23) | (mantissa << 13);
        }
    }
    else if (exponent == 31)
    {
        bits = sign | 0x7F800000u | (mantissa << 13);
    }
    else
    {
        bits = sign | ((exponent + 127 - 15) << 23) | (mantissa << 13);
    }
    float value;
    std::memcpy(&value, &bits, sizeof(value));
    return value;
}

/// Writes a zip archive of stored (uncompressed) members, without validating names (to build hostile packages).
inline void WriteStoredZip(const std::filesystem::path& path, const std::vector<std::pair<std::string, std::string>>& members)
{
    const auto crc32 = [](const std::string& data) {
        uint32_t crc = 0xFFFFFFFFu;
        for (const unsigned char byte : data)
        {
            crc ^= byte;
            for (int k = 0; k < 8; ++k)
            {
                crc = (crc >> 1) ^ (0xEDB88320u & (0u - (crc & 1u)));
            }
        }
        return ~crc;
    };
    std::string out;
    const auto u16 = [&](uint32_t v) { out.push_back(static_cast<char>(v & 0xFF)); out.push_back(static_cast<char>((v >> 8) & 0xFF)); };
    const auto u32 = [&](uint32_t v) { u16(v & 0xFFFF); u16(v >> 16); };
    std::string central;
    std::vector<uint32_t> offsets;
    for (const auto& [name, data] : members)
    {
        offsets.push_back(static_cast<uint32_t>(out.size()));
        u32(0x04034b50u); u16(20); u16(0); u16(0); u16(0); u16(0x21);
        u32(crc32(data)); u32(static_cast<uint32_t>(data.size())); u32(static_cast<uint32_t>(data.size()));
        u16(static_cast<uint32_t>(name.size())); u16(0);
        out += name;
        out += data;
    }
    const uint32_t centralOffset = static_cast<uint32_t>(out.size());
    for (size_t i = 0; i < members.size(); ++i)
    {
        const auto& [name, data] = members[i];
        u32(0x02014b50u); u16(20); u16(20); u16(0); u16(0); u16(0); u16(0x21);
        u32(crc32(data)); u32(static_cast<uint32_t>(data.size())); u32(static_cast<uint32_t>(data.size()));
        u16(static_cast<uint32_t>(name.size())); u16(0); u16(0); u16(0); u16(0); u32(0); u32(offsets[i]);
        out += name;
    }
    const uint32_t centralSize = static_cast<uint32_t>(out.size()) - centralOffset;
    u32(0x06054b50u); u16(0); u16(0); u16(static_cast<uint32_t>(members.size())); u16(static_cast<uint32_t>(members.size()));
    u32(centralSize); u32(centralOffset); u16(0);
    WriteFile(path, out);
}

/// Sorted, trimmed, non-empty lines (order-insensitive comparison of exported layers).
inline std::vector<std::string> SortedLines(const std::string& text)
{
    std::vector<std::string> lines;
    std::istringstream stream(text);
    std::string line;
    while (std::getline(stream, line))
    {
        const size_t first = line.find_first_not_of(" \t\r");
        if (first == std::string::npos)
        {
            continue;
        }
        const size_t last = line.find_last_not_of(" \t\r");
        lines.push_back(line.substr(first, last - first + 1));
    }
    std::sort(lines.begin(), lines.end());
    return lines;
}

// ---------------------------------------------------------------------------------------------------------------------
// USDA fixtures
// ---------------------------------------------------------------------------------------------------------------------

inline const char* const kSceneUsda = R"(#usda 1.0
(
    defaultPrim = "World"
    upAxis = "Y"
    metersPerUnit = 0.01
    startTimeCode = 0
    endTimeCode = 10
    timeCodesPerSecond = 24
)

def Xform "World" (
    kind = "assembly"
)
{
    def Mesh "Quad" (
        prepend apiSchemas = ["MaterialBindingAPI"]
    )
    {
        int[] faceVertexCounts = [4, 4]
        int[] faceVertexIndices = [0, 1, 4, 3, 1, 2, 5, 4]
        point3f[] points = [(0, 0, 0), (1, 0, 0), (2, 0, 0), (0, 1, 0), (1, 1, 0), (2, 1, 0)]
        texCoord2f[] primvars:st = [(0, 0), (0.5, 0), (1, 0), (0, 1), (0.5, 1), (1, 1)] (
            interpolation = "vertex"
        )
        float[] primvars:junk = [1, 2, 3, 4, 5, 6] (
            interpolation = "vertex"
        )
        uniform token subdivisionScheme = "none"
        rel material:binding = </World/Looks/Red>

        def GeomSubset "Right" (
            prepend apiSchemas = ["MaterialBindingAPI"]
        )
        {
            uniform token elementType = "face"
            uniform token familyName = "materialBind"
            int[] indices = [1]
            rel material:binding = </World/Looks/Textured>
        }
    }

    def Cube "Box"
    {
        double size = 2
        double3 xformOp:translate = (5, 0, 0)
        uniform token[] xformOpOrder = ["xformOp:translate"]
    }

    def Xform "Matrix"
    {
        matrix4d xformOp:transform = ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (1, 2, 3, 1))
        uniform token[] xformOpOrder = ["xformOp:transform"]
    }

    def Xform "Up"
    {
        double3 xformOp:translate = (0, 3, 0)
        uniform token[] xformOpOrder = ["xformOp:translate"]
    }

    def Xform "Animated"
    {
        double3 xformOp:translate.timeSamples = {
            0: (0, 0, 0),
            10: (10, 0, 0),
        }
        uniform token[] xformOpOrder = ["xformOp:translate"]

        def Mesh "Tri"
        {
            int[] faceVertexCounts = [3]
            int[] faceVertexIndices = [0, 1, 2]
            point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
            uniform token subdivisionScheme = "none"
        }
    }

    def Mesh "Hidden"
    {
        token visibility = "invisible"
        int[] faceVertexCounts = [3]
        int[] faceVertexIndices = [0, 1, 2]
        point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
        uniform token subdivisionScheme = "none"
    }

    def Xform "Inactive" (
        active = false
    )
    {
    }

    def Camera "Cam"
    {
        float focalLength = 35
        float horizontalAperture = 36
        float verticalAperture = 24
        float2 clippingRange = (0.1, 1000)
        custom bool previewClone:immersive = 1
        custom double previewClone:interpupillaryDistance = 64
        custom double previewClone:convergenceDistance = 200
        custom int2 previewClone:resolution = (3840, 2160)
        double3 xformOp:translate = (0, 0, 20)
        uniform token[] xformOpOrder = ["xformOp:translate"]
    }

    def SphereLight "Light"
    {
        float inputs:intensity = 10
        float inputs:radius = 0.5
    }

    def Scope "Looks"
    {
        def Material "Red"
        {
            token outputs:surface.connect = </World/Looks/Red/Surface.outputs:surface>

            def Shader "Surface"
            {
                uniform token info:id = "UsdPreviewSurface"
                color3f inputs:diffuseColor = (1, 0, 0)
                float inputs:metallic = 0.5
                float inputs:roughness = 0.25
                token outputs:surface
            }
        }

        def Material "Textured"
        {
            token outputs:surface.connect = </World/Looks/Textured/Surface.outputs:surface>

            def Shader "Surface"
            {
                uniform token info:id = "UsdPreviewSurface"
                color3f inputs:diffuseColor = (0.5, 0.5, 0.5)
                color3f inputs:diffuseColor.connect = </World/Looks/Textured/Tex.outputs:rgb>
                token outputs:surface
            }

            def Shader "Tex"
            {
                uniform token info:id = "UsdUVTexture"
                asset inputs:file = @./tex.png@
                float2 inputs:st.connect = </World/Looks/Textured/St.outputs:result>
                token inputs:wrapS = "repeat"
                token inputs:wrapT = "clamp"
                float3 outputs:rgb
                float outputs:a
            }

            def Shader "St"
            {
                uniform token info:id = "UsdPrimvarReader_float2"
                string inputs:varname = "st"
                float2 outputs:result
            }
        }

        def Material "Alpha"
        {
            token outputs:surface.connect = </World/Looks/Alpha/Surface.outputs:surface>

            def Shader "Surface"
            {
                uniform token info:id = "UsdPreviewSurface"
                float inputs:opacity.connect = </World/Looks/Alpha/Tex.outputs:a>
                token outputs:surface
            }

            def Shader "Tex"
            {
                uniform token info:id = "UsdUVTexture"
                asset inputs:file = @./alpha.png@
                float outputs:a
            }
        }
    }
}
)";

/// Writes scene.usda + tex.png (opaque RGB) + alpha.png (RGBA) into `folder` and returns the scene path.
inline std::filesystem::path WriteScene(const std::filesystem::path& folder)
{
    WriteFile(folder / "scene.usda", kSceneUsda);
    WritePng(folder / "tex.png", 8, 8, 3);
    WritePng(folder / "alpha.png", 8, 8, 4);
    return folder / "scene.usda";
}

inline const char* const kComposeRoot = R"(#usda 1.0
(
    defaultPrim = "Root"
    subLayers = [
        @./sub.usda@
    ]
)

def Xform "Root"
{
    def "Ref" (
        prepend references = @./ref.usda@</Asset>
        variants = {
            string shape = "sphere"
        }
    )
    {
    }

    def "Payloaded" (
        prepend payload = @./payload.usda@</Thing>
    )
    {
    }
}
)";

inline const char* const kComposeSub = R"(#usda 1.0

over "Root"
{
    def Cube "FromSub"
    {
    }
}
)";

inline const char* const kComposeRef = R"(#usda 1.0

def Xform "Asset" (
    variantSets = "shape"
)
{
    variantSet "shape" = {
        "cube" {
            def Cube "Geo"
            {
            }
        }
        "sphere" {
            def Sphere "Geo"
            {
            }
        }
    }
}
)";

inline const char* const kComposePayload = R"(#usda 1.0

def Xform "Thing"
{
    def Cone "Geo"
    {
    }
}
)";

inline const char* const kSkelUsda = R"(#usda 1.0
(
    defaultPrim = "Rig"
    startTimeCode = 0
    endTimeCode = 1
    upAxis = "Y"
)

def SkelRoot "Rig"
{
    def Skeleton "Skel" (
        prepend apiSchemas = ["SkelBindingAPI"]
    )
    {
        uniform token[] joints = ["root", "root/tip"]
        uniform matrix4d[] bindTransforms = [((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1)), ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 1, 0, 1))]
        uniform matrix4d[] restTransforms = [((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1)), ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 1, 0, 1))]
        rel skel:animationSource = </Rig/Skel/Anim>

        def SkelAnimation "Anim"
        {
            uniform token[] joints = ["root", "root/tip"]
            float3[] translations = [(0, 0, 0), (0, 1, 0)]
            quatf[] rotations.timeSamples = {
                0: [(1, 0, 0, 0), (1, 0, 0, 0)],
                1: [(1, 0, 0, 0), (0.70710677, 0, 0, 0.70710677)],
            }
            half3[] scales = [(1, 1, 1), (1, 1, 1)]
        }
    }

    def Mesh "Arm" (
        prepend apiSchemas = ["SkelBindingAPI"]
    )
    {
        int[] faceVertexCounts = [3]
        int[] faceVertexIndices = [0, 1, 2]
        point3f[] points = [(0, 1, 0), (1, 1, 0), (1, 1.5, 0)]
        uniform token subdivisionScheme = "none"
        int[] primvars:skel:jointIndices = [1, 1, 1] (
            elementSize = 1
            interpolation = "vertex"
        )
        float[] primvars:skel:jointWeights = [1, 1, 1] (
            elementSize = 1
            interpolation = "vertex"
        )
        matrix4d primvars:skel:geomBindTransform = ((1, 0, 0, 0), (0, 1, 0, 0), (0, 0, 1, 0), (0, 0, 0, 1))
        rel skel:skeleton = </Rig/Skel>
    }
}
)";

inline const char* const kInstancerUsda = R"(#usda 1.0
(
    defaultPrim = "Inst"
)

def PointInstancer "Inst"
{
    rel prototypes = [</Inst/Protos/Tri>, </Inst/Protos/Unused>]
    int[] protoIndices = [0, 0, 0]
    point3f[] positions = [(0, 0, 0), (10, 0, 0), (20, 0, 0)]

    def Scope "Protos"
    {
        def Mesh "Tri"
        {
            int[] faceVertexCounts = [3]
            int[] faceVertexIndices = [0, 1, 2]
            point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
            uniform token subdivisionScheme = "none"
            double3 xformOp:translate = (0, 1, 0)
            uniform token[] xformOpOrder = ["xformOp:translate"]
        }

        def Mesh "Unused"
        {
            int[] faceVertexCounts = [3]
            int[] faceVertexIndices = [0, 1, 2]
            point3f[] points = [(0, 0, 0), (2, 0, 0), (0, 2, 0)]
            uniform token subdivisionScheme = "none"
        }
    }
}
)";

inline const char* const kSubdivUsda = R"(#usda 1.0

def Mesh "Patch"
{
    int[] faceVertexCounts = [4]
    int[] faceVertexIndices = [0, 1, 2, 3]
    point3f[] points = [(0, 0, 0), (1, 0, 0), (1, 1, 0), (0, 1, 0)]
}
)";

inline const char* const kPointsUsda = R"(#usda 1.0

def Points "Plain"
{
    point3f[] points = [(0, 0, 0), (1, 0, 0)]
    float[] widths = [0.5, 0.25]
    color3f[] primvars:displayColor = [(1, 0, 0)] (
        interpolation = "constant"
    )
}

def Points "Splats"
{
    point3f[] points = [(0, 0, 0), (0, 1, 0)]
    float3[] primvars:previewClone:splat:scale = [(0.1, 0.2, 0.3), (0.1, 0.1, 0.1)] (
        interpolation = "vertex"
    )
    quatf[] primvars:previewClone:splat:rotation = [(1, 0, 0, 0), (0.70710677, 0.70710677, 0, 0)] (
        interpolation = "vertex"
    )
    float[] primvars:previewClone:splat:opacity = [0.5, 1] (
        interpolation = "vertex"
    )
    float3[] primvars:previewClone:splat:sh = [(1, 2, 3), (4, 5, 6)] (
        interpolation = "vertex"
    )
}
)";

inline const char* const kGuardUsda = R"(#usda 1.0

def Xform "Root"
{
    def "Unc" (
        prepend references = @//pv3d-guard-test.invalid/share/asset.usda@
    )
    {
    }

    def "FileHost" (
        prepend references = @file://pv3d-guard-test.invalid/share/asset.usda@
    )
    {
    }

    def Mesh "Local"
    {
        int[] faceVertexCounts = [3]
        int[] faceVertexIndices = [0, 1, 2]
        point3f[] points = [(0, 0, 0), (1, 0, 0), (0, 1, 0)]
        rel material:binding = </Root/Mat>
    }

    def Material "Mat"
    {
        token outputs:surface.connect = </Root/Mat/Surface.outputs:surface>

        def Shader "Surface"
        {
            uniform token info:id = "UsdPreviewSurface"
            color3f inputs:diffuseColor.connect = </Root/Mat/Tex.outputs:rgb>
            token outputs:surface
        }

        def Shader "Tex"
        {
            uniform token info:id = "UsdUVTexture"
            asset inputs:file = @http://pv3d-guard-test.invalid/texture.png@
            float3 outputs:rgb
        }
    }
}
)";

inline const char* const kStormUsda = R"(#usda 1.0
(
    upAxis = "Y"
)

def Cube "Cube"
{
    double size = 2
    color3f[] primvars:displayColor = [(1, 0, 0)]
}

def Cube "Marker"
{
    double size = 1
    color3f[] primvars:displayColor = [(1, 0, 0)]
    double3 xformOp:translate = (0, 3, 0)
    uniform token[] xformOpOrder = ["xformOp:translate"]
}
)";
} // namespace pv3dtest
