// Lifecycle (pv3d_init, version, capabilities, policy), stages, traversal and prim properties.
#include "internal.h"
#include "undo.h"

#include <pxr/base/arch/env.h>
#include <pxr/base/plug/registry.h>
#include <pxr/base/tf/stringUtils.h>
#include <pxr/usd/ar/asset.h>
#include <pxr/usd/ar/resolver.h>
#include <pxr/usd/kind/registry.h>
#include <pxr/usd/pcp/layerStack.h>
#include <pxr/usd/sdf/fileFormat.h>
#include <pxr/usd/sdf/primSpec.h>
#include <pxr/usd/sdf/usdFileFormat.h>
#include <pxr/usd/usd/attribute.h>
#include <pxr/usd/usd/modelAPI.h>
#include <pxr/usd/usd/primRange.h>
#include <pxr/usd/usd/relationship.h>
#include <pxr/usd/usdGeom/imageable.h>
#include <pxr/usd/usdGeom/metrics.h>
#include <pxr/usd/usdGeom/tokens.h>
#include <pxr/usd/usdGeom/xformable.h>
#include <pxr/usd/usdShade/materialBindingAPI.h>

#include <openvdb/openvdb.h>

#include <windows.h>

#include <algorithm>
#include <fstream>

namespace pv3d
{
namespace
{
std::mutex initMutex;
std::atomic<bool> initialized{false};
std::atomic<uint32_t> capabilities{0};
std::string initRoot;

HandleTable<StageState, HandleKind::Stage>& Stages()
{
    static auto* table = new HandleTable<StageState, HandleKind::Stage>();
    return *table;
}

std::filesystem::path ModuleFolder()
{
    HMODULE module = nullptr;
    if (!GetModuleHandleExW(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_UNCHANGED_REFCOUNT,
                            reinterpret_cast<LPCWSTR>(&ModuleFolder), &module))
    {
        Fail(PV3D_E_INTERNAL, "GetModuleHandleExW failed.");
    }
    std::wstring buffer(MAX_PATH, L'\0');
    for (;;)
    {
        const DWORD length = GetModuleFileNameW(module, buffer.data(), static_cast<DWORD>(buffer.size()));
        if (length == 0)
        {
            Fail(PV3D_E_INTERNAL, "GetModuleFileNameW failed.");
        }
        if (length < buffer.size())
        {
            buffer.resize(length);
            break;
        }
        buffer.resize(buffer.size() * 2);
    }
    return std::filesystem::path(buffer).parent_path();
}

uint32_t FormatFromLayer(const SdfLayerHandle& layer, const std::string& extension)
{
    if (extension == "usdz")
    {
        return PV3D_FORMAT_USDZ;
    }
    // A .usd file holds either format.
    if (layer && (layer->GetFileFormat()->GetFormatId() == TfToken("usdc") || (extension == "usd" && SdfUsdFileFormat::GetUnderlyingFormatForLayer(*layer) == TfToken("usdc"))))
    {
        return PV3D_FORMAT_USDC;
    }
    return PV3D_FORMAT_USDA;
}

void AppendRefusedWarnings(std::vector<std::string>& warnings, const std::vector<std::string>& refused)
{
    if (refused.empty())
    {
        return;
    }
    warnings.push_back("Skipped " + std::to_string(refused.size()) + (refused.size() == 1 ? " external reference" : " external references") +
                       " (network, device or URL paths).");
    warnings.insert(warnings.end(), refused.begin(), refused.end());
}

bool HasExternalArc(const UsdPrim& prim)
{
    for (const SdfPrimSpecHandle& spec : prim.GetPrimStack())
    {
        if (!spec)
        {
            continue;
        }
        for (const SdfReference& reference : spec->GetReferenceList().GetAppliedItems())
        {
            if (!reference.GetAssetPath().empty())
            {
                return true;
            }
        }
        for (const SdfPayload& payload : spec->GetPayloadList().GetAppliedItems())
        {
            if (!payload.GetAssetPath().empty())
            {
                return true;
            }
        }
    }
    return false;
}

const Usd_PrimFlagsPredicate& ChildPredicate()
{
    static const Usd_PrimFlagsPredicate predicate = UsdTraverseInstanceProxies(UsdPrimDefaultPredicate);
    return predicate;
}
} // namespace

bool IsInitialized() noexcept
{
    return initialized.load();
}

std::filesystem::path PathFromUtf8(const std::string& utf8)
{
    if (utf8.empty())
    {
        return {};
    }
    const int length = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    Require(length > 0, PV3D_E_INVALID_ARGUMENT, "The path is not valid UTF-8.");
    std::wstring wide(static_cast<size_t>(length), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), wide.data(), length);
    return std::filesystem::path(wide);
}

