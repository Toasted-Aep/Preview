using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Interaction;

/// <summary>Tunables of the <see cref="ToolController"/>. Sizes are in screen pixels unless stated otherwise.</summary>
public sealed record ToolControllerOptions
{
    /// <summary>Gets the default options.</summary>
    public static ToolControllerOptions Default { get; } = new();

    /// <summary>Gets the handle and item pick tolerance.</summary>
    public double HitTolerancePixels { get; init; } = OverlayHitTester.DefaultTolerancePixels;

    /// <summary>Gets the distance the pointer must travel before a press becomes a drag.</summary>
    public double DragThresholdPixels { get; init; } = 3;

    /// <summary>Gets the minimum distance between two recorded ink samples.</summary>
    public double InkSampleSpacingPixels { get; init; } = 0.75;

    /// <summary>Gets the size of a rectangle-like shape created with a click instead of a drag.</summary>
    public double DefaultShapeWidthPixels { get; init; } = 120;

    /// <summary>Gets the height of a rectangle-like shape created with a click.</summary>
    public double DefaultShapeHeightPixels { get; init; } = 80;

    /// <summary>Gets the length of a line or arrow created with a click.</summary>
    public double DefaultLineLengthPixels { get; init; } = 120;

    /// <summary>Gets the radius of a loupe created with a click.</summary>
    public double DefaultLoupeRadiusPixels { get; init; } = 70;

    /// <summary>Gets the width of a text box created with a click.</summary>
    public double DefaultTextBoxWidthPixels { get; init; } = 160;

    /// <summary>Gets the height of a text box created with a click.</summary>
    public double DefaultTextBoxHeightPixels { get; init; } = 36;

    /// <summary>Gets the sticky note icon size in document units (points on PDF pages).</summary>
    public double NoteIconSize { get; init; } = 24;

    /// <summary>Gets the default corner radius of a new rounded rectangle.</summary>
    public double DefaultCornerRadiusPixels { get; init; } = 12;

    /// <summary>Gets the default text of a new text box.</summary>
    public string DefaultText { get; init; } = "Text";

    /// <summary>Gets the font family of new text boxes.</summary>
    public string FontFamily { get; init; } = TextBoxItem.DefaultFontFamily;

    /// <summary>Gets the font size (document units) of new text boxes.</summary>
    public double FontSize { get; init; } = 14;

    /// <summary>Gets the time window in which repeated keyboard nudges merge into one undo step.</summary>
    public TimeSpan NudgeMergeWindow { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>Gets the colour of new underline and strike-through markup.</summary>
    public ColorRgba TextLineColor { get; init; } = ColorRgba.MarkupRed;

    /// <summary>Gets the clock used for modification stamps and nudge merging.</summary>
    public TimeProvider TimeProvider { get; init; } = TimeProvider.System;
}
