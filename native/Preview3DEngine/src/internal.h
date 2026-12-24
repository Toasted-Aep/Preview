// Shared internals of Preview3DEngine.dll: error handling, handle tables, buffer protocol helpers and the native
// state behind the opaque pv3d handles. Nothing here crosses the C ABI.
#pragma once

#include "pv3d.h"

#include <pxr/pxr.h>
#include <pxr/base/gf/matrix4d.h>
#include <pxr/base/gf/matrix4f.h>
#include <pxr/base/gf/vec3d.h>
#include <pxr/base/gf/vec3f.h>
#include <pxr/base/tf/token.h>
#include <pxr/usd/sdf/layer.h>
#include <pxr/usd/sdf/path.h>
#include <pxr/usd/usd/prim.h>
#include <pxr/usd/usd/stage.h>
#include <pxr/usd/usd/timeCode.h>
#include <pxr/usd/usdGeom/bboxCache.h>
#include <pxr/usd/usdGeom/xformCache.h>

#include <atomic>
#include <filesystem>
#include <cmath>
#include <cstdint>
#include <cstring>
#include <functional>
#include <map>
#include <memory>
#include <mutex>
#include <stdexcept>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <vector>

namespace pv3d
{
PXR_NAMESPACE_USING_DIRECTIVE

// ---------------------------------------------------------------------------------------------------------------------
// Errors
// ---------------------------------------------------------------------------------------------------------------------

/// Exception carrying a pv3d status code; converted to the status + thread-local message at the ABI boundary.
class Error : public std::runtime_error
{
public:
    Error(pv3d_status status, const std::string& message) : std::runtime_error(message), status_(status) {}
    pv3d_status Status() const noexcept { return status_; }

private:
    pv3d_status status_;
};

[[noreturn]] void Fail(pv3d_status status, const std::string& message);
void Require(bool condition, pv3d_status status, const std::string& message);
void RequireArg(const void* pointer, const char* name);

/// Sets the thread-local last error (empty clears it).
void SetLastError(const std::string& message) noexcept;
/// The thread-local last error (never NULL).
const char* LastErrorPointer() noexcept;

/// Runs body; maps exceptions to statuses and the thread-local message. Clears the last error on success.
pv3d_status Guarded(const char* function, const std::function<void()>& body) noexcept;
/// Runs body with hardware faults (access violations, stack overflows, ...) turned into a PV3D_E_FAULTED error. After a
/// fault the engine refuses every further call (EngineFaulted). Covers the calling thread only.
void RunContained(const std::function<void()>& body);
bool EngineFaulted() noexcept;

/// True after a successful pv3d_init.
bool IsInitialized() noexcept;
void RequireInitialized();

// ---------------------------------------------------------------------------------------------------------------------
// Two-call buffer protocol
// ---------------------------------------------------------------------------------------------------------------------

/// Packs strings as consecutive NUL-terminated UTF-8.
class PackedStrings
{
public:
    void Add(std::string_view value);
    const std::string& Bytes() const noexcept { return bytes_; }
    uint32_t Count() const noexcept { return count_; }

private:
    std::string bytes_;
    uint32_t count_ = 0;
};

/// Writes text (with terminator) using the two-call protocol; throws BUFFER_TOO_SMALL when needed.
void WriteText(const std::string& text, char* buffer, uint32_t capacity, uint32_t* required);
/// Writes a packed list (bytes already include terminators) and its count.
void WritePacked(const PackedStrings& list, char* buffer, uint32_t capacity, uint32_t* required, uint32_t* count);
/// Parses a packed input list of exactly `count` strings within `bytes`.
std::vector<std::string> ParsePacked(const char* data, uint32_t bytes, uint32_t count);

/// Parses and validates an absolute prim path (or "/" when allowRoot).
SdfPath ParsePrimPath(const char* text, bool allowRoot = false);
/// Converts a UTF-8 argument to std::string (throws INVALID_ARGUMENT for NULL/empty when required).
std::string ArgString(const char* text, const char* name, bool allowEmpty = false);

UsdTimeCode ToTimeCode(double timeCode) noexcept;
void StoreMatrix(const GfMatrix4d& matrix, float* out16) noexcept;
GfMatrix4d LoadMatrix(const float* in16) noexcept;
GfMatrix4d LoadMatrix(const double* in16) noexcept;

// ---------------------------------------------------------------------------------------------------------------------
// Diagnostics capture (TfDiagnosticMgr delegate, per thread)
// ---------------------------------------------------------------------------------------------------------------------

/// Collects TfWarnings and TfErrors raised on the current thread while alive (nested scopes are supported).
class DiagnosticCapture
{
public:
    DiagnosticCapture();
    ~DiagnosticCapture();
    DiagnosticCapture(const DiagnosticCapture&) = delete;
    DiagnosticCapture& operator=(const DiagnosticCapture&) = delete;