std::string PathToUtf8(const std::filesystem::path& path)
{
    const std::wstring& wide = path.native();
    if (wide.empty())
    {
        return {};
    }
    const int length = WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), nullptr, 0, nullptr, nullptr);
    std::string utf8(static_cast<size_t>(length), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), utf8.data(), length, nullptr, nullptr);
    return utf8;
}

std::string ExtensionOf(const std::string& path)
{
    const std::string outer = path.substr(0, path.find('['));
    const size_t dot = outer.find_last_of('.');
    const size_t slash = outer.find_last_of("/\\");
    if (dot == std::string::npos || (slash != std::string::npos && dot < slash))
    {
        return {};
    }
    return TfStringToLower(outer.substr(dot + 1));
}

std::filesystem::path TempSibling(const std::filesystem::path& target, const std::string& suffix)
{
    static std::atomic<uint32_t> counter{0};
    const std::wstring name = L"." + target.stem().native() + L".pv3d-" + std::to_wstring(GetCurrentProcessId()) + L"-" +
                              std::to_wstring(counter.fetch_add(1)) + PathFromUtf8(suffix).native();
    return target.parent_path() / name;
}

void ReplaceFileAtomic(const std::filesystem::path& source, const std::filesystem::path& target)
{
    // The content must be on the disk before the name points at it (power loss right after the rename).
    const HANDLE file = CreateFileW(source.c_str(), GENERIC_WRITE, FILE_SHARE_READ, nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file != INVALID_HANDLE_VALUE)
    {
        FlushFileBuffers(file);
        CloseHandle(file);
    }
    std::error_code ec;
    if (std::filesystem::exists(target, ec) &&
        ReplaceFileW(target.c_str(), source.c_str(), nullptr, REPLACEFILE_IGNORE_MERGE_ERRORS | REPLACEFILE_IGNORE_ACL_ERRORS, nullptr, nullptr))
    {
        return;
    }
    if (!MoveFileExW(source.c_str(), target.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
    {
        const DWORD error = GetLastError();
        std::error_code ignored;
        std::filesystem::remove(source, ignored);
        Fail(PV3D_E_IO, "Cannot replace '" + PathToUtf8(target) + "' (Win32 error " + std::to_string(error) + ").");
    }
}

FileSignature FileSignature::Of(const std::filesystem::path& path) noexcept
{
    FileSignature signature;
    const HANDLE file = CreateFileW(path.c_str(), FILE_READ_ATTRIBUTES, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                                    FILE_FLAG_BACKUP_SEMANTICS, nullptr);
    if (file == INVALID_HANDLE_VALUE)
    {
        return signature;
    }
    BY_HANDLE_FILE_INFORMATION info{};
    if (GetFileInformationByHandle(file, &info))
    {
        signature.valid = true;
        signature.size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
        signature.lastWrite = (static_cast<uint64_t>(info.ftLastWriteTime.dwHighDateTime) << 32) | info.ftLastWriteTime.dwLowDateTime;
        signature.volume = info.dwVolumeSerialNumber;
        signature.fileId = (static_cast<uint64_t>(info.nFileIndexHigh) << 32) | info.nFileIndexLow;
    }
    CloseHandle(file);
    return signature;
}

StageState::~StageState()
{
    ReleaseShareRoot(shareRoot);
}

void StageState::InvalidateCaches()
{
    bboxCache.reset();
    xformCache.reset();
}

UsdGeomBBoxCache& StageState::BBoxCache(UsdTimeCode time)
{
    if (!bboxCache)
    {
        bboxCache = std::make_unique<UsdGeomBBoxCache>(time, TfTokenVector{UsdGeomTokens->default_, UsdGeomTokens->render}, true);
    }
    else if (bboxCache->GetTime() != time)
    {
        bboxCache->SetTime(time);
    }
    return *bboxCache;
}

UsdGeomXformCache& StageState::XformCache(UsdTimeCode time)
{
    if (!xformCache)
    {
        xformCache = std::make_unique<UsdGeomXformCache>(time);
    }
    else if (xformCache->GetTime() != time)
    {
        xformCache->SetTime(time);
    }
    return *xformCache;
}

std::shared_ptr<StageState> GetStage(pv3d_stage handle)
{
    std::shared_ptr<StageState> state = Stages().Get(handle);
    Require(state->owner == std::this_thread::get_id(), PV3D_E_WRONG_THREAD, "The stage belongs to another thread.");
    SetCurrentDocument(state->shareRoot);
    return state;
}

UsdPrim GetPrim(const StageState& state, const char* primPath, bool allowRoot)
{
    const SdfPath path = ParsePrimPath(primPath, allowRoot);
    const UsdPrim prim = state.stage->GetPrimAtPath(path);
    Require(prim.IsValid(), PV3D_E_NOT_FOUND, "No prim at '" + path.GetString() + "'.");
    return prim;
}

uint32_t StageUpAxis(const UsdStageRefPtr& stage)
{
    return UsdGeomGetStageUpAxis(stage) == UsdGeomTokens->z ? PV3D_UP_AXIS_Z : PV3D_UP_AXIS_Y;
}

/// Opens a stage (shared by pv3d_stage_open and tests through the ABI).
static uint64_t OpenStage(const std::string& path, uint32_t loadPolicy)
{
    RequireInitialized();
    Require(loadPolicy == PV3D_LOAD_ALL || loadPolicy == PV3D_LOAD_NONE, PV3D_E_INVALID_ARGUMENT, "Unknown load policy.");
    const std::string extension = ExtensionOf(path);
    Require(extension == "usd" || extension == "usda" || extension == "usdc" || extension == "usdz" || extension == "vdb", PV3D_E_UNSUPPORTED,
            "Unsupported file type '." + extension + "'.");

    auto state = std::make_shared<StageState>();
    state->owner = std::this_thread::get_id();
    state->sourcePath = path;
    state->shareRoot = AcquireShareRootFor(path);
    SetCurrentDocument(state->shareRoot);
    Require(IsAssetPathAllowed(path), PV3D_E_ACCESS_DENIED, "The path '" + path + "' is not allowed by the asset policy.");
    std::error_code ec;
    Require(std::filesystem::is_regular_file(PathFromUtf8(path), ec), PV3D_E_NOT_FOUND, "The file '" + path + "' does not exist.");

    state->sourceFile = FileSignature::Of(PathFromUtf8(path));
    const RefusedAssetScope refusals;
    DiagnosticCapture capture;
    const LayerBudgetScope layerBudget;
    const std::string layerBudgetText = "The stage uses more than " + std::to_string(PV3D_MAX_LAYERS) + " layers.";
    if (extension == "vdb")
    {
        state->stage = CreateVdbStage(path, state->warnings);
        state->sourceFormat = PV3D_FORMAT_VDB;
        state->synthetic = true;
    }
    else
    {
        state->stage = UsdStage::Open(path, loadPolicy == PV3D_LOAD_ALL ? UsdStage::LoadAll : UsdStage::LoadNone);
        Require(!layerBudget.Exceeded(), PV3D_E_BUDGET, layerBudgetText);
        if (!state->stage)
        {
            std::string reason = "Cannot open '" + path + "' as a USD stage.";
            for (const std::string& message : capture.Messages())
            {
                reason += " " + message;
            }
            Fail(PV3D_E_IO, reason);
        }
        state->sourceFormat = FormatFromLayer(state->stage->GetRootLayer(), extension);
    }
    const size_t layerCount = state->stage->GetUsedLayers().size();
    Require(layerCount <= PV3D_MAX_LAYERS, PV3D_E_BUDGET,
            "The stage uses " + std::to_string(layerCount) + " layers (limit " + std::to_string(PV3D_MAX_LAYERS) + ").");
    AppendRefusedWarnings(state->warnings, refusals.Take());
    for (const std::string& message : capture.Messages())
    {
        if (state->warnings.size() >= 100)
        {
            break;
        }
        state->warnings.push_back(message);
    }
    return Stages().Add(state);
}

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API uint32_t pv3d_abi_version(void) noexcept
{
    return PV3D_ABI_VERSION;
}

PV3D_API pv3d_status pv3d_version(char* buffer, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_version", [&] {
        const std::string text = "Preview3DEngine 1.0.0 (ABI " + std::to_string(PV3D_ABI_VERSION) + "); OpenUSD " + std::to_string(PXR_MAJOR_VERSION) + "." +
                                 std::to_string(PXR_MINOR_VERSION) + "." + std::to_string(PXR_PATCH_VERSION) + "; OpenVDB " OPENVDB_LIBRARY_VERSION_STRING;
        WriteText(text, buffer, capacity, required);
    });
}

