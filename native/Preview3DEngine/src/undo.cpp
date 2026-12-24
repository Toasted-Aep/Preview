// Undo records (see undo.h) and pv3d_edit_undo / pv3d_edit_release.
#include "undo.h"

#include <pxr/usd/sdf/attributeSpec.h>
#include <pxr/usd/sdf/copyUtils.h>
#include <pxr/usd/sdf/propertySpec.h>

namespace pv3d
{
UndoBuilder::UndoBuilder(StageState& state) : state_(state), record_(std::make_shared<UndoRecord>())
{
    record_->layer = state.stage->GetEditTarget().GetLayer();
    Require(static_cast<bool>(record_->layer), PV3D_E_INVALID_OPERATION, "The stage has no edit target layer.");
    record_->snapshot = SdfLayer::CreateAnonymous("pv3d-undo.usda");
}

SdfPath UndoBuilder::DeepestExisting(const SdfPath& path) const
{
    for (SdfPath p = path; !p.IsEmpty() && p != SdfPath::AbsoluteRootPath(); p = p.GetParentPath())
    {
        if (record_->layer->GetPrimAtPath(p))
        {
            return p;
        }
    }
    return SdfPath::AbsoluteRootPath();
}

void UndoBuilder::EnsureSnapshotPrim(const SdfPath& path)
{
    if (!record_->snapshot->GetPrimAtPath(path))
    {
        SdfCreatePrimInLayer(record_->snapshot, path);
    }
}

void UndoBuilder::CaptureProperties(const SdfPath& path, std::function<bool(const TfToken&)> matches, const std::vector<TfToken>& primFields)
{
    UndoRecord::Entry entry;
    entry.kind = UndoRecord::Kind::Properties;
    entry.path = path;
    entry.matches = std::move(matches);
    const SdfPrimSpecHandle spec = record_->layer->GetPrimAtPath(path);
    entry.existed = static_cast<bool>(spec);
    entry.deepestExistingAncestor = DeepestExisting(path);
    EnsureSnapshotPrim(path);
    if (spec)
    {
        for (const SdfPropertySpecHandle& property : spec->GetProperties())
        {
            if (entry.matches(property->GetNameToken()))
            {
                const SdfPath propertyPath = path.AppendProperty(property->GetNameToken());
                Require(SdfCopySpec(record_->layer, propertyPath, record_->snapshot, propertyPath), PV3D_E_INTERNAL,
                        "Cannot record '" + propertyPath.GetString() + "' for undo.");
            }
        }
        for (const TfToken& field : primFields)
        {
            entry.fields.emplace_back(field, record_->layer->GetField(path, field));
        }
    }
    else
    {
        for (const TfToken& field : primFields)
        {
            entry.fields.emplace_back(field, VtValue());
        }
    }
    record_->entries.push_back(std::move(entry));
}

void UndoBuilder::CaptureSubtree(const SdfPath& path)
{
    UndoRecord::Entry entry;
    entry.kind = UndoRecord::Kind::Subtree;
    entry.path = path;
    entry.existed = static_cast<bool>(record_->layer->GetPrimAtPath(path));
    entry.deepestExistingAncestor = DeepestExisting(path);
    if (entry.existed)
    {
        if (path.GetParentPath() != SdfPath::AbsoluteRootPath())
        {
            EnsureSnapshotPrim(path.GetParentPath());
        }
        Require(SdfCopySpec(record_->layer, path, record_->snapshot, path), PV3D_E_INTERNAL, "Cannot record '" + path.GetString() + "' for undo.");
        // Remember the position among siblings.
        const SdfPath parent = path.GetParentPath();
        entry.fields.emplace_back(TfToken("primOrder"), record_->layer->GetField(parent, SdfFieldKeys->PrimOrder));
    }
    record_->entries.push_back(std::move(entry));
}

void UndoBuilder::MarkCreated(const SdfPath& path)
{
    UndoRecord::Entry entry;
    entry.kind = UndoRecord::Kind::Created;
    entry.path = path;
    entry.existed = static_cast<bool>(record_->layer->GetPrimAtPath(path));
    entry.deepestExistingAncestor = DeepestExisting(path.GetParentPath());
    record_->entries.push_back(std::move(entry));
}

void UndoBuilder::CaptureLayerField(const TfToken& field)
{
    UndoRecord::Entry entry;
    entry.kind = UndoRecord::Kind::LayerField;
    entry.path = SdfPath::AbsoluteRootPath();
    entry.fields.emplace_back(field, record_->layer->GetField(SdfPath::AbsoluteRootPath(), field));
    record_->entries.push_back(std::move(entry));
}

uint64_t UndoBuilder::Commit(uint64_t* outToken)
{
    committed_ = true;
    state_.InvalidateCaches();
    if (outToken == nullptr)
    {
        return 0;
    }
    const uint64_t token = state_.nextUndo++;
    state_.undo.emplace(token, record_);
    *outToken = token;
    return token;
}

namespace
{
void RemoveInertAncestors(const SdfLayerHandle& layer, const SdfPath& from, const SdfPath& stopAt)
{
    for (SdfPath p = from; !p.IsEmpty() && p != SdfPath::AbsoluteRootPath() && p != stopAt;
         p = p.GetParentPath())
    {
        const SdfPrimSpecHandle spec = layer->GetPrimAtPath(p);
        if (!spec)
        {
            continue;
        }
        if (!spec->IsInert(/*ignoreChildren=*/false))
        {
            break;
        }
        layer->RemovePrimIfInert(spec);
    }
}

void RemovePrimSpec(const SdfLayerHandle& layer, const SdfPath& path)
{
    const SdfPrimSpecHandle spec = layer->GetPrimAtPath(path);
    if (!spec)
    {
        return;
    }
    const SdfPath parent = path.GetParentPath();
    if (parent == SdfPath::AbsoluteRootPath())
    {
        layer->GetPseudoRoot()->RemoveNameChild(spec);
    }
    else
    {
        layer->GetPrimAtPath(parent)->RemoveNameChild(spec);
    }
}

void RestoreEntry(const UndoRecord& record, const UndoRecord::Entry& entry)
{
    const SdfLayerHandle layer = record.layer;
    switch (entry.kind)
    {
    case UndoRecord::Kind::Properties:
    {
        SdfPrimSpecHandle spec = layer->GetPrimAtPath(entry.path);
        if (spec)
        {
            std::vector<SdfPropertySpecHandle> remove;
            for (const SdfPropertySpecHandle& property : spec->GetProperties())
            {
                if (entry.matches(property->GetNameToken()))
                {
                    remove.push_back(property);
                }
            }
            for (const SdfPropertySpecHandle& property : remove)
            {
                spec->RemoveProperty(property);
            }
        }
        const SdfPrimSpecHandle saved = record.snapshot->GetPrimAtPath(entry.path);
        if (saved && !saved->GetProperties().empty())
        {
            if (!spec)
            {
                spec = SdfCreatePrimInLayer(layer, entry.path);
            }
            for (const SdfPropertySpecHandle& property : saved->GetProperties())
            {
                const SdfPath propertyPath = entry.path.AppendProperty(property->GetNameToken());
                Require(SdfCopySpec(record.snapshot, propertyPath, layer, propertyPath), PV3D_E_INTERNAL, "Cannot restore '" + propertyPath.GetString() + "'.");
            }
        }
        for (const auto& [field, value] : entry.fields)
        {
            if (!layer->GetPrimAtPath(entry.path))
            {
                break;
            }
            if (value.IsEmpty())
            {
                layer->EraseField(entry.path, field);
            }
            else
            {
                layer->SetField(entry.path, field, value);
            }
        }
        if (!entry.existed)
        {
            RemoveInertAncestors(layer, entry.path, entry.deepestExistingAncestor);
        }
        break;
    }
    case UndoRecord::Kind::Subtree:
    {
        RemovePrimSpec(layer, entry.path);
        if (entry.existed)
        {
            const SdfPath parent = entry.path.GetParentPath();
            if (parent != SdfPath::AbsoluteRootPath() && !layer->GetPrimAtPath(parent))
            {
                SdfCreatePrimInLayer(layer, parent);
            }
            Require(SdfCopySpec(record.snapshot, entry.path, layer, entry.path), PV3D_E_INTERNAL, "Cannot restore '" + entry.path.GetString() + "'.");
            for (const auto& [field, value] : entry.fields)
            {
                (void)field;
                if (value.IsEmpty())
                {
                    layer->EraseField(parent, SdfFieldKeys->PrimOrder);
                }
                else
                {
                    layer->SetField(parent, SdfFieldKeys->PrimOrder, value);
                }
            }
        }
        break;
    }
    case UndoRecord::Kind::Created:
        if (!entry.existed)
        {
            RemovePrimSpec(layer, entry.path);
            RemoveInertAncestors(layer, entry.path.GetParentPath(), entry.deepestExistingAncestor);
        }
        break;
    case UndoRecord::Kind::LayerField:
        for (const auto& [field, value] : entry.fields)
        {
            if (value.IsEmpty())
            {
                layer->EraseField(SdfPath::AbsoluteRootPath(), field);
            }
            else
            {
                layer->SetField(SdfPath::AbsoluteRootPath(), field, value);
            }
        }
        break;
    }
}
} // namespace

UndoBuilder::~UndoBuilder()
{
    if (committed_ || record_->entries.empty())
    {
        return;
    }
    try
    {
        RestoreUndo(*record_);
    }
    catch (...)
    {
        // Best effort: the edit already failed and reports its own error.
    }
    state_.InvalidateCaches();
}

void RestoreUndo(const UndoRecord& record)
{
    SdfChangeBlock block;
    for (auto it = record.entries.rbegin(); it != record.entries.rend(); ++it)
    {
        RestoreEntry(record, *it);
    }
}

} // namespace pv3d

using namespace pv3d;

extern "C" {

PV3D_API pv3d_status pv3d_edit_undo(pv3d_stage stage, uint64_t undoToken) noexcept
{
    return Guarded("pv3d_edit_undo", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        const auto found = state->undo.find(undoToken);
        Require(found != state->undo.end(), PV3D_E_NOT_FOUND, "Unknown or already used undo token.");
        const std::shared_ptr<UndoRecord> record = found->second;
        state->undo.erase(found);
        RestoreUndo(*record);
        state->InvalidateCaches();
    });
}

PV3D_API pv3d_status pv3d_edit_release(pv3d_stage stage, uint64_t undoToken) noexcept
{
    return Guarded("pv3d_edit_release", [&] {
        const std::shared_ptr<StageState> state = GetStage(stage);
        if (undoToken != 0)
        {
            state->undo.erase(undoToken);
        }
    });
}

} // extern "C"