    /// Messages captured so far (warnings and errors, de-duplicated, at most 200).
    const std::vector<std::string>& Messages() const noexcept { return messages_; }
    void Add(const std::string& message);

private:
    DiagnosticCapture* previous_;
    std::vector<std::string> messages_;
};

void InstallDiagnosticDelegate();

// ---------------------------------------------------------------------------------------------------------------------
// Asset guard (guard.cpp)
// ---------------------------------------------------------------------------------------------------------------------

/// Returns true when the guard allows the (unresolved or resolved) asset path. Records nothing.
bool IsAssetPathAllowed(const std::string& assetPath);
/// Adds/removes an automatic share root for an open stage (refcounted); returns the root added ("" when local).
std::string AcquireShareRootFor(const std::string& rootLayerPath);
void ReleaseShareRoot(const std::string& root);
/// Tells the guard which document the calling thread works for: only that document's share root (""= a local document)
/// is allowed besides the explicit roots. GetStage sets it for the rest of the entry point; Guarded clears it.
void SetCurrentDocument(const std::string& shareRoot);
void ClearCurrentDocument() noexcept;
/// Sets the current document for a scope and restores the previous one.
class CurrentDocumentScope
{
public:
    explicit CurrentDocumentScope(const std::string& shareRoot);
    ~CurrentDocumentScope();
    CurrentDocumentScope(const CurrentDocumentScope&) = delete;
    CurrentDocumentScope& operator=(const CurrentDocumentScope&) = delete;

private:
    bool hadDocument_;
    std::string previous_;
};
/// True when a symbolic link or junction on the (local) path leads to a location the guard refuses.
bool CrossesRemoteLink(const std::string& absolutePath);
/// Counts the distinct layer files opened while alive; the resolver refuses layers beyond PV3D_MAX_LAYERS.
class LayerBudgetScope
{
public:
    LayerBudgetScope();
    ~LayerBudgetScope();
    LayerBudgetScope(const LayerBudgetScope&) = delete;
    LayerBudgetScope& operator=(const LayerBudgetScope&) = delete;
    bool Exceeded() const;
};
/// Registers a layer about to be opened (called by the resolver); false when the budget is used up.
bool CountOpenedLayer(const std::string& path);
void SetPolicy(const char* documentRoot, uint32_t flags);
uint32_t PolicyFlags() noexcept;
/// Records a refused asset (called by the resolver); collected by RefusedAssetScope.
void RecordRefusedAsset(const std::string& assetPath, const std::string& anchor);
/// Collects the assets refused while one document is opened or exported. The composition engine resolves on its own worker
/// threads, so the list is process-wide; the scope admits one operation at a time to keep the lists of documents on
/// different threads apart.
class RefusedAssetScope
{
public:
    RefusedAssetScope();
    RefusedAssetScope(const RefusedAssetScope&) = delete;
    RefusedAssetScope& operator=(const RefusedAssetScope&) = delete;
    /// Removes and returns the refused assets recorded so far.
    std::vector<std::string> Take() const;

private:
    std::unique_lock<std::recursive_mutex> lock_;
};
/// Verifies the guard resolver is active (returns false and a reason otherwise).
bool InstallGuardResolver(std::string& reason);
bool GuardResolverActive() noexcept;

// ---------------------------------------------------------------------------------------------------------------------
// Handles
// ---------------------------------------------------------------------------------------------------------------------

enum class HandleKind : uint8_t
{
    Stage = 1,
    Extraction = 2,
    Storm = 3,
};

/// Generation-checked handle table: [kind:8][generation:24][slot:32]; 0 is never issued.
template <typename T, HandleKind Kind>
class HandleTable
{
public:
    uint64_t Add(std::shared_ptr<T> object)
    {
        std::lock_guard lock(mutex_);
        uint32_t slot;
        if (!free_.empty())
        {
            slot = free_.back();
            free_.pop_back();
        }
        else
        {
            slot = static_cast<uint32_t>(entries_.size());
            entries_.push_back({});
        }
        Entry& entry = entries_[slot];
        entry.generation = (entry.generation + 1) & 0xFFFFFFu;
        if (entry.generation == 0)
        {
            entry.generation = 1;
        }
        entry.object = std::move(object);
        return (static_cast<uint64_t>(Kind) << 56) | (static_cast<uint64_t>(entry.generation) << 32) | slot;
    }