PV3D_API pv3d_status pv3d_init(const char* pluginRootUtf8) noexcept
{
    return Guarded("pv3d_init", [&] {
        std::lock_guard lock(initMutex);
        const std::filesystem::path root = pluginRootUtf8 != nullptr && *pluginRootUtf8 != '\0' ? PathFromUtf8(pluginRootUtf8) : ModuleFolder();
        const std::string rootText = PathToUtf8(std::filesystem::absolute(root));
        if (initialized.load())
        {
            Require(TfStringToLower(rootText) == TfStringToLower(initRoot), PV3D_E_INVALID_OPERATION,
                    "pv3d_init was already called with another plug-in root ('" + initRoot + "').");
            return;
        }
        const std::filesystem::path usdResources = root / "usd";
        const std::filesystem::path enginePlugin = root / "pv3d";
        std::error_code ec;
        Require(std::filesystem::is_regular_file(usdResources / "plugInfo.json", ec), PV3D_E_NOT_FOUND,
                "The OpenUSD resource tree is missing: " + PathToUtf8(usdResources / "plugInfo.json"));
        Require(std::filesystem::is_regular_file(enginePlugin / "plugInfo.json", ec), PV3D_E_NOT_FOUND,
                "The engine plug-in manifest is missing: " + PathToUtf8(enginePlugin / "plugInfo.json"));

        InstallDiagnosticDelegate();
        DiagnosticCapture capture;
        // The document alone decides what is loaded: no plug-ins and no asset search folders from the user's environment.
        for (const char* name : {"PXR_PLUGINPATH_NAME", "PXR_AR_DEFAULT_SEARCH_PATH", "PXR_AR_DISABLE_PLUGIN_RESOLVER"})
        {
            ArchRemoveEnv(name);
        }
        // The guard resolver must be selected before anything constructs the asset resolver (ArGetResolver is created
        // on first use - SdfLayer::SetDetachedLayerRules below already uses it), so plug-ins are registered first.
        PlugRegistry::GetInstance().RegisterPlugins(std::vector<std::string>{PathToUtf8(usdResources) + "/", PathToUtf8(enginePlugin) + "/"});
        std::string reason;
        if (!InstallGuardResolver(reason))
        {
            for (const std::string& message : capture.Messages())
            {
                reason += "; " + message;
            }
            Fail(PV3D_E_INTERNAL, "The asset guard could not be installed: " + reason);
        }
        // Every layer is read fully into memory ("detached"), so open documents never keep files locked and a USDZ or
        // crate file can be replaced atomically on save.
        SdfLayer::SetDetachedLayerRules(SdfLayer::DetachedLayerRules().IncludeAll());
        openvdb::initialize();
        capabilities.store(PV3D_CAP_USD | PV3D_CAP_OPENVDB | PV3D_CAP_STORM_BUILT | PV3D_CAP_ASSET_GUARD);
        initRoot = rootText;
        initialized.store(true);
    });
}

