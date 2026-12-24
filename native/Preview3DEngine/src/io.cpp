// Save (root layer in place; a USDZ is re-packaged atomically), export (usda / usdc / usd / usdz, optionally flattened,
// with texture and geometry compression) and USDZ unpacking with member-path validation.
//
// Every file is first written into a private folder under %TEMP% (so USD never writes next to the user's file and the
// asset guard never sees the destination), then copied next to the destination and renamed over it atomically.
#include "internal.h"

#include <pxr/base/tf/stringUtils.h>
#include <pxr/imaging/hio/image.h>
#include <pxr/imaging/hio/types.h>
#include <pxr/usd/ar/asset.h>
#include <pxr/usd/ar/packageUtils.h>
#include <pxr/usd/ar/resolver.h>
#include <pxr/usd/ar/resolverContextBinder.h>
#include <pxr/usd/sdf/attributeSpec.h>
#include <pxr/usd/sdf/fileFormat.h>
#include <pxr/usd/sdf/layerUtils.h>
#include <pxr/usd/sdf/primSpec.h>
#include <pxr/usd/sdf/usdFileFormat.h>
#include <pxr/usd/sdf/zipFile.h>
#include <pxr/usd/usd/primRange.h>
#include <pxr/usd/usdGeom/gprim.h>
#include <pxr/usd/usdGeom/pointInstancer.h>
#include <pxr/usd/usdShade/material.h>
#include <pxr/usd/usdShade/shader.h>
#include <pxr/usd/usdShade/udimUtils.h>
#include <pxr/usd/usdUtils/dependencies.h>
#include <pxr/usd/usdUtils/usdzPackage.h>

#include <windows.h>

#include <fstream>
#include <set>