    std::shared_ptr<T> Get(uint64_t handle) const
    {
        std::lock_guard lock(mutex_);
        const Entry* entry = Find(handle);
        if (entry == nullptr)
        {
            Fail(PV3D_E_INVALID_HANDLE, "The handle is invalid, closed or stale.");
        }
        return entry->object;
    }

    std::shared_ptr<T> Remove(uint64_t handle)
    {
        std::lock_guard lock(mutex_);
        Entry* entry = const_cast<Entry*>(Find(handle));
        if (entry == nullptr)
        {
            Fail(PV3D_E_INVALID_HANDLE, "The handle is invalid, closed or stale.");
        }
        std::shared_ptr<T> object = std::move(entry->object);
        entry->object.reset();
        free_.push_back(static_cast<uint32_t>(handle & 0xFFFFFFFFu));
        return object;
    }

    std::vector<uint64_t> HandlesWhere(const std::function<bool(const T&)>& predicate) const
    {
        std::lock_guard lock(mutex_);
        std::vector<uint64_t> result;
        for (uint32_t slot = 0; slot < entries_.size(); ++slot)
        {
            const Entry& entry = entries_[slot];
            if (entry.object && predicate(*entry.object))
            {
                result.push_back((static_cast<uint64_t>(Kind) << 56) | (static_cast<uint64_t>(entry.generation) << 32) | slot);
            }
        }
        return result;
    }

private:
    struct Entry
    {
        uint32_t generation = 0;
        std::shared_ptr<T> object;
    };

    const Entry* Find(uint64_t handle) const
    {
        if (handle == 0 || static_cast<HandleKind>(handle >> 56) != Kind)
        {
            return nullptr;
        }
        const uint32_t slot = static_cast<uint32_t>(handle & 0xFFFFFFFFu);
        const uint32_t generation = static_cast<uint32_t>((handle >> 32) & 0xFFFFFFu);
        if (slot >= entries_.size() || entries_[slot].generation != generation || !entries_[slot].object)
        {
            return nullptr;
        }
        return &entries_[slot];
    }

    mutable std::mutex mutex_;
    std::vector<Entry> entries_;
    std::vector<uint32_t> free_;
};

// ---------------------------------------------------------------------------------------------------------------------
// Stage state
// ---------------------------------------------------------------------------------------------------------------------

/// Identifies the exact file a stage was read from or last saved to (size, last write time, file id).
struct FileSignature
{
    bool valid = false;
    uint64_t size = 0;
    uint64_t lastWrite = 0;
    uint64_t volume = 0;
    uint64_t fileId = 0;