PV3D_API pv3d_status pv3d_capabilities(uint32_t* flags) noexcept
{
    return Guarded("pv3d_capabilities", [&] {
        RequireArg(flags, "flags");
        *flags = capabilities.load();
    });
}

PV3D_API const char* pv3d_last_error_utf8(void) noexcept
{
    return LastErrorPointer();
}

PV3D_API pv3d_status pv3d_set_asset_policy(const char* documentRootUtf8, uint32_t flags) noexcept
{
    return Guarded("pv3d_set_asset_policy", [&] { SetPolicy(documentRootUtf8, flags); });
}

PV3D_API pv3d_status pv3d_asset_path_allowed(const char* assetPathUtf8, int32_t* allowed) noexcept
{
    return Guarded("pv3d_asset_path_allowed", [&] {
        RequireArg(allowed, "allowed");
        *allowed = IsAssetPathAllowed(ArgString(assetPathUtf8, "assetPath", true)) ? 1 : 0;
    });
}

PV3D_API pv3d_status pv3d_stage_open(const char* pathUtf8, uint32_t loadPolicy, pv3d_stage* outStage) noexcept
{
    return Guarded("pv3d_stage_open", [&] {
        RequireArg(outStage, "outStage");
        *outStage = PV3D_NULL_HANDLE;
        *outStage = OpenStage(ArgString(pathUtf8, "path"), loadPolicy);
    });
}

