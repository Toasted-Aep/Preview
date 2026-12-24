using PreviewClone.Core.Commands;

namespace PreviewClone.Overlay.Commands;

/// <summary>The kind of an item edit, used for undo descriptions and to decide which edits may merge.</summary>
public enum OverlayEditKind
{
    /// <summary>Items were moved.</summary>
    Move,

    /// <summary>Items were resized with a blue bounds handle.</summary>
    Resize,

    /// <summary>A green parametric handle was dragged (curve, corner radius, vertex, tail, inner radius, magnification).</summary>
    ParametricEdit,

    /// <summary>The style (colour, stroke, fill, opacity, shadow, font) changed.</summary>
    StyleChange,

    /// <summary>Text content changed.</summary>
    TextEdit,

    /// <summary>Any other property change (sketch raw/shape toggle, note expansion, ...).</summary>
    PropertyChange,
}

/// <summary>Changes of the z-order.</summary>
public enum ZOrderOperation
{
    /// <summary>Move to the very front.</summary>
    BringToFront,

    /// <summary>Move one step towards the front.</summary>
    BringForward,

    /// <summary>Move one step towards the back.</summary>
    SendBackward,

    /// <summary>Move to the very back.</summary>
    SendToBack,
}

/// <summary>Base class of the undoable overlay commands (category <see cref="CommandCategory.Vector"/>).</summary>
public abstract class OverlayCommandBase : DocumentCommand
{
    /// <summary>Initializes the command.</summary>
    /// <param name="graph">The scene graph the command edits.</param>
    /// <param name="description">The undo description.</param>
    protected OverlayCommandBase(OverlaySceneGraph graph, string description)
        : base(description, CommandCategory.Vector)
    {
        ArgumentNullException.ThrowIfNull(graph);
        Graph = graph;
    }

    /// <summary>Gets the scene graph the command edits.</summary>
    public OverlaySceneGraph Graph { get; }

    /// <summary>Describes a set of items for an undo description ("Rectangle", "3 Items").</summary>
    /// <param name="displayNames">The display names of the items.</param>
    /// <returns>The phrase.</returns>
    protected static string DescribeItems(IReadOnlyCollection<string> displayNames)
        => displayNames.Count == 1 ? displayNames.First() : $"{displayNames.Count} Items";
}
