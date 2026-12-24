using System.Text.Json.Serialization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Overlay.Model;

/// <summary>
/// A sticky note: a fixed-size icon at <see cref="Rect"/> that expands into a popup showing the author, the dates and the
/// contents. The note colour is the style fill (yellow by default). Notes are moved, never resized.
/// </summary>
public sealed record StickyNoteItem : OverlayItem
{
    /// <summary>The default note colour.</summary>
    public static readonly ColorRgba DefaultNoteColor = new(0xFF, 0xE5, 0x6B, 255);

    /// <summary>The default style of a note (yellow fill, thin dark-yellow outline).</summary>
    public static readonly OverlayStyle DefaultNoteStyle = new()
    {
        StrokeColor = new ColorRgba(0xB8, 0x8A, 0x00, 255),
        StrokeWidth = 1,
        FillColor = DefaultNoteColor,
    };

    private readonly RectD _rect;
    private readonly string _contents = string.Empty;
    private readonly SizeD _popupSize = new(200, 120);

    /// <summary>Initializes a note with <see cref="DefaultNoteStyle"/>.</summary>
    public StickyNoteItem()
    {
        Style = DefaultNoteStyle;
    }

    /// <summary>Gets the icon rectangle (always normalised).</summary>
    public RectD Rect
    {
        get => _rect;
        init => _rect = value.Normalize();
    }

    /// <summary>Gets the note text (never <see langword="null"/>).</summary>
    public string Contents
    {
        get => _contents;
        init => _contents = value ?? string.Empty;
    }

    /// <summary>Gets the creation time, or <see langword="null"/> when unknown.</summary>
    public DateTimeOffset? Created { get; init; }

    /// <summary>Gets a value indicating whether the popup is expanded (PDF <c>/Open</c>).</summary>
    public bool IsExpanded { get; init; }

    /// <summary>Gets the popup size in document units (each side at least 1).</summary>
    public SizeD PopupSize
    {
        get => _popupSize;
        init => _popupSize = new SizeD(
            double.IsFinite(value.Width) ? Math.Max(1, value.Width) : 200,
            double.IsFinite(value.Height) ? Math.Max(1, value.Height) : 120);
    }

    /// <summary>Gets the note colour (the style fill, or <see cref="DefaultNoteColor"/>).</summary>
    [JsonIgnore]
    public ColorRgba NoteColor => Style.FillColor ?? DefaultNoteColor;

    /// <inheritdoc />
    public override OverlayItemKind Kind => OverlayItemKind.StickyNote;

    /// <inheritdoc />
    public override RectD Bounds => Rect;

    /// <inheritdoc />
    public override bool HasBoundsHandles => false;

    /// <inheritdoc />
    public override string DisplayName => "Note";

    /// <inheritdoc />
    /// <remarks>Notes keep their icon size: only the icon position follows the transform.</remarks>
    public override OverlayItem Transform(Matrix2D transform)
    {
        var center = transform.Transform(Rect.Center);
        return this with { Rect = new RectD(center.X - (Rect.Width / 2), center.Y - (Rect.Height / 2), Rect.Width, Rect.Height) };
    }
}