PV3D_API pv3d_status pv3d_stage_create_in_memory(uint32_t upAxis, double metersPerUnit, pv3d_stage* outStage) noexcept
{
    return Guarded("pv3d_stage_create_in_memory", [&] {
        RequireInitialized();
        RequireArg(outStage, "outStage");
        *outStage = PV3D_NULL_HANDLE;
        Require(upAxis == PV3D_UP_AXIS_Y || upAxis == PV3D_UP_AXIS_Z, PV3D_E_INVALID_ARGUMENT, "Unknown up axis.");
        Require(metersPerUnit > 0 && std::isfinite(metersPerUnit), PV3D_E_INVALID_ARGUMENT, "metersPerUnit must be positive.");
        auto state = std::make_shared<StageState>();
        state->owner = std::this_thread::get_id();
        state->stage = UsdStage::CreateInMemory("PreviewCloneImport.usda");
        Require(static_cast<bool>(state->stage), PV3D_E_INTERNAL, "UsdStage::CreateInMemory failed.");
        UsdGeomSetStageUpAxis(state->stage, upAxis == PV3D_UP_AXIS_Z ? UsdGeomTokens->z : UsdGeomTokens->y);
        UsdGeomSetStageMetersPerUnit(state->stage, metersPerUnit);
        state->sourceFormat = PV3D_FORMAT_MEMORY;
        state->synthetic = true;
        *outStage = Stages().Add(state);
    });
}

PV3D_API pv3d_status pv3d_stage_close(pv3d_stage stage) noexcept
{
    return Guarded("pv3d_stage_close", [&] {
        if (stage == PV3D_NULL_HANDLE)
        {
            return;
        }
        const std::shared_ptr<StageState> state = GetStage(stage);
        ReleaseStormsOf(state.get());
        ReleaseExtractionsOf(state.get());
        Stages().Remove(stage);
    });
}

PV3D_API pv3d_status pv3d_stage_get_info(pv3d_stage stage, pv3d_stage_info* outInfo) noexcept
{
    return Guarded("pv3d_stage_get_info", [&] {
        RequireArg(outInfo, "outInfo");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdStageRefPtr& usd = state->stage;
        pv3d_stage_info info{};
        info.up_axis = StageUpAxis(usd);
        info.source_format = state->sourceFormat;
        const size_t layers = usd->GetUsedLayers().size();
        info.layer_count = static_cast<uint32_t>(layers);
        info.warning_count = static_cast<uint32_t>(state->warnings.size());
        info.root_prim_count = static_cast<uint32_t>(std::distance(usd->GetPseudoRoot().GetChildren().begin(), usd->GetPseudoRoot().GetChildren().end()));
        info.meters_per_unit = UsdGeomGetStageMetersPerUnit(usd);
        info.start_time_code = usd->GetStartTimeCode();
        info.end_time_code = usd->GetEndTimeCode();
        info.time_codes_per_second = usd->GetTimeCodesPerSecond();
        info.frames_per_second = usd->GetFramesPerSecond();
        uint32_t flags = 0;
        // The session layer is always present; it is not counted as a document layer.
        if (layers > 2 || (layers == 2 && !usd->GetSessionLayer()))
        {
            flags |= PV3D_STAGE_MULTILAYER;
        }
        if (info.end_time_code > info.start_time_code)
        {
            flags |= PV3D_STAGE_HAS_ANIMATION;
        }
        if (state->synthetic)
        {
            flags |= PV3D_STAGE_SYNTHETIC | PV3D_STAGE_READ_ONLY;
        }
        if (usd->GetRootLayer()->IsDirty())
        {
            flags |= PV3D_STAGE_DIRTY;
        }
        info.flags = flags;
        *outInfo = info;
    });
}

