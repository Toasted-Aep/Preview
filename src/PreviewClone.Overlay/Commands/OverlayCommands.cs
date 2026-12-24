using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;

namespace PreviewClone.Overlay.Commands;

/// <summary>
/// Factory helpers that build the undoable overlay commands for common edits. Each returns <see langword="null"/> when
/// there is nothing to do (no matching items, no change). Execute the result on the document's
/// <see cref="UnifiedCommandStack"/>.
/// </summary>
public static class OverlayCommands
{
    /// <summary>Creates a command adding items (selecting them).</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="items">The items.</param>
    /// <returns>The command, or <see langword="null"/> when <paramref name="items"/> is empty.</returns>
    public static IDocumentCommand? Add(OverlaySceneGraph graph, params IReadOnlyList<OverlayItem> items)
        => items is { Count: > 0 } ? new AddOverlayItemsCommand(graph, items) : null;

    /// <summary>Creates a command deleting items.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The identifiers (unknown ones are ignored).</param>
    /// <returns>The command, or <see langword="null"/> when none of the items exists.</returns>
    public static IDocumentCommand? Delete(OverlaySceneGraph graph, IEnumerable<Guid> ids)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var existing = ids.Where(graph.Contains).ToArray();
        return existing.Length > 0 ? new DeleteOverlayItemsCommand(graph, existing) : null;
    }

    /// <summary>Creates a command moving the movable items among <paramref name="ids"/> by a document-space offset.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The identifiers.</param>
    /// <param name="dx">The horizontal offset in document units.</param>
    /// <param name="dy">The vertical offset in document units.</param>
    /// <param name="gestureId">The gesture used to merge repeated moves (keyboard nudges), or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/>.</returns>
    public static IDocumentCommand? Move(OverlaySceneGraph graph, IEnumerable<Guid> ids, double dx, double dy, Guid? gestureId = null)
    {
        if (dx == 0 && dy == 0)
        {
            return null;
        }

        return Edit(graph, OverlayEditKind.Move, ids, item => item.IsMovable ? item.Translate(dx, dy) : item, gestureId);
    }

    /// <summary>Creates a command changing the style of items.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The identifiers.</param>
    /// <param name="change">The style change.</param>
    /// <param name="gestureId">The gesture used to merge a slider scrub, or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/>.</returns>
    public static IDocumentCommand? SetStyle(OverlaySceneGraph graph, IEnumerable<Guid> ids, Func<OverlayStyle, OverlayStyle> change, Guid? gestureId = null)
    {
        ArgumentNullException.ThrowIfNull(change);
        return Edit(graph, OverlayEditKind.StyleChange, ids, item => item with { Style = change(item.Style) }, gestureId);
    }

    /// <summary>Creates a command setting the text of a text box or the contents of a sticky note.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="id">The item.</param>
    /// <param name="text">The new text.</param>
    /// <param name="gestureId">The typing session used to merge keystrokes, or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/> when the item has no text or the text is unchanged.</returns>
    public static IDocumentCommand? SetText(OverlaySceneGraph graph, Guid id, string text, Guid? gestureId = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        return Edit(
            graph,
            OverlayEditKind.TextEdit,
            [id],
            item => item switch
            {
                TextBoxItem box => box with { Text = text },
                StickyNoteItem note => note with { Contents = text },
                FormTextItem form => form with { Text = text },
                _ => item,
            },
            gestureId);
    }

    /// <summary>
    /// Creates the command placing a vault signature (M3 Sign menu) as one undo step ("Add Signature"); the new item is
    /// selected.
    /// </summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="signature">The vault signature (normalised).</param>
    /// <param name="pageIndex">The page (or frame) index.</param>
    /// <param name="pageId">The stable PDF page id, or <see langword="null"/> for images.</param>
    /// <param name="target">The placement rectangle in document units (the signature is fitted into it, aspect kept); see <see cref="Interaction.SignaturePlacement"/>.</param>
    /// <param name="inkColor">The ink colour, or <see langword="null"/> for black.</param>
    /// <param name="modified">The modification time stamped on the item, or <see langword="null"/>.</param>
    /// <returns>The command (its <see cref="AddOverlayItemsCommand.Items"/> holds the placed <see cref="SignatureItem"/>).</returns>
    public static AddOverlayItemsCommand PlaceSignature(
        OverlaySceneGraph graph,
        VectorSignature signature,
        int pageIndex,
        Guid? pageId,
        RectD target,
        ColorRgba? inkColor = null,
        DateTimeOffset? modified = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(signature);
        var item = SignatureItem.Create(signature, target, graph.IsYAxisUp, inkColor) with
        {
            PageIndex = pageIndex,
            PageId = pageId,
            Modified = modified,
        };
        return new AddOverlayItemsCommand(graph, [item], select: true, description: "Add Signature");
    }

    /// <summary>
    /// Creates the command typing a value into a flat-form field (one undo step, "Fill Form Field"). An existing
    /// <see cref="FormTextItem"/> of the same field is edited instead of adding a second one; an empty value removes it.
    /// </summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="field">The virtual field (document space).</param>
    /// <param name="text">The value; <see langword="null"/> on a checkbox types <see cref="FormTextItem.CheckboxMark"/>.</param>
    /// <param name="pageId">The stable PDF page id, or <see langword="null"/>.</param>
    /// <param name="textColor">The text colour, or <see langword="null"/> for black.</param>
    /// <returns>The command, or <see langword="null"/> when nothing changes.</returns>
    public static IDocumentCommand? FillFormField(OverlaySceneGraph graph, VirtualFormField field, string? text, Guid? pageId = null, ColorRgba? textColor = null)
        => FillFormFields(graph, [(field, text)], pageId is null ? null : _ => pageId, textColor, "Fill Form Field");

    /// <summary>
    /// Creates one command filling several flat-form fields (AutoFill: all confident matches as one undo step).
    /// </summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="values">The fields and their values (see <see cref="FillFormField"/>).</param>
    /// <param name="pageIdOf">Resolves the stable page id of a page index, or <see langword="null"/>.</param>
    /// <param name="textColor">The text colour of new items, or <see langword="null"/> for black.</param>
    /// <param name="description">The undo description, or <see langword="null"/> for "AutoFill".</param>
    /// <returns>The command, or <see langword="null"/> when nothing changes.</returns>
    public static IDocumentCommand? FillFormFields(
        OverlaySceneGraph graph,
        IEnumerable<(VirtualFormField Field, string? Text)> values,
        Func<int, Guid?>? pageIdOf = null,
        ColorRgba? textColor = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(values);
        var commands = new List<IDocumentCommand>();
        var added = new List<OverlayItem>();
        var removed = new List<Guid>();
        var editedBefore = new List<OverlayItem>();
        var editedAfter = new List<OverlayItem>();
        foreach (var (field, text) in values)
        {
            ArgumentNullException.ThrowIfNull(field);
            var existing = graph.Items.OfType<FormTextItem>().FirstOrDefault(i => i.FieldId == field.Id);
            var value = text ?? (field.Kind == DetectedFormFieldKind.Checkbox ? FormTextItem.CheckboxMark : string.Empty);
            if (existing is not null)
            {
                if (value.Length == 0)
                {
                    removed.Add(existing.Id);
                }
                else if (!string.Equals(existing.Text, value, StringComparison.Ordinal))
                {
                    editedBefore.Add(existing);
                    editedAfter.Add(existing with { Text = value });
                }

                continue;
            }

            if (value.Length > 0)
            {
                added.Add(FormTextItem.FromField(field, value, textColor) with { PageId = pageIdOf?.Invoke(field.PageIndex) });
            }
        }

        if (editedBefore.Count > 0)
        {
            commands.Add(new EditOverlayItemsCommand(graph, OverlayEditKind.TextEdit, editedBefore, editedAfter, null, null));
        }

        if (removed.Count > 0)
        {
            commands.Add(new DeleteOverlayItemsCommand(graph, removed));
        }

        if (added.Count > 0)
        {
            commands.Add(new AddOverlayItemsCommand(graph, added, select: false, description: description ?? "AutoFill"));
        }

        return commands.Count switch
        {
            0 => null,
            1 when description is null => commands[0],
            _ => new CompositeCommand(description ?? "AutoFill", commands),
        };
    }

    /// <summary>Creates a command changing the ink colour of signatures and the text colour of form values.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The items (other kinds are ignored).</param>
    /// <param name="color">The new colour (alpha is ignored; opacity stays a style property).</param>
    /// <param name="gestureId">The merge gesture (colour well drags), or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/> when nothing changes.</returns>
    public static IDocumentCommand? SetInkColor(OverlaySceneGraph graph, IEnumerable<Guid> ids, ColorRgba color, Guid? gestureId = null)
    {
        var opaque = color.WithAlpha(255);
        return Edit(
            graph,
            OverlayEditKind.StyleChange,
            ids,
            item => item switch
            {
                SignatureItem signature => signature with { InkColor = opaque },
                FormTextItem form => form with { TextColor = opaque },
                _ => item,
            },
            gestureId,
            "Change Color");
    }

    /// <summary>Creates a command toggling a sketch between its recognised shape and the raw stroke.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="id">The sketch item.</param>
    /// <returns>The command, or <see langword="null"/> when the item is not a sketch with a recognised shape.</returns>
    public static IDocumentCommand? ToggleSketchRaw(OverlaySceneGraph graph, Guid id)
        => Edit(
            graph,
            OverlayEditKind.PropertyChange,
            [id],
            item => item is SketchItem { Shape: not null } sketch ? sketch with { ShowRaw = !sketch.ShowRaw } : item,
            null,
            graph.Find(id) is SketchItem { ShowRaw: false } ? "Show Raw Sketch" : "Show Recognized Shape");

    /// <summary>Creates a command expanding or collapsing a sticky note.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="id">The note.</param>
    /// <param name="expanded">Whether the note should be expanded.</param>
    /// <returns>The command, or <see langword="null"/>.</returns>
    public static IDocumentCommand? SetNoteExpanded(OverlaySceneGraph graph, Guid id, bool expanded)
        => Edit(
            graph,
            OverlayEditKind.PropertyChange,
            [id],
            item => item is StickyNoteItem note ? note with { IsExpanded = expanded } : item,
            null,
            expanded ? "Open Note" : "Close Note");

    /// <summary>Creates a command changing the z-order.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The items to move.</param>
    /// <param name="operation">The change.</param>
    /// <returns>The command, or <see langword="null"/> when the order would not change.</returns>
    public static IDocumentCommand? ChangeZOrder(OverlaySceneGraph graph, IEnumerable<Guid> ids, ZOrderOperation operation)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var set = ids.Where(graph.Contains).ToHashSet();
        if (set.Count == 0)
        {
            return null;
        }

        var current = graph.Items.Select(i => i.Id).ToArray();
        return ReorderOverlayItemsCommand.ComputeOrder(current, set, operation).SequenceEqual(current)
            ? null
            : new ReorderOverlayItemsCommand(graph, set, operation);
    }

    /// <summary>
    /// Creates a command pasting a clipboard payload produced by <see cref="OverlayItemSerializer.Serialize"/>. Items get
    /// new identities and are offset; pasted items become the selection.
    /// </summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="json">The clipboard text.</param>
    /// <param name="offset">The offset in document units.</param>
    /// <param name="targetPageIndex">The page to paste onto (PDF), or <see langword="null"/> to keep the copied pages.</param>
    /// <param name="targetPageId">The identifier of that page, or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/> when the text is not a payload, is empty or comes from another coordinate space.</returns>
    public static IDocumentCommand? Paste(OverlaySceneGraph graph, string? json, PointD offset, int? targetPageIndex = null, Guid? targetPageId = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!OverlayItemSerializer.TryDeserialize(json, out var payload) || payload.Items.Count == 0 || payload.Space != graph.Space)
        {
            return null;
        }

        var items = OverlayItemSerializer.PrepareForPaste(payload.Items, offset, targetPageIndex, targetPageId, DateTimeOffset.Now);
        return new AddOverlayItemsCommand(graph, items, select: true, description: "Paste");
    }

    /// <summary>Serialises the selected items for the clipboard.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <returns>The payload, or <see langword="null"/> when nothing is selected.</returns>
    public static string? CopySelection(OverlaySceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var selected = graph.GetSelectedItems();
        return selected.Count == 0 ? null : OverlayItemSerializer.Serialize(selected, graph.Space);
    }

    /// <summary>Creates an edit command by transforming existing items.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="kind">The edit kind.</param>
    /// <param name="ids">The items.</param>
    /// <param name="edit">The edit (return the argument unchanged to skip an item).</param>
    /// <param name="gestureId">The merge gesture, or <see langword="null"/>.</param>
    /// <param name="description">The undo description, or <see langword="null"/>.</param>
    /// <returns>The command, or <see langword="null"/> when no item changed.</returns>
    public static IDocumentCommand? Edit(
        OverlaySceneGraph graph,
        OverlayEditKind kind,
        IEnumerable<Guid> ids,
        Func<OverlayItem, OverlayItem> edit,
        Guid? gestureId = null,
        string? description = null)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(ids);
        ArgumentNullException.ThrowIfNull(edit);
        var before = new List<OverlayItem>();
        var after = new List<OverlayItem>();
        foreach (var id in ids.Distinct())
        {
            if (graph.Find(id) is not { } item)
            {
                continue;
            }

            var edited = edit(item);
            if (edited.Id != item.Id)
            {
                throw new InvalidOperationException("An edit must keep the item identifier.");
            }

            if (!Equals(edited, item))
            {
                before.Add(item);
                after.Add(edited);
            }
        }

        return before.Count == 0 ? null : new EditOverlayItemsCommand(graph, kind, before, after, gestureId, description);
    }
}
