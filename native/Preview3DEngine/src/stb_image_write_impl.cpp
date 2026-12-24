// stb_image_write (public domain / MIT, vendored unmodified from the OpenUSD 26.11.1 source tree,
// pxr/imaging/hio/stb/stb_image_write.h) compiled privately (static linkage) for JPEG q90 texture compression.
#pragma warning(push, 0)
#pragma warning(disable : 4996 4244 4456 4457 4245 4100)
#define STB_IMAGE_WRITE_IMPLEMENTATION
#define STB_IMAGE_WRITE_STATIC
#define STBIW_WINDOWS_UTF8
#include "thirdparty/stb_image_write.h"
#pragma warning(pop)

#include <cstdint>
#include <vector>

namespace pv3d
{
namespace
{
void AppendBytes(void* context, void* data, int size)
{
    auto* out = static_cast<std::vector<uint8_t>*>(context);
    const auto* bytes = static_cast<const uint8_t*>(data);
    out->insert(out->end(), bytes, bytes + size);
}
} // namespace

/// Encodes 8-bit RGB (channels = 3) or grey (1) pixels as JPEG; returns false on failure.
bool EncodeJpeg(const uint8_t* pixels, int width, int height, int channels, int quality, std::vector<uint8_t>& out)
{
    out.clear();
    return stbi_write_jpg_to_func(&AppendBytes, &out, width, height, channels, pixels, quality) != 0 && !out.empty();
}
} // namespace pv3d