namespace pv3d
{
bool EncodeJpeg(const uint8_t* pixels, int width, int height, int channels, int quality, std::vector<uint8_t>& out); // stb_image_write_impl.cpp

namespace
{
constexpr int kMaxCompressedTextureSize = 4096;
constexpr int kJpegQuality = 90;

/// A unique folder under %TEMP%, removed with its content when the object dies.
class TempFolder
{
public:
    TempFolder()
    {
        static std::atomic<uint32_t> counter{0};
        wchar_t buffer[MAX_PATH + 1] = {};
        const DWORD length = GetTempPathW(MAX_PATH + 1, buffer);
        Require(length > 0 && length <= MAX_PATH, PV3D_E_IO, "GetTempPathW failed.");
        path_ = std::filesystem::path(buffer) /
                (L"pv3d-" + std::to_wstring(GetCurrentProcessId()) + L"-" + std::to_wstring(GetTickCount64()) + L"-" + std::to_wstring(counter.fetch_add(1)));
        std::error_code ec;
        std::filesystem::create_directories(path_, ec);
        Require(!ec, PV3D_E_IO, "Cannot create a temporary folder: " + ec.message());
    }
    ~TempFolder()
    {
        std::error_code ec;
        std::filesystem::remove_all(path_, ec);
    }
    TempFolder(const TempFolder&) = delete;
    TempFolder& operator=(const TempFolder&) = delete;
    const std::filesystem::path& Path() const noexcept { return path_; }

private:
    std::filesystem::path path_;
};

std::string Utf8(const std::filesystem::path& path)
{
    std::string text = PathToUtf8(path);
    std::replace(text.begin(), text.end(), '\\', '/');
    return text;
}

/// Copies `source` next to `target`, then renames it over `target` (atomic on the target volume).
void MoveIntoPlace(const std::filesystem::path& source, const std::filesystem::path& target)
{
    std::error_code ec;
    Require(std::filesystem::is_directory(target.parent_path(), ec), PV3D_E_NOT_FOUND, "The folder of '" + PathToUtf8(target) + "' does not exist.");
    const std::filesystem::path sibling = TempSibling(target, target.extension().empty() ? std::string(".tmp") : PathToUtf8(target.extension()));
    if (!CopyFileW(source.c_str(), sibling.c_str(), FALSE))
    {
        const DWORD error = GetLastError();
        Fail(error == ERROR_ACCESS_DENIED ? PV3D_E_ACCESS_DENIED : PV3D_E_IO,
             "Cannot write next to '" + PathToUtf8(target) + "' (Win32 error " + std::to_string(error) + ").");
    }
    ReplaceFileAtomic(sibling, target);
}

bool IsUrlOrAbsolute(const std::string& path)
{
    if (path.find("://") != std::string::npos || path.rfind("//", 0) == 0 || path.rfind("\\\\", 0) == 0)
    {
        return true;
    }
    return (path.size() > 2 && path[1] == ':' && (path[2] == '/' || path[2] == '\\')) || (!path.empty() && (path[0] == '/' || path[0] == '\\'));
}

/// Makes every relative asset path of `copy` absolute, anchored at `original` (package members stay package-relative).
void AnchorAssetPaths(const SdfLayerHandle& copy, const SdfLayerHandle& original)
{
    if (original->IsAnonymous())
    {
        return;
    }
    UsdUtilsModifyAssetPaths(copy, [&](const std::string& path) -> std::string {
        if (path.empty() || IsUrlOrAbsolute(path) || ArIsPackageRelativePath(path))
        {
            return path;
        }
        const std::string anchored = SdfComputeAssetPathRelativeToLayer(original, path);
        return anchored.empty() ? path : anchored;
    });
}

/// Rewrites absolute file asset paths as paths relative to `folder` when they are on the same volume.
void RelativizeAssetPaths(const SdfLayerHandle& layer, const std::filesystem::path& folder)
{
    const std::filesystem::path base = std::filesystem::absolute(folder).lexically_normal();
    const auto relativize = [&](const std::string& path) -> std::string {
        if (path.find("://") != std::string::npos || !(path.size() > 2 && path[1] == ':'))
        {
            return path;
        }
        const std::filesystem::path absolute = PathFromUtf8(path).lexically_normal();
        if (TfStringToLower(PathToUtf8(absolute.root_name())) != TfStringToLower(PathToUtf8(base.root_name())))
        {
            return path;
        }
        const std::filesystem::path relative = absolute.lexically_relative(base);
        if (relative.empty())
        {
            return path;
        }
        std::string text = Utf8(relative);
        return TfStringStartsWith(text, "..") ? text : "./" + text;
    };
    UsdUtilsModifyAssetPaths(layer, [&](const std::string& path) -> std::string {
        if (ArIsPackageRelativePath(path))
        {
            const auto [outer, inner] = ArSplitPackageRelativePathOuter(path);
            return ArJoinPackageRelativePath(relativize(outer), inner);
        }
        return relativize(path);
    });
}

std::string InnerExtension(const std::string& path)
{
    std::string inner = path;
    while (ArIsPackageRelativePath(inner))
    {
        inner = ArSplitPackageRelativePathInner(inner).second;
    }
    return ExtensionOf(inner);
}

/// Downsamples interleaved 8-bit pixels with a box filter so the longer side is at most `limit`.
std::vector<uint8_t> FitPixels(const std::vector<uint8_t>& pixels, int& width, int& height, int channels, int limit)
{
    if (width <= limit && height <= limit)
    {
        return pixels;
    }
    const double scale = static_cast<double>(limit) / std::max(width, height);
    const int newWidth = std::max(1, static_cast<int>(width * scale + 0.5));
    const int newHeight = std::max(1, static_cast<int>(height * scale + 0.5));
    std::vector<uint8_t> out(static_cast<size_t>(newWidth) * newHeight * channels);
    for (int y = 0; y < newHeight; ++y)
    {
        const int y0 = y * height / newHeight;
        const int y1 = std::max(y0 + 1, (y + 1) * height / newHeight);
        for (int x = 0; x < newWidth; ++x)
        {
            const int x0 = x * width / newWidth;
            const int x1 = std::max(x0 + 1, (x + 1) * width / newWidth);
            for (int c = 0; c < channels; ++c)
            {
                uint32_t sum = 0;
                for (int sy = y0; sy < y1; ++sy)
                {
                    for (int sx = x0; sx < x1; ++sx)
                    {
                        sum += pixels[(static_cast<size_t>(sy) * width + sx) * channels + c];
                    }
                }
                const uint32_t count = static_cast<uint32_t>((y1 - y0) * (x1 - x0));
                out[(static_cast<size_t>(y) * newWidth + x) * channels + c] = static_cast<uint8_t>((sum + count / 2) / count);
            }
        }
    }
    width = newWidth;
    height = newHeight;
    return out;
}

/// Re-encodes opaque 8-bit textures (png, bmp, tga, and jpg larger than 4096 px) as JPEG q90, at most 4096 px, into
/// `folder`/textures and points the asset paths at them (relative to a layer saved in `folder`). Textures with a
/// non-opaque alpha channel, HDR/16-bit/float textures and refused or unreadable assets are kept unchanged.
void CompressTextures(const SdfLayerHandle& layer, const std::filesystem::path& folder, std::vector<std::string>& notes)
{
    std::map<std::string, std::string> converted;
    int counter = 0;
    int compressed = 0;
    UsdUtilsModifyAssetPaths(layer, [&](const std::string& path) -> std::string {
        const std::string ext = InnerExtension(path);
        if (ext != "png" && ext != "bmp" && ext != "tga" && ext != "jpg" && ext != "jpeg")
        {
            return path;
        }
        if (const auto found = converted.find(path); found != converted.end())
        {
            return found->second;
        }
        // The identifier is the normalized form of the authored text; the guard judges (and Windows opens) that form.
        ArResolver& resolver = ArGetResolver();
        const std::string resolved = resolver.Resolve(resolver.CreateIdentifier(path));
        if (resolved.empty() || !IsAssetPathAllowed(resolved))
        {
            return path;
        }
        const HioImageSharedPtr image = HioImage::OpenForReading(resolved, 0, 0, HioImage::Raw, true);
        if (!image)
        {
            return path;
        }
        int width = image->GetWidth();
        int height = image->GetHeight();
        const HioFormat format = image->GetFormat();
        const int components = HioGetComponentCount(format);
        const HioType type = HioGetHioType(format);
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384 || components < 1 || components > 4 ||
            (type != HioTypeUnsignedByte && type != HioTypeUnsignedByteSRGB))
        {
            return path;
        }
        if ((ext == "jpg" || ext == "jpeg") && std::max(width, height) <= kMaxCompressedTextureSize)
        {
            return path; // already JPEG at an acceptable size
        }
        std::vector<uint8_t> pixels(static_cast<size_t>(width) * height * components);
        HioImage::StorageSpec spec;
        spec.width = width;
        spec.height = height;
        spec.depth = 1;
        spec.format = format;
        spec.flipped = false;
        spec.data = pixels.data();
        if (!image->Read(spec))
        {
            return path;
        }
        // Alpha must be fully opaque (grey+alpha or RGBA); colour channels are kept.
        int colorChannels = components;
        if (components == 2 || components == 4)
        {
            for (size_t i = static_cast<size_t>(components) - 1; i < pixels.size(); i += static_cast<size_t>(components))
            {
                if (pixels[i] != 255)
                {
                    return path;
                }
            }
            colorChannels = components - 1;
            std::vector<uint8_t> stripped(static_cast<size_t>(width) * height * colorChannels);
            for (size_t p = 0; p < static_cast<size_t>(width) * height; ++p)
            {
                for (int c = 0; c < colorChannels; ++c)
                {
                    stripped[p * colorChannels + c] = pixels[p * components + c];
                }
            }
            pixels.swap(stripped);
        }
        pixels = FitPixels(pixels, width, height, colorChannels, kMaxCompressedTextureSize);
        std::vector<uint8_t> jpeg;
        if (!EncodeJpeg(pixels.data(), width, height, colorChannels, kJpegQuality, jpeg))
        {
            return path;
        }
        std::string stem = TfMakeValidIdentifier(TfStringGetBeforeSuffix(TfGetBaseName(ArIsPackageRelativePath(path) ? ArSplitPackageRelativePathInner(path).second : path)));
        const std::string name = "textures/" + stem + "_" + std::to_string(counter++) + ".jpg";
        std::error_code ec;
        std::filesystem::create_directories(folder / "textures", ec);
        std::ofstream file(folder / PathFromUtf8(name), std::ios::binary | std::ios::trunc);
        file.write(reinterpret_cast<const char*>(jpeg.data()), static_cast<std::streamsize>(jpeg.size()));
        if (!file.good())
        {
            return path;
        }
        ++compressed;
        converted.emplace(path, name);
        return name;
    });
    if (compressed > 0)
    {
        notes.push_back("Compressed " + std::to_string(compressed) + (compressed == 1 ? " texture" : " textures") + " as JPEG.");
    }
}

void CollectStrings(const VtValue& value, std::set<std::string>& out)
{
    if (value.IsHolding<std::string>())
    {
        out.insert(value.UncheckedGet<std::string>());
    }
    else if (value.IsHolding<TfToken>())
    {
        out.insert(value.UncheckedGet<TfToken>().GetString());
    }
}

/// Geometry compression on a flattened layer: removes inactive prims, class prims, PointInstancer prototypes no
/// instance uses (protoIndices are remapped) and primvars no shader reads.
void StripGeometry(const SdfLayerHandle& layer, std::vector<std::string>& notes)
{
    size_t removedPrims = 0;
    size_t removedPrototypes = 0;
    size_t removedPrimvars = 0;
    {
        // Inactive and abstract (class) prims.
        std::vector<SdfPath> remove;
        layer->Traverse(SdfPath::AbsoluteRootPath(), [&](const SdfPath& path) {
            if (!path.IsPrimPath())
            {
                return;
            }
            const SdfPrimSpecHandle spec = layer->GetPrimAtPath(path);
            if (spec && ((spec->HasActive() && !spec->GetActive()) || spec->GetSpecifier() == SdfSpecifierClass))
            {
                remove.push_back(path);
            }
        });
        std::sort(remove.begin(), remove.end(), [](const SdfPath& a, const SdfPath& b) { return a.GetPathElementCount() > b.GetPathElementCount(); });
        for (const SdfPath& path : remove)
        {
            if (const SdfPrimSpecHandle spec = layer->GetPrimAtPath(path))
            {
                const SdfPrimSpecHandle parent = path.GetParentPath() == SdfPath::AbsoluteRootPath() ? layer->GetPseudoRoot() : layer->GetPrimAtPath(path.GetParentPath());
                if (parent)
                {
                    parent->RemoveNameChild(spec);
                    ++removedPrims;
                }
            }
        }
    }
    const UsdStageRefPtr stage = UsdStage::Open(layer, UsdStage::LoadAll);
    Require(static_cast<bool>(stage), PV3D_E_INTERNAL, "Cannot open the flattened layer for geometry compression.");
    std::set<std::string> usedPrimvars = {"displayColor", "displayOpacity", "normals", "st"};
    for (const UsdPrim& prim : stage->TraverseAll())
    {
        if (prim.IsA<UsdShadeShader>() || prim.IsA<UsdShadeMaterial>())
        {
            for (const UsdAttribute& attribute : prim.GetAttributes())
            {
                if (TfStringStartsWith(attribute.GetName().GetString(), "inputs:"))
                {
                    VtValue value;
                    if (attribute.Get(&value))
                    {
                        CollectStrings(value, usedPrimvars);
                    }
                }
            }
        }
        if (const UsdGeomPointInstancer instancer{prim})
        {
            SdfPathVector prototypes;
            instancer.GetPrototypesRel().GetTargets(&prototypes);
            std::vector<bool> used(prototypes.size(), false);
            const UsdAttribute indicesAttr = instancer.GetProtoIndicesAttr();
            std::vector<double> times;
            indicesAttr.GetTimeSamples(&times);
            VtIntArray indices;
            if (indicesAttr.Get(&indices, UsdTimeCode::Default()))
            {
                for (const int i : indices)
                {
                    if (i >= 0 && static_cast<size_t>(i) < used.size())
                    {
                        used[static_cast<size_t>(i)] = true;
                    }
                }
            }
            for (const double t : times)
            {
                if (indicesAttr.Get(&indices, t))
                {
                    for (const int i : indices)
                    {
                        if (i >= 0 && static_cast<size_t>(i) < used.size())
                        {
                            used[static_cast<size_t>(i)] = true;
                        }
                    }
                }
            }
            if (std::all_of(used.begin(), used.end(), [](bool b) { return b; }))
            {
                continue;
            }
            std::vector<int> remap(prototypes.size(), -1);
            SdfPathVector kept;
            for (size_t p = 0; p < prototypes.size(); ++p)
            {
                if (used[p])
                {
                    remap[p] = static_cast<int>(kept.size());
                    kept.push_back(prototypes[p]);
                }
            }
            const auto rewrite = [&](VtIntArray& values) {
                for (int& i : values)
                {
                    i = i >= 0 && static_cast<size_t>(i) < remap.size() ? remap[static_cast<size_t>(i)] : i;
                }
            };
            if (indicesAttr.Get(&indices, UsdTimeCode::Default()) && indicesAttr.HasAuthoredValue())
            {
                rewrite(indices);
                indicesAttr.Set(indices, UsdTimeCode::Default());
            }
            for (const double t : times)
            {
                if (indicesAttr.Get(&indices, t))
                {
                    rewrite(indices);
                    indicesAttr.Set(indices, t);
                }
            }
            instancer.GetPrototypesRel().SetTargets(kept);
            for (size_t p = 0; p < prototypes.size(); ++p)
            {
                if (!used[p] && prototypes[p].HasPrefix(prim.GetPath()) && stage->GetPrimAtPath(prototypes[p]))
                {
                    stage->RemovePrim(prototypes[p]);
                    ++removedPrototypes;
                }
            }
        }
    }
    for (UsdPrim prim : stage->TraverseAll())
    {
        if (!prim.IsA<UsdGeomGprim>())
        {
            continue;
        }
        std::vector<TfToken> remove;
        for (const UsdProperty& property : prim.GetAuthoredProperties())
        {
            const std::string name = property.GetName().GetString();
            if (!TfStringStartsWith(name, "primvars:"))
            {
                continue;
            }
            std::string base = name.substr(9);
            if (TfStringEndsWith(base, ":indices"))
            {
                base = base.substr(0, base.size() - 8);
            }
            if (usedPrimvars.count(base) != 0 || TfStringStartsWith(base, "skel:") || TfStringStartsWith(base, "previewClone:"))
            {
                continue;
            }
            remove.push_back(property.GetName());
        }
        for (const TfToken& name : remove)
        {
            prim.RemoveProperty(name);
            ++removedPrimvars;
        }
    }
    notes.push_back("Geometry compression removed " + std::to_string(removedPrims) + " inactive or class prims, " + std::to_string(removedPrototypes) +
                    " unused prototypes and " + std::to_string(removedPrimvars) + " unused primvars.");
}

uint32_t FormatFromExtension(const std::string& extension)
{
    if (extension == "usda")
    {
        return PV3D_FORMAT_USDA;
    }
    if (extension == "usdc")
    {
        return PV3D_FORMAT_USDC;
    }
    if (extension == "usdz")
    {
        return PV3D_FORMAT_USDZ;
    }
    if (extension == "usd")
    {
        return PV3D_FORMAT_USD;
    }
    return UINT32_MAX;
}

/// Removes every asset path of `layer` that leads to no readable file: UsdUtilsCreateNewUsdzPackage refuses the whole package
/// when one texture is missing. Refused paths (network, device, URL) are removed too; the asset guard reports those. `anchor`
/// is the file the layer is about to be written to, which is what the packager resolves against.
void DropMissingAssets(const SdfLayerHandle& layer, const std::string& anchor, std::vector<std::string>& missing)
{
    ArResolver& resolver = ArGetResolver();
    const ArResolvedPath anchorPath(anchor);
    std::map<std::string, bool> known;
    UsdUtilsModifyAssetPaths(
        layer,
        [&](const std::string& path) -> std::string {
            if (path.empty())
            {
                return path;
            }
            const auto [entry, added] = known.try_emplace(path, false);
            if (added)
            {
                const std::string identifier = resolver.CreateIdentifier(path, anchorPath);
                entry->second = UsdShadeUdimUtils::IsUdimIdentifier(path) ? !UsdShadeUdimUtils::ResolveUdimPath(identifier, SdfLayerHandle()).empty()
                                                                          : !resolver.Resolve(identifier).empty();
                if (!entry->second && IsAssetPathAllowed(identifier) && std::find(missing.begin(), missing.end(), path) == missing.end())
                {
                    missing.push_back(path);
                }
            }
            return entry->second ? path : std::string();
        },
        true); // arrays keep their length: the entries of a value clip list are addressed by index
}

/// "Export left out 3 missing files: a.png, b.png, c.png." (at most five names).
std::string MissingFilesWarning(const std::vector<std::string>& missing)
{
    constexpr size_t kMaxNames = 5;
    std::string text = "Export left out " + std::to_string(missing.size()) + (missing.size() == 1 ? " missing file: " : " missing files: ");
    for (size_t i = 0; i < std::min(missing.size(), kMaxNames); ++i)
    {
        const size_t slash = missing[i].find_last_of("/\\");
        text += (i == 0 ? "" : ", ") + (slash == std::string::npos ? missing[i] : missing[i].substr(slash + 1));
    }
    return text + (missing.size() > kMaxNames ? ", and more." : ".");
}

/// `userMessages` go in unchanged and are shown to the user; `messages` are details ("Export: ...").
void AppendExportWarnings(StageState& state, const std::vector<std::string>& refused, const std::vector<std::string>& userMessages,
                          const std::vector<std::string>& messages)
{
    state.warnings.insert(state.warnings.end(), userMessages.begin(), userMessages.end());
    if (!refused.empty())
    {
        state.warnings.push_back("Export skipped " + std::to_string(refused.size()) + (refused.size() == 1 ? " external reference" : " external references") +
                                 " (network, device or URL paths).");
    }
    for (const std::string& message : messages)
    {
        if (state.warnings.size() >= 200)
        {
            break;
        }
        state.warnings.push_back("Export: " + message);
    }
}

void ExportStage(StageState& state, const std::string& targetUtf8, uint32_t format, uint32_t flags)
{
    const std::filesystem::path target = std::filesystem::absolute(PathFromUtf8(targetUtf8));
    Require(FormatFromExtension(ExtensionOf(targetUtf8)) == format, PV3D_E_INVALID_ARGUMENT, "The file extension does not match the export format.");
    Require((flags & ~(PV3D_EXPORT_FLATTEN | PV3D_EXPORT_COMPRESS_TEXTURES | PV3D_EXPORT_COMPRESS_GEOMETRY | PV3D_EXPORT_ASCII)) == 0, PV3D_E_INVALID_ARGUMENT,
            "Unknown export flags.");
    std::error_code ec;
    Require(std::filesystem::is_directory(target.parent_path(), ec), PV3D_E_NOT_FOUND, "The folder of '" + targetUtf8 + "' does not exist.");
    const RefusedAssetScope refusals;
    DiagnosticCapture capture;
    std::vector<std::string> notes;
    std::vector<std::string> userMessages;
    TempFolder temp;
    const bool flatten = (flags & (PV3D_EXPORT_FLATTEN | PV3D_EXPORT_COMPRESS_GEOMETRY)) != 0;
    SdfLayerRefPtr layer;
    if (flatten)
    {
        layer = state.stage->Flatten();
        Require(static_cast<bool>(layer), PV3D_E_INTERNAL, "Flattening the stage failed.");
    }
    else
    {
        layer = SdfLayer::CreateAnonymous("pv3d-export.usda");
        layer->TransferContent(state.stage->GetRootLayer());
        AnchorAssetPaths(layer, state.stage->GetRootLayer());
    }
    if ((flags & PV3D_EXPORT_COMPRESS_GEOMETRY) != 0)
    {
        StripGeometry(layer, notes);
    }
    const std::string stem = PathToUtf8(target.stem());
    if (format == PV3D_FORMAT_USDZ)
    {
        const std::string rootName = (TfIsValidIdentifier(stem) ? stem : std::string("scene")) + ".usdc";
        std::filesystem::path package;
        std::vector<std::string> missing;
        const auto pack = [&](const SdfLayerRefPtr& content, const std::filesystem::path& folder) {
            const std::filesystem::path rootFile = folder / PathFromUtf8(rootName);
            package = folder / L"package.usdz";
            if ((flags & PV3D_EXPORT_COMPRESS_TEXTURES) != 0)
            {
                CompressTextures(content, folder, notes);
            }
            const ArResolverContextBinder binder(ArGetResolver().CreateDefaultContextForAsset(Utf8(rootFile)));
            DropMissingAssets(content, Utf8(rootFile), missing);
            Require(content->Export(Utf8(rootFile)), PV3D_E_IO, "Cannot write the USDZ root layer.");
            return UsdUtilsCreateNewUsdzPackage(SdfAssetPath(Utf8(rootFile)), Utf8(package), rootName);
        };
        bool packed = pack(layer, temp.Path());
        if (!packed && !flatten)
        {
            // A referenced layer names a missing file. That layer belongs to the user and is not edited: package the composed
            // scene instead, where the path can be removed.
            layer = state.stage->Flatten();
            Require(static_cast<bool>(layer), PV3D_E_INTERNAL, "Flattening the stage failed.");
            const std::filesystem::path folder = temp.Path() / L"flat";
            std::filesystem::create_directories(folder, ec);
            Require(!ec, PV3D_E_IO, "Cannot create a temporary folder: " + ec.message());
            packed = pack(layer, folder);
            if (packed)
            {
                userMessages.push_back("Export combined the layers of this scene into one, because a referenced layer names a missing file.");
            }
        }
        Require(packed, PV3D_E_IO, "Creating the USDZ package failed.");
        if (!missing.empty())
        {
            userMessages.push_back(MissingFilesWarning(missing));
        }
        MoveIntoPlace(package, target);
    }
    else
    {
        RelativizeAssetPaths(layer, target.parent_path());
        SdfFileFormat::FileFormatArguments arguments;
        if (format == PV3D_FORMAT_USD)
        {
            arguments["format"] = (flags & PV3D_EXPORT_ASCII) != 0 ? "usda" : "usdc";
        }
        const std::filesystem::path out = temp.Path() / target.filename();
        Require(layer->Export(Utf8(out), std::string(), arguments), PV3D_E_IO, "Cannot write '" + targetUtf8 + "'.");
        MoveIntoPlace(out, target);
    }
    std::vector<std::string> messages = notes;
    messages.insert(messages.end(), capture.Messages().begin(), capture.Messages().end());
    AppendExportWarnings(state, refusals.Take(), userMessages, messages);
}

/// Validates a zip member name: relative, '/'-separated, no empty, "." or ".." segments, no drive or stream colon.
bool SafeMemberName(const std::string& name)
{
    if (name.empty() || name.size() > 1024 || name.front() == '/' || name.find('\\') != std::string::npos || name.find(':') != std::string::npos)
    {
        return false;
    }
    for (const std::string& part : TfStringSplit(name, "/"))
    {
        if (part.empty() || part == "." || part == ".." || part.back() == ' ' || part.back() == '.')
        {
            return false;
        }
        for (const char c : part)
        {
            if (static_cast<unsigned char>(c) < 0x20 || std::strchr("<>\"|?*", c) != nullptr)
            {
                return false;
            }
        }
    }
    return true;
}

void RepackageUsdz(StageState& state)
{
    const SdfLayerHandle root = state.stage->GetRootLayer();
    const std::string packagePath = root->GetRealPath();
    Require(ExtensionOf(packagePath) == "usdz" && !ArIsPackageRelativePath(packagePath), PV3D_E_INVALID_OPERATION,
            "Only a USDZ root package can be re-packaged in place.");
    TempFolder temp;
    const std::filesystem::path output = temp.Path() / L"package.usdz";
    {
        const SdfZipFile zip = SdfZipFile::Open(packagePath);
        Require(static_cast<bool>(zip), PV3D_E_IO, "Cannot open the package '" + packagePath + "'.");
        auto it = zip.begin();
        Require(it != zip.end(), PV3D_E_IO, "The package '" + packagePath + "' is empty.");
        const std::string firstName = *it;
        Require(SafeMemberName(firstName), PV3D_E_ACCESS_DENIED, "The package has an unsafe member name '" + firstName + "'.");
        const std::filesystem::path rootOut = temp.Path() / L"root" / PathFromUtf8(firstName);
        std::error_code ec;
        std::filesystem::create_directories(rootOut.parent_path(), ec);
        Require(root->Export(Utf8(rootOut)), PV3D_E_IO, "Cannot write the package root layer.");
        SdfZipFileWriter writer = SdfZipFileWriter::CreateNew(Utf8(output));
        Require(static_cast<bool>(writer), PV3D_E_IO, "Cannot create the package writer.");
        Require(!writer.AddFile(Utf8(rootOut), firstName).empty(), PV3D_E_IO, "Cannot add the root layer to the package.");
        int index = 0;
        for (++it; it != zip.end(); ++it)
        {
            const std::string name = *it;
            const SdfZipFile::FileInfo info = it.GetFileInfo();
            Require(SafeMemberName(name), PV3D_E_ACCESS_DENIED, "The package has an unsafe member name '" + name + "'.");
            Require(info.compressionMethod == 0 && !info.encrypted, PV3D_E_UNSUPPORTED, "The package member '" + name + "' is compressed or encrypted.");
            const std::filesystem::path member = temp.Path() / (L"m" + std::to_wstring(index++));
            std::ofstream file(member, std::ios::binary | std::ios::trunc);
            file.write(it.GetFile(), static_cast<std::streamsize>(info.size));
            file.close();
            Require(file.good(), PV3D_E_IO, "Cannot stage the package member '" + name + "'.");
            Require(!writer.AddFile(Utf8(member), name).empty(), PV3D_E_IO, "Cannot add '" + name + "' to the package.");
        }
        Require(writer.Save(), PV3D_E_IO, "Cannot finish the package.");
    }
    MoveIntoPlace(output, PathFromUtf8(packagePath));
    // The new package holds exactly the in-memory content; reloading clears the dirty state.
    root->Reload(true);
}

/// Saves a plain root layer as a complete new file that replaces the old one. SdfLayer::Save rewrites a crate file in place
/// and only appends to the bytes it believes to be on the disk, so an interrupted save (or a file replaced by another
/// program) would destroy it. It writes the text format as a new file, but drops the old file's permissions and named
/// streams (such as the "downloaded from the internet" mark), which ReplaceFileAtomic keeps.
void SaveRootLayer(StageState& state, const DiagnosticCapture& capture)
{
    const SdfLayerHandle root = state.stage->GetRootLayer();
    Require(!ArIsPackageRelativePath(root->GetIdentifier()), PV3D_E_INVALID_OPERATION, "A layer inside a package cannot be saved in place.");
    const std::string path = root->GetRealPath();
    const TfToken format = ExtensionOf(path) == "usd" ? SdfUsdFileFormat::GetUnderlyingFormatForLayer(*root) : root->GetFileFormat()->GetFormatId();
    bool saved;
    if (format == TfToken("usdc") || format == TfToken("usda"))
    {
        Require(root->PermissionToSave(), PV3D_E_ACCESS_DENIED, "'" + path + "' is read-only.");
        const std::filesystem::path target = PathFromUtf8(path);
        const TempFolder temp;
        const std::filesystem::path complete = temp.Path() / target.filename();
        SdfFileFormat::FileFormatArguments arguments;
        if (ExtensionOf(path) == "usd")
        {
            arguments["format"] = format.GetString();
        }
        saved = root->Export(Utf8(complete), std::string(), arguments);
        if (saved)
        {
            MoveIntoPlace(complete, target);
            root->Reload(true); // the values now live in the new file; this also clears the dirty state
        }
    }
    else
    {
        saved = root->Save();
    }
    if (!saved)
    {
        std::string reason = "Saving '" + path + "' failed.";
        for (const std::string& message : capture.Messages())
        {
            reason += " " + message;
        }
        Fail(PV3D_E_IO, reason);
    }
}
} // namespace

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_stage_save(pv3d_stage stage) noexcept
{
    return Guarded("pv3d_stage_save", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        Require(!state->synthetic, PV3D_E_INVALID_OPERATION, "This stage has no file to save into; use pv3d_stage_export.");
        const std::filesystem::path source = PathFromUtf8(state->stage->GetRootLayer()->GetRealPath());
        const FileSignature current = FileSignature::Of(source);
        Require(!current.valid || current == state->sourceFile, PV3D_E_CONFLICT,
                "'" + PathToUtf8(source) + "' was changed by another program since it was opened.");
        DiagnosticCapture capture;
        if (state->sourceFormat == PV3D_FORMAT_USDZ)
        {
            Require(current.valid, PV3D_E_NOT_FOUND, "'" + PathToUtf8(source) + "' does not exist any more.");
            RepackageUsdz(*state);
        }
        else
        {
            SaveRootLayer(*state, capture);
        }
        state->sourceFile = FileSignature::Of(source);
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_stage_source_changed(pv3d_stage stage, int32_t* outChanged) noexcept
{
    return Guarded("pv3d_stage_source_changed", [&] {
        RequireArg(outChanged, "outChanged");
        *outChanged = 0;
        const std::shared_ptr<StageState> state = GetStage(stage);
        if (state->synthetic)
        {
            return;
        }
        const FileSignature current = FileSignature::Of(PathFromUtf8(state->stage->GetRootLayer()->GetRealPath()));
        *outChanged = current.valid && !(current == state->sourceFile) ? 1 : 0;
    });
}

PV3D_API pv3d_status pv3d_stage_accept_source(pv3d_stage stage) noexcept
{
    return Guarded("pv3d_stage_accept_source", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        Require(!state->synthetic, PV3D_E_INVALID_OPERATION, "This stage has no file.");
        state->sourceFile = FileSignature::Of(PathFromUtf8(state->stage->GetRootLayer()->GetRealPath()));
    });
}

PV3D_API pv3d_status pv3d_stage_export(pv3d_stage stage, const char* pathUtf8, uint32_t format, uint32_t flags) noexcept
{
    return Guarded("pv3d_stage_export", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        Require(format == PV3D_FORMAT_USDA || format == PV3D_FORMAT_USDC || format == PV3D_FORMAT_USDZ || format == PV3D_FORMAT_USD, PV3D_E_INVALID_ARGUMENT,
                "Unknown export format.");
        ExportStage(*state, ArgString(pathUtf8, "path"), format, flags);
    });
}

