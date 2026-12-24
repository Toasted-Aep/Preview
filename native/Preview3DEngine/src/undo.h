// Undo records: the scene description an edit is about to change is copied into an anonymous layer first, so
// pv3d_edit_undo can restore it exactly (op stacks, connections, metadata, removed or created prims).
#pragma once

#include "internal.h"

#include <pxr/usd/sdf/primSpec.h>

namespace pv3d
{
struct UndoRecord
{
    enum class Kind
    {
        Properties, // selected property specs (+ prim fields) of one prim, children untouched
        Subtree,    // the whole prim spec subtree (removal)
        Created,    // a prim spec that did not exist (duplicate, add camera): restore removes it
        LayerField, // a pseudo-root field of the layer (upAxis, ...)
    };

    struct Entry
    {
        Kind kind = Kind::Properties;
        SdfPath path;
        bool existed = false;                         // prim spec existed in the edit layer
        SdfPath deepestExistingAncestor;              // for removing inert "over" specs created by the edit
        std::function<bool(const TfToken&)> matches;  // Properties: which property names were captured
        std::vector<std::pair<TfToken, VtValue>> fields; // prim (or layer) fields: empty VtValue = was absent
    };

    SdfLayerRefPtr layer;    // edit target layer
    SdfLayerRefPtr snapshot; // anonymous layer with the copies
    std::vector<Entry> entries;
};

/// Builds an undo record for one edit on the stage's current edit target layer.
class UndoBuilder
{
public:
    explicit UndoBuilder(StageState& state);
    /// Rolls the captured scene description back when the edit fails before Commit (exception safety).
    ~UndoBuilder();
    UndoBuilder(const UndoBuilder&) = delete;
    UndoBuilder& operator=(const UndoBuilder&) = delete;

    /// Captures the property specs of `path` whose names satisfy `matches`, plus the listed prim fields.
    void CaptureProperties(const SdfPath& path, std::function<bool(const TfToken&)> matches, const std::vector<TfToken>& primFields = {});
    /// Captures the whole prim spec subtree at `path` (or records its absence).
    void CaptureSubtree(const SdfPath& path);
    /// Records that `path` is about to be created.
    void MarkCreated(const SdfPath& path);
    /// Captures a layer (pseudo-root) metadata field.
    void CaptureLayerField(const TfToken& field);

    SdfLayerHandle Layer() const { return record_->layer; }

    /// Stores the record in the stage and returns its token (0 when outToken is NULL: the record is discarded).
    uint64_t Commit(uint64_t* outToken);

private:
    SdfPath DeepestExisting(const SdfPath& path) const;
    void EnsureSnapshotPrim(const SdfPath& path);

    StageState& state_;
    std::shared_ptr<UndoRecord> record_;
    bool committed_ = false;
};

/// Restores a record (reverse order of its entries).
void RestoreUndo(const UndoRecord& record);

} // namespace pv3d