    /// Reads the signature of a file (invalid when it cannot be opened).
    static FileSignature Of(const std::filesystem::path& path) noexcept;
    bool operator==(const FileSignature&) const = default;
};

/// A recorded pre-edit state (undo.cpp).
struct UndoRecord;

struct StageState
{
    UsdStageRefPtr stage;
    std::thread::id owner;
    uint32_t sourceFormat = PV3D_FORMAT_USDA;
    bool synthetic = false;
    std::string sourcePath;        // file opened (or "" for memory stages)
    FileSignature sourceFile;      // the file on disk when the stage was opened or last saved
    std::string shareRoot;         // automatic guard root acquired for this stage
    std::vector<std::string> warnings;
    std::map<uint64_t, std::shared_ptr<UndoRecord>> undo;
    uint64_t nextUndo = 1;
    std::unique_ptr<UsdGeomBBoxCache> bboxCache; // lazily created, cleared after edits
    std::unique_ptr<UsdGeomXformCache> xformCache;

    /// Drops cached bounds/transforms (after every edit).
    void InvalidateCaches();
    UsdGeomBBoxCache& BBoxCache(UsdTimeCode time);
    UsdGeomXformCache& XformCache(UsdTimeCode time);
    ~StageState();
};

/// Resolves a stage handle and checks thread affinity.
std::shared_ptr<StageState> GetStage(pv3d_stage handle);
UsdPrim GetPrim(const StageState& state, const char* primPath, bool allowRoot = false);

/// Formats a value for the Inspector (arrays summarised after `maxElements`).
std::string FormatValue(const VtValue& value, size_t maxElements, bool* truncated);

/// Stage up axis as PV3D_UP_AXIS_*.
uint32_t StageUpAxis(const UsdStageRefPtr& stage);

// Shared with the VDB helpers (vdb.cpp).
UsdStageRefPtr CreateVdbStage(const std::string& vdbPath, std::vector<std::string>& warnings);
void AuthorVolumeFromVdb(const UsdStageRefPtr& stage, const SdfPath& primPath, const std::string& vdbPath, const std::string& authoredPath);
void DefineDefaultVolumeMaterial(const UsdStageRefPtr& stage, const SdfPath& materialPath);

// Authoring helpers shared by edits (author.cpp).
void AuthorCamera(const UsdStageRefPtr& stage, const SdfPath& path, const pv3d_camera& camera, const float* cameraToWorld);
void WriteCameraAttributes(const UsdPrim& prim, const pv3d_camera& camera, double metersPerUnit);
/// Reads a UsdGeomCamera (EarliestTime: the first time sample when animated, else the default value).
pv3d_camera ReadCamera(const UsdPrim& prim, double metersPerUnit, UsdTimeCode time = UsdTimeCode::EarliestTime());
/// XYZ Euler angles (degrees, USD rotateXYZ order) of a pure rotation matrix (row-vector convention).
GfVec3f EulerXyzFromRotationMatrix(const GfMatrix4d& rotation);
/// Decomposes a local matrix into the common translate / rotateXYZ / scale (no pivot; shear is dropped).
void DecomposeToCommon(const GfMatrix4d& local, GfVec3d& translate, GfVec3f& rotateXyz, GfVec3f& scale);
void EnsureXformAncestors(const UsdStageRefPtr& stage, const SdfPath& path);

/// UTF-8 <-> filesystem paths.
std::filesystem::path PathFromUtf8(const std::string& utf8);
std::string PathToUtf8(const std::filesystem::path& path);
/// Lower-case extension without the dot.
std::string ExtensionOf(const std::string& path);
/// Creates a unique temporary file name next to `target` (same folder, so a final rename is atomic).
std::filesystem::path TempSibling(const std::filesystem::path& target, const std::string& suffix);
/// Atomically replaces `target` with `source`. An existing target keeps its security settings, attributes and named streams.
void ReplaceFileAtomic(const std::filesystem::path& source, const std::filesystem::path& target);

/// Prims released together with their stage handle (extractions, Storm renderers).
void ReleaseExtractionsOf(const StageState* state);
void ReleaseStormsOf(const StageState* state);

} // namespace pv3d
