namespace PreviewClone.Overlay.Commands;

/// <summary>Changes the z-order of items (bring to front, send backward, ...); undo restores the previous order.</summary>
public sealed class ReorderOverlayItemsCommand : OverlayCommandBase
{
    private readonly Guid[] _ids;
    private IReadOnlyList<Guid> _orderBefore = [];

    /// <summary>Initializes the command.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="ids">The items to move in the z-order.</param>
    /// <param name="operation">The z-order change.</param>
    public ReorderOverlayItemsCommand(OverlaySceneGraph graph, IEnumerable<Guid> ids, ZOrderOperation operation)
        : base(graph, operation switch
        {
            ZOrderOperation.BringToFront => "Bring to Front",
            ZOrderOperation.BringForward => "Bring Forward",
            ZOrderOperation.SendBackward => "Send Backward",
            _ => "Send to Back",
        })
    {
        ArgumentNullException.ThrowIfNull(ids);
        _ids = ids.Distinct().ToArray();
        Operation = operation;
    }

    /// <summary>Gets the z-order change.</summary>
    public ZOrderOperation Operation { get; }

    /// <summary>Gets the identifiers of the items that move in the z-order.</summary>
    public IReadOnlyList<Guid> ItemIds => _ids;

    /// <summary>Computes the new order for a z-order change.</summary>
    /// <param name="order">The current order (back to front).</param>
    /// <param name="moving">The items to move.</param>
    /// <param name="operation">The change.</param>
    /// <returns>The new order (back to front).</returns>
    public static IReadOnlyList<Guid> ComputeOrder(IReadOnlyList<Guid> order, IReadOnlySet<Guid> moving, ZOrderOperation operation)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(moving);
        var list = order.ToList();
        switch (operation)
        {
            case ZOrderOperation.BringToFront:
                return [.. list.Where(id => !moving.Contains(id)), .. list.Where(moving.Contains)];
            case ZOrderOperation.SendToBack:
                return [.. list.Where(moving.Contains), .. list.Where(id => !moving.Contains(id))];
            case ZOrderOperation.BringForward:
                for (var i = list.Count - 2; i >= 0; i--)
                {
                    if (moving.Contains(list[i]) && !moving.Contains(list[i + 1]))
                    {
                        (list[i], list[i + 1]) = (list[i + 1], list[i]);
                    }
                }

                return list;
            default:
                for (var i = 1; i < list.Count; i++)
                {
                    if (moving.Contains(list[i]) && !moving.Contains(list[i - 1]))
                    {
                        (list[i], list[i - 1]) = (list[i - 1], list[i]);
                    }
                }

                return list;
        }
    }

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _orderBefore = Graph.Items.Select(i => i.Id).ToArray();
        Graph.SetOrder(ComputeOrder(_orderBefore, _ids.ToHashSet(), Operation));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Graph.SetOrder(_orderBefore);
        return ValueTask.CompletedTask;
    }
}
