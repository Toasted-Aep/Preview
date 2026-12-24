using PreviewClone.Core.Commands;

namespace PreviewClone.Overlay.Commands;

/// <summary>
/// Finds the overlay page (PDF page index, or the frame index of a multi-frame image) an overlay command edits, so the
/// App can tie the command to that frame on the undo stack (<see cref="FrameScopedCommand"/>).
/// </summary>
public static class OverlayCommandPages
{
    /// <summary>
    /// Returns the page index shared by every item <paramref name="command"/> adds, edits, deletes or reorders. Call it
    /// before the command first executes: deleted and reordered items are looked up in <paramref name="graph"/>.
    /// </summary>
    /// <param name="command">The command (frame-scoped wrappers and composites are looked through).</param>
    /// <param name="graph">The scene graph the command edits.</param>
    /// <returns>The page index, or <see langword="null"/> when the command is not an overlay command, touches no known item
    /// or touches items on several pages.</returns>
    public static int? ResolvePageIndex(IDocumentCommand command, OverlaySceneGraph graph)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(graph);
        var pages = new HashSet<int>();
        Collect(command, graph, pages);
        return pages.Count == 1 ? pages.First() : null;
    }

    private static void Collect(IDocumentCommand command, OverlaySceneGraph graph, HashSet<int> pages)
    {
        switch (FrameScopedCommand.Unwrap(command))
        {
            case AddOverlayItemsCommand add:
                pages.UnionWith(add.Items.Select(i => i.PageIndex));
                break;
            case EditOverlayItemsCommand edit:
                pages.UnionWith(edit.Before.Select(i => i.PageIndex));
                break;
            case DeleteOverlayItemsCommand delete:
                AddExisting(delete.ItemIds, graph, pages);
                break;
            case ReorderOverlayItemsCommand reorder:
                AddExisting(reorder.ItemIds, graph, pages);
                break;
            case CompositeCommand composite:
                foreach (var child in composite.Children)
                {
                    Collect(child, graph, pages);
                }

                break;
        }
    }

    private static void AddExisting(IEnumerable<Guid> ids, OverlaySceneGraph graph, HashSet<int> pages)
    {
        foreach (var id in ids)
        {
            if (graph.Find(id) is { } item)
            {
                pages.Add(item.PageIndex);
            }
        }
    }
}