PV3D_API pv3d_status pv3d_stage_default_prim(pv3d_stage stage, char* buffer, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_stage_default_prim", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = state->stage->GetDefaultPrim();
        WriteText(prim ? prim.GetPath().GetString() : std::string(), buffer, capacity, required);
    });
}

PV3D_API pv3d_status pv3d_stage_warnings(pv3d_stage stage, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) noexcept
{
    return Guarded("pv3d_stage_warnings", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        PackedStrings list;
        for (const std::string& warning : state->warnings)
        {
            list.Add(warning);
        }
        WritePacked(list, buffer, capacity, required, count);
    });
}

PV3D_API pv3d_status pv3d_stage_layers(pv3d_stage stage, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) noexcept
{
    return Guarded("pv3d_stage_layers", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        PackedStrings list;
        const SdfLayerHandle root = state->stage->GetRootLayer();
        const SdfLayerHandle session = state->stage->GetSessionLayer();
        list.Add(root->GetIdentifier());
        for (const SdfLayerHandle& layer : state->stage->GetUsedLayers())
        {
            if (layer != root && layer != session)
            {
                list.Add(layer->GetIdentifier());
            }
        }
        WritePacked(list, buffer, capacity, required, count);
    });
}

PV3D_API pv3d_status pv3d_stage_is_multilayer(pv3d_stage stage, int32_t* isMultiLayer) noexcept
{
    return Guarded("pv3d_stage_is_multilayer", [&] {
        RequireArg(isMultiLayer, "isMultiLayer");
        const std::shared_ptr<StageState> state = GetStage(stage);
        size_t count = 0;
        const SdfLayerHandle session = state->stage->GetSessionLayer();
        for (const SdfLayerHandle& layer : state->stage->GetUsedLayers())
        {
            if (layer != session)
            {
                ++count;
            }
        }
        *isMultiLayer = count > 1 ? 1 : 0;
    });
}

PV3D_API pv3d_status pv3d_stage_read_asset(pv3d_stage stage, const char* resolvedPathUtf8, uint8_t* buffer, uint64_t capacity, uint64_t* required) noexcept
{
    return Guarded("pv3d_stage_read_asset", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const std::string path = ArgString(resolvedPathUtf8, "resolvedPath");
        Require(IsAssetPathAllowed(path), PV3D_E_ACCESS_DENIED, "The asset '" + path + "' is not allowed by the asset policy.");
        const std::shared_ptr<ArAsset> asset = ArGetResolver().OpenAsset(ArResolvedPath(path));
        Require(asset != nullptr, PV3D_E_NOT_FOUND, "Cannot open the asset '" + path + "'.");
        const size_t size = asset->GetSize();
        if (required != nullptr)
        {
            *required = size;
        }
        if (buffer == nullptr)
        {
            return;
        }
        Require(capacity >= size, PV3D_E_BUFFER_TOO_SMALL, "The buffer is too small for the asset.");
        const size_t read = asset->Read(buffer, size, 0);
        Require(read == size, PV3D_E_IO, "Short read from the asset '" + path + "'.");
    });
}

PV3D_API pv3d_status pv3d_prim_children(pv3d_stage stage, const char* primPathUtf8, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count) noexcept
{
    return Guarded("pv3d_prim_children", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = GetPrim(*state, primPathUtf8, true);
        PackedStrings list;
        for (const UsdPrim& child : prim.GetFilteredChildren(ChildPredicate()))
        {
            list.Add(child.GetPath().GetString());
        }
        WritePacked(list, buffer, capacity, required, count);
    });
}

