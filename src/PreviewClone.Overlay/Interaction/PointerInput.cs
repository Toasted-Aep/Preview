using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Interaction;

/// <summary>Keyboard modifiers held during a pointer event.</summary>
[Flags]
public enum PointerModifiers
{
    /// <summary>No modifier.</summary>
    None = 0,

    /// <summary>Shift: proportional resize, 45-degree angle snapping, axis-constrained move, add to selection.</summary>
    Shift = 1,

    /// <summary>Alt: resize from the centre; Alt-click on a polygon vertex removes it.</summary>
    Alt = 2,

    /// <summary>Ctrl: toggle selection.</summary>
    Control = 4,
}

/// <summary>The input device that produced a pointer event.</summary>
public enum PointerDeviceKind
{
    /// <summary>Mouse or trackpad.</summary>
    Mouse,

    /// <summary>Pen (Windows Ink; reports pressure).</summary>
    Pen,

    /// <summary>Touch.</summary>
    Touch,
}

/// <summary>One pointer sample in screen pixels.</summary>
/// <param name="Position">The position in screen pixels relative to the canvas (the space of <c>IDocumentCoordinateMapper</c>).</param>
/// <param name="Modifiers">The modifiers held.</param>
/// <param name="Pressure">The pen pressure in [0, 1] (<see cref="Model.InkPoint.DefaultPressure"/> for mouse and touch).</param>
/// <param name="Device">The device kind.</param>
/// <param name="ClickCount">The click count of a press (2 for a double-click); ignored for moves and releases.</param>
public readonly record struct PointerInput(
    PointD Position,
    PointerModifiers Modifiers = PointerModifiers.None,
    double Pressure = Model.InkPoint.DefaultPressure,
    PointerDeviceKind Device = PointerDeviceKind.Mouse,
    int ClickCount = 1)
{
    /// <summary>Gets a value indicating whether Shift is held.</summary>
    public bool Shift => (Modifiers & PointerModifiers.Shift) != 0;

    /// <summary>Gets a value indicating whether Alt is held.</summary>
    public bool Alt => (Modifiers & PointerModifiers.Alt) != 0;

    /// <summary>Gets a value indicating whether Ctrl is held.</summary>
    public bool Control => (Modifiers & PointerModifiers.Control) != 0;

    /// <summary>Creates a sample at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    /// <param name="x">The x position in screen pixels.</param>
    /// <param name="y">The y position in screen pixels.</param>
    /// <param name="modifiers">The modifiers.</param>
    /// <returns>The sample.</returns>
    public static PointerInput At(double x, double y, PointerModifiers modifiers = PointerModifiers.None) => new(new PointD(x, y), modifiers);
}
