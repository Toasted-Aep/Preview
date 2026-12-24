using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Scene3D;

/// <summary>The pointer buttons held when a viewport gesture starts (touch and pen contacts count as <see cref="Primary"/>).</summary>
[Flags]
public enum ViewportButtons
{
    /// <summary>No button.</summary>
    None = 0,

    /// <summary>The left button, a finger or the pen tip.</summary>
    Primary = 1,

    /// <summary>The right button.</summary>
    Secondary = 2,

    /// <summary>The middle button.</summary>
    Middle = 4,
}

/// <summary>The keyboard modifiers that change what a viewport gesture does.</summary>
[Flags]
public enum ViewportModifiers
{
    /// <summary>No modifier.</summary>
    None = 0,

    /// <summary>Shift: a drag pans, a click adds to the selection.</summary>
    Shift = 1,

    /// <summary>Alt: a click selects the exact sub-mesh.</summary>
    Alt = 2,

    /// <summary>Ctrl.</summary>
    Control = 4,
}

/// <summary>What a pointer drag in the 3D viewport does.</summary>
public enum ViewportDragKind
{
    /// <summary>Nothing: no gesture is running.</summary>
    None,

    /// <summary>Orbits the camera.</summary>
    Orbit,

    /// <summary>Pans the camera.</summary>
    Pan,

    /// <summary>Belongs to the tool that took the press (gizmo handles).</summary>
    Tool,
}

/// <summary>What releasing the pointer means.</summary>
public enum ViewportReleaseAction
{
    /// <summary>The end of a camera drag.</summary>
    None,

    /// <summary>A click with the primary button (selection), whatever modifiers are held.</summary>
    Click,

    /// <summary>A click with the secondary button (context menu).</summary>
    ContextMenu,

    /// <summary>The end of the tool's drag.</summary>
    Tool,
}

/// <summary>
/// Decides what a press, move and release in the 3D viewport mean (M4-DESIGN §6/§7): left-drag orbits; right-, middle- or
/// Shift+left-drag pans; a press that is released without passing the click slop is a click, <b>also</b> when Shift or
/// Alt+Shift is held (add to the selection, select the material). UI-free, so the real pointer handlers and the tests run
/// the same decisions.
/// </summary>
public sealed class ViewportGesture
{
    private ViewportButtons _buttons;
    private PointD _press;
    private PointD _last;

    /// <summary>Gets a value indicating whether a gesture is running.</summary>
    public bool IsActive => Kind != ViewportDragKind.None;

    /// <summary>Gets what the running gesture does when it moves.</summary>
    public ViewportDragKind Kind { get; private set; }

    /// <summary>Gets the modifiers held at the press; a click uses these, not the ones held at the release.</summary>
    public ViewportModifiers Modifiers { get; private set; }

    /// <summary>Gets a value indicating whether the pointer left the click slop, which makes the gesture a drag.</summary>
    public bool HasMoved { get; private set; }

    /// <summary>Starts a gesture.</summary>
    /// <param name="position">The pointer position in viewport pixels.</param>
    /// <param name="buttons">The buttons held.</param>
    /// <param name="modifiers">The keyboard modifiers held.</param>
    /// <param name="toolTookPress">Whether the viewport tool (a gizmo handle) took the press.</param>
    /// <returns>Whether a gesture started (capture the pointer).</returns>
    public bool Press(PointD position, ViewportButtons buttons, ViewportModifiers modifiers, bool toolTookPress)
    {
        _press = position;
        _last = position;
        _buttons = buttons;
        Modifiers = modifiers;
        HasMoved = false;
        Kind = toolTookPress ? ViewportDragKind.Tool
            : (buttons & (ViewportButtons.Secondary | ViewportButtons.Middle)) != 0 ? ViewportDragKind.Pan
            : (buttons & ViewportButtons.Primary) == 0 ? ViewportDragKind.None
            : (modifiers & ViewportModifiers.Shift) != 0 ? ViewportDragKind.Pan
            : ViewportDragKind.Orbit;
        return IsActive;
    }

    /// <summary>Continues the gesture.</summary>
    /// <param name="position">The pointer position in viewport pixels.</param>
    /// <param name="slop">The distance in pixels the pointer may move on an axis before the gesture becomes a drag.</param>
    /// <param name="delta">The movement to apply to the camera since the last call (zero inside the slop and for tools).</param>
    /// <returns>Whether the camera should move by <paramref name="delta"/>.</returns>
    public bool Move(PointD position, double slop, out PointD delta)
    {
        delta = default;
        if (!IsActive)
        {
            return false;
        }

        HasMoved |= Math.Abs(position.X - _press.X) > slop || Math.Abs(position.Y - _press.Y) > slop;
        if (!HasMoved || Kind == ViewportDragKind.Tool)
        {
            return false;
        }

        delta = new PointD(position.X - _last.X, position.Y - _last.Y);
        _last = position;
        return true;
    }

    /// <summary>Ends the gesture.</summary>
    /// <returns>What the release means.</returns>
    public ViewportReleaseAction Release()
    {
        var action = Kind == ViewportDragKind.Tool ? ViewportReleaseAction.Tool
            : Kind == ViewportDragKind.None || HasMoved ? ViewportReleaseAction.None
            : (_buttons & ViewportButtons.Primary) != 0 ? ViewportReleaseAction.Click
            : (_buttons & ViewportButtons.Secondary) != 0 ? ViewportReleaseAction.ContextMenu
            : ViewportReleaseAction.None;
        Kind = ViewportDragKind.None;
        return action;
    }

    /// <summary>Abandons the gesture (the pointer capture was lost).</summary>
    /// <returns>Whether the tool owned it and must cancel its drag.</returns>
    public bool Cancel()
    {
        var tool = Kind == ViewportDragKind.Tool;
        Kind = ViewportDragKind.None;
        return tool;
    }
}