PV3D_API pv3d_status pv3d_usdz_unpack(const char* usdzPathUtf8, const char* folderUtf8) noexcept
{
    return Guarded("pv3d_usdz_unpack", [&] {
        RequireInitialized();
        const std::string path = ArgString(usdzPathUtf8, "usdzPath");
        const std::filesystem::path folder = std::filesystem::absolute(PathFromUtf8(ArgString(folderUtf8, "folder"))).lexically_normal();
        Require(ExtensionOf(path) == "usdz", PV3D_E_UNSUPPORTED, "Not a .usdz file.");
        Require(IsAssetPathAllowed(path), PV3D_E_ACCESS_DENIED, "The path '" + path + "' is not allowed by the asset policy.");
        const SdfZipFile zip = SdfZipFile::Open(path);
        Require(static_cast<bool>(zip), PV3D_E_IO, "Cannot open '" + path + "' as a USDZ package.");
        // Validate every member before anything is written.
        std::set<std::string> names;
        for (auto it = zip.begin(); it != zip.end(); ++it)
        {
            const std::string name = *it;
            const SdfZipFile::FileInfo info = it.GetFileInfo();
            Require(SafeMemberName(name), PV3D_E_ACCESS_DENIED, "The package member '" + name + "' has an unsafe path.");
            Require(info.compressionMethod == 0 && !info.encrypted, PV3D_E_UNSUPPORTED, "The package member '" + name + "' is compressed or encrypted.");
            Require(names.insert(TfStringToLower(name)).second, PV3D_E_IO, "The package contains '" + name + "' twice.");
            const std::filesystem::path destination = (folder / PathFromUtf8(name)).lexically_normal();
            const std::filesystem::path relative = destination.lexically_relative(folder);
            Require(!relative.empty() && !TfStringStartsWith(PathToUtf8(relative), ".."), PV3D_E_ACCESS_DENIED,
                    "The package member '" + name + "' escapes the destination folder.");
        }
        std::error_code ec;
        std::filesystem::create_directories(folder, ec);
        Require(std::filesystem::is_directory(folder, ec), PV3D_E_IO, "Cannot create '" + PathToUtf8(folder) + "'.");
        for (auto it = zip.begin(); it != zip.end(); ++it)
        {
            const std::filesystem::path destination = folder / PathFromUtf8(*it);
            std::filesystem::create_directories(destination.parent_path(), ec);
            std::ofstream file(destination, std::ios::binary | std::ios::trunc);
            file.write(it.GetFile(), static_cast<std::streamsize>(it.GetFileInfo().size));
            file.close();
            Require(file.good(), PV3D_E_IO, "Cannot write '" + PathToUtf8(destination) + "'.");
        }
    });
}

} // extern "C"