PV3D_API pv3d_status pv3d_prim_get_info(pv3d_stage stage, const char* primPathUtf8, double timeCode, pv3d_prim_info* outInfo, char* text, uint32_t capacity, uint32_t* required) noexcept
{
    return Guarded("pv3d_prim_get_info", [&] {
        RequireArg(outInfo, "outInfo");
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = GetPrim(*state, primPathUtf8, true);
        const UsdTimeCode time = ToTimeCode(timeCode);
        pv3d_prim_info info{};
        const auto children = prim.GetFilteredChildren(ChildPredicate());
        info.child_count = static_cast<uint32_t>(std::distance(children.begin(), children.end()));
        uint32_t flags = 0;
        if (prim.IsActive())
        {
            flags |= PV3D_PRIM_ACTIVE;
        }
        if (prim.IsInstanceProxy())
        {
            flags |= PV3D_PRIM_INSTANCE_PROXY;
        }
        if (prim.IsInstance())
        {
            flags |= PV3D_PRIM_INSTANCE;
        }
        if (prim.IsAbstract())
        {
            flags |= PV3D_PRIM_ABSTRACT;
        }
        if (prim.HasAuthoredPayloads())
        {
            flags |= PV3D_PRIM_HAS_PAYLOAD;
        }
        if (prim.IsLoaded())
        {
            flags |= PV3D_PRIM_LOADED;
        }
        if (!prim.IsPseudoRoot() && HasExternalArc(prim))
        {
            flags |= PV3D_PRIM_FILE_REFERENCE_ROOT;
        }
        if (prim.IsA<UsdGeomXformable>())
        {
            flags |= PV3D_PRIM_XFORMABLE;
        }
        std::string materialPath;
        if (const UsdGeomImageable imageable{prim})
        {
            flags |= PV3D_PRIM_IMAGEABLE;
            TfToken visibility;
            if (imageable.GetVisibilityAttr().Get(&visibility, time) && visibility == UsdGeomTokens->invisible)
            {
                flags |= PV3D_PRIM_INVISIBLE;
            }
            if (imageable.ComputeVisibility(time) == UsdGeomTokens->invisible)
            {
                flags |= PV3D_PRIM_EFFECTIVELY_INVISIBLE;
            }
            const GfRange3d range = state->BBoxCache(time).ComputeUntransformedBound(prim).ComputeAlignedRange();
            if (!range.IsEmpty())
            {
                flags |= PV3D_PRIM_HAS_LOCAL_BOUNDS;
                for (int i = 0; i < 3; ++i)
                {
                    info.local_bounds_min[i] = range.GetMin()[i];
                    info.local_bounds_max[i] = range.GetMax()[i];
                }
            }
            const UsdShadeMaterial material = UsdShadeMaterialBindingAPI(prim).ComputeBoundMaterial();
            if (material)
            {
                materialPath = material.GetPath().GetString();
            }
        }
        info.flags = flags;
        PackedStrings list;
        list.Add(prim.IsPseudoRoot() ? std::string("/") : prim.GetName().GetString());
        list.Add(prim.GetTypeName().GetString());
        TfToken kind;
        UsdModelAPI(prim).GetKind(&kind);
        list.Add(kind.GetString());
        list.Add(materialPath);
        WritePacked(list, text, capacity, required, nullptr);
        *outInfo = info;
    });
}

PV3D_API pv3d_status pv3d_prim_properties(pv3d_stage stage, const char* primPathUtf8, double timeCode, char* text, uint32_t capacity, uint32_t* required, uint32_t* flags, uint32_t flagsCapacity, uint32_t* count) noexcept
{
    return Guarded("pv3d_prim_properties", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const UsdPrim prim = GetPrim(*state, primPathUtf8);
        const UsdTimeCode time = ToTimeCode(timeCode);
        PackedStrings list;
        std::vector<uint32_t> propertyFlags;
        for (const UsdProperty& property : prim.GetProperties())
        {
            uint32_t bits = property.IsCustom() ? PV3D_PROPERTY_CUSTOM : 0u;
            std::string typeName;
            std::string valueText;
            if (const UsdAttribute attribute = property.As<UsdAttribute>())
            {
                typeName = attribute.GetTypeName().GetAsToken().GetString();
                VtValue value;
                bool truncated = false;
                if (attribute.Get(&value, time))
                {
                    valueText = FormatValue(value, 16, &truncated);
                }
                if (truncated)
                {
                    bits |= PV3D_PROPERTY_TRUNCATED;
                }
                if (attribute.ValueMightBeTimeVarying())
                {
                    bits |= PV3D_PROPERTY_TIME_VARYING;
                }
                if (attribute.HasAuthoredConnections())
                {
                    bits |= PV3D_PROPERTY_HAS_CONNECTIONS;
                    SdfPathVector sources;
                    attribute.GetConnections(&sources);
                    if (valueText.empty() && !sources.empty())
                    {
                        valueText = "<" + sources.front().GetString() + ">";
                    }
                }
            }
            else if (const UsdRelationship relationship = property.As<UsdRelationship>())
            {
                typeName = "rel";
                bits |= PV3D_PROPERTY_RELATIONSHIP;
                SdfPathVector targets;
                relationship.GetTargets(&targets);
                for (size_t i = 0; i < targets.size() && i < 16; ++i)
                {
                    valueText += (i == 0 ? "<" : ", <") + targets[i].GetString() + ">";
                }
                if (targets.size() > 16)
                {
                    valueText += ", ... (" + std::to_string(targets.size()) + " targets)";
                    bits |= PV3D_PROPERTY_TRUNCATED;
                }
            }
            list.Add(property.GetName().GetString());
            list.Add(typeName);
            list.Add(valueText);
            propertyFlags.push_back(bits);
        }
        if (count != nullptr)
        {
            *count = static_cast<uint32_t>(propertyFlags.size());
        }
        if (flags != nullptr && text != nullptr)
        {
            Require(flagsCapacity >= propertyFlags.size(), PV3D_E_BUFFER_TOO_SMALL, "The flags buffer is too small.");
        }
        WritePacked(list, text, capacity, required, nullptr);
        if (flags != nullptr && text != nullptr)
        {
            std::copy(propertyFlags.begin(), propertyFlags.end(), flags);
        }
    });
}

PV3D_API pv3d_status pv3d_world_transforms(pv3d_stage stage, double timeCode, const char* paths, uint32_t pathsBytes, uint32_t pathCount, float* outMatrices, uint8_t* outTimeVarying) noexcept
{
    return Guarded("pv3d_world_transforms", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        RequireArg(outMatrices, "outMatrices");
        const std::vector<std::string> list = ParsePacked(paths, pathsBytes, pathCount);
        UsdGeomXformCache& cache = state->XformCache(ToTimeCode(timeCode));
        for (size_t i = 0; i < list.size(); ++i)
        {
            GfMatrix4d world(1.0);
            bool varying = false;
            if (SdfPath::IsValidPathString(list[i]))
            {
                const UsdPrim prim = state->stage->GetPrimAtPath(SdfPath(list[i]));
                if (prim)
                {
                    world = cache.GetLocalToWorldTransform(prim);
                    for (UsdPrim p = prim; p && !p.IsPseudoRoot(); p = p.GetParent())
                    {
                        if (cache.TransformMightBeTimeVarying(p))
                        {
                            varying = true;
                            break;
                        }
                    }
                }
            }
            StoreMatrix(world, outMatrices + i * 16);
            if (outTimeVarying != nullptr)
            {
                outTimeVarying[i] = varying ? 1 : 0;
            }
        }
    });
}

PV3D_API pv3d_status pv3d_time_varying(pv3d_stage stage, const char* paths, uint32_t pathsBytes, uint32_t pathCount, uint8_t* outTimeVarying) noexcept
{
    return Guarded("pv3d_time_varying", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        RequireArg(outTimeVarying, "outTimeVarying");
        const std::vector<std::string> list = ParsePacked(paths, pathsBytes, pathCount);
        UsdGeomXformCache& cache = state->XformCache(UsdTimeCode::Default());
        for (size_t i = 0; i < list.size(); ++i)
        {
            bool varying = false;
            if (SdfPath::IsValidPathString(list[i]))
            {
                for (UsdPrim p = state->stage->GetPrimAtPath(SdfPath(list[i])); p && !p.IsPseudoRoot(); p = p.GetParent())
                {
                    if (cache.TransformMightBeTimeVarying(p))
                    {
                        varying = true;
                        break;
                    }
                }
            }
            outTimeVarying[i] = varying ? 1 : 0;
        }
    });
}

} // extern "C"
