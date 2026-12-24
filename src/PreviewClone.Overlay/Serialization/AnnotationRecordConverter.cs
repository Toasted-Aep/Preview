using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Serialization;

/// <summary>
/// Converts overlay items to and from the engine-neutral <see cref="AnnotationRecord"/> exchange DTO.
/// </summary>
/// <remarks>
/// <para><b>Lossless kinds</b> (PDF has them): line, arrow (straight and curved; a curved arrow travels as a flattened
/// polyline whose middle vertex is the curve's midpoint, so the bend is recovered exactly), rectangle (/Square), oval
/// (/Circle), polygon, freehand ink, text box (/FreeText), sticky note (/Text), text markup and staged redaction.</para>
/// <para><b>Approximated kinds</b> (PDF lacks them) are written as the closest standard kind and come back as that
/// kind — nothing private is hidden in <c>/Contents</c>: rounded rectangle, speech bubble and star become a /Polygon of
/// their outline; loupe becomes a /Circle of its ring; highlight mask becomes a /Square around the spotlight; a sketch
/// is written as whatever it currently displays (its recognised shape, or /Ink for the raw stroke). See
/// <see cref="Describe"/> for the full table.</para>
/// <para><b>Style</b>: <see cref="OverlayStyle.Opacity"/> is folded into the stroke and fill alpha and recovered from the
/// stroke alpha (exact for opaque stroke colours); dash pattern and shadow are not carried by the record. A text box carries
/// how its text is set (<see cref="AnnotationRecord.TextLayout"/>) and the dash pattern of its border; its opacity comes back
/// as the highest alpha of its text, border and fill, so what is seen is the same for any mix of them.</para>
/// </remarks>
public class AnnotationRecordConverter
{
    /// <summary>The number of segments a curved arrow is flattened into (even, so the middle vertex is the curve midpoint).</summary>
    public const int CurvedArrowSegments = 16;

    /// <summary>The flattening tolerance (document units) for outlines written as polygons.</summary>
    public const double OutlineTolerance = 0.25;

    private static readonly Dictionary<OverlayItemKind, AnnotationConversionInfo> Table = new()
    {
        [OverlayItemKind.Line] = new(OverlayItemKind.Line, AnnotationKind.Line, true, null),
        [OverlayItemKind.Arrow] = new(OverlayItemKind.Arrow, AnnotationKind.Arrow, true, "Only the end head is written (as an arrow line ending); start head and head style are not carried."),
        [OverlayItemKind.Rectangle] = new(OverlayItemKind.Rectangle, AnnotationKind.Square, true, null),
        [OverlayItemKind.RoundedRectangle] = new(OverlayItemKind.RoundedRectangle, AnnotationKind.Polygon, false, "Written as a /Polygon of the flattened outline; the corner radius stops being an editable parameter."),
        [OverlayItemKind.Oval] = new(OverlayItemKind.Oval, AnnotationKind.Circle, true, null),
        [OverlayItemKind.SpeechBubble] = new(OverlayItemKind.SpeechBubble, AnnotationKind.Polygon, false, "Written as a /Polygon of the outline including the tail; tail tip and corner radius stop being editable parameters."),
        [OverlayItemKind.Star] = new(OverlayItemKind.Star, AnnotationKind.Polygon, false, "Written as a /Polygon of its vertices; point count and inner-radius ratio stop being editable parameters."),
        [OverlayItemKind.Polygon] = new(OverlayItemKind.Polygon, AnnotationKind.Polygon, true, null),
        [OverlayItemKind.Freehand] = new(OverlayItemKind.Freehand, AnnotationKind.Ink, true, "Per-point pen pressure is not carried by /Ink; strokes come back at uniform width."),
        [OverlayItemKind.Sketch] = new(OverlayItemKind.Sketch, AnnotationKind.Ink, false, "Written as the currently displayed form (the recognised shape's own kind, or /Ink for the raw stroke); the retained raw stroke and the toggle are dropped."),
        [OverlayItemKind.TextBox] = new(OverlayItemKind.TextBox, AnnotationKind.FreeText, true, "The text colour travels as the stroke colour, a different border colour separately; the shadow of the border is not carried."),
        [OverlayItemKind.StickyNote] = new(OverlayItemKind.StickyNote, AnnotationKind.Note, true, "Creation date and popup size are not carried by the exchange record."),
        [OverlayItemKind.Loupe] = new(OverlayItemKind.Loupe, AnnotationKind.Circle, false, "Written as a /Circle of the loupe ring; the magnified content and magnification are lost."),
        [OverlayItemKind.HighlightMask] = new(OverlayItemKind.HighlightMask, AnnotationKind.Square, false, "Written as a /Square outlining the spotlight; the dimmed surround, spotlight shape and dim opacity are lost."),
        [OverlayItemKind.TextMarkup] = new(OverlayItemKind.TextMarkup, AnnotationKind.Highlight, true, null),
        [OverlayItemKind.StagedRedaction] = new(OverlayItemKind.StagedRedaction, AnnotationKind.Redact, true, null),
        [OverlayItemKind.PreservedAnnotation] = new(OverlayItemKind.PreservedAnnotation, AnnotationKind.Stamp, true, null),
        [OverlayItemKind.Signature] = new(OverlayItemKind.Signature, AnnotationKind.Stamp, true, "Written as a /Stamp with a generated vector appearance (filled paths) and the PreviewClone signature marker; the vault snapshot itself is not stored (the vault id and the outlines are)."),
        [OverlayItemKind.FormText] = new(OverlayItemKind.FormText, AnnotationKind.FreeText, true, "Written as a borderless /FreeText with the PreviewClone form-text marker; the font family is not carried (the appearance uses Helvetica)."),
    };

    /// <summary>Gets the shared default converter.</summary>
    public static AnnotationRecordConverter Default { get; } = new();

    /// <summary>Gets the conversion table for every overlay item kind.</summary>
    public static IReadOnlyCollection<AnnotationConversionInfo> ConversionTable => Table.Values;

    /// <summary>Describes how an item kind is exchanged and what is lost.</summary>
    /// <param name="kind">The item kind.</param>
    /// <returns>The description (for text markup the record kind depends on the markup kind; Highlight is reported).</returns>
    public static AnnotationConversionInfo Describe(OverlayItemKind kind)
        => Table.TryGetValue(kind, out var info) ? info : throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown item kind.");

    /// <summary>Converts an item to an exchange record.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The record (same identifier and page index).</returns>
    public virtual AnnotationRecord ToRecord(OverlayItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (item is SketchItem sketch)
        {
            return ToRecord(sketch.GetDisplayedItem());
        }

        if (item is PreservedAnnotationItem preserved)
        {
            return preserved.Record with { Id = item.Id, PageIndex = item.PageIndex };
        }

        if (item is SignatureItem signature)
        {
            return ToSignatureRecord(signature);
        }

        if (item is FormTextItem formText)
        {
            return ToFormTextRecord(formText);
        }

        var style = item.Style;
        var stroke = ApplyOpacity(style.StrokeColor, style.Opacity);
        ColorRgba? fill = style.FillColor is { } f ? ApplyOpacity(f, style.Opacity) : null;
        var record = new AnnotationRecord(
            item.Id, AnnotationKind.Square, item.PageIndex, item.Bounds, stroke, fill, style.StrokeWidth,
            item.Comment, item.Author, item.Modified, null, null, null, false);

        switch (item)
        {
            case LineItem line:
                return record with { Kind = AnnotationKind.Line, Fill = null, Vertices = [line.Start, line.End] };
            case ArrowItem arrow:
                return record with { Kind = AnnotationKind.Arrow, Fill = null, Vertices = GetArrowVertices(arrow) };
            case RectangleItem rect:
                return record with { Bounds = rect.Rect };
            case OvalItem oval:
                return record with { Kind = AnnotationKind.Circle, Bounds = oval.Rect };
            case PolygonItem polygon:
                return record with { Kind = AnnotationKind.Polygon, Vertices = polygon.Vertices.ToArray() };
            case StarItem star:
                return record with { Kind = AnnotationKind.Polygon, Vertices = star.GetVertices() };
            case RoundedRectangleItem or SpeechBubbleItem:
                return record with { Kind = AnnotationKind.Polygon, Vertices = FlattenOutline(item) };
            case FreehandItem ink:
                return record with
                {
                    Kind = AnnotationKind.Ink,
                    Fill = null,
                    InkPaths = ink.Strokes.Select(s => (IReadOnlyList<PointD>)s.Select(p => p.Position).ToArray()).ToArray(),
                };
            case TextBoxItem text:
                return record with
                {
                    Kind = AnnotationKind.FreeText,
                    Bounds = text.Rect,
                    Stroke = ApplyOpacity(text.TextColor, style.Opacity),
                    StrokeWidth = style.HasStroke ? style.StrokeWidth : 0,
                    Contents = text.Text,
                    BorderColor = style.HasStroke && style.StrokeColor != text.TextColor ? stroke : null,
                    BorderDash = style.HasStroke && style.Dash != DashStyle.Solid ? style.GetDashArray() : null,
                    TextLayout = new AnnotationTextLayout(text.FontFamily, text.FontSize, text.TextRotationDegrees, ToRecordAlignment(text.Alignment), text.Padding),
                };
            case StickyNoteItem note:
                return record with
                {
                    Kind = AnnotationKind.Note,
                    Bounds = note.Rect,
                    Stroke = note.NoteColor,
                    Fill = null,
                    Contents = note.Contents,
                    IsOpen = note.IsExpanded,
                };
            case LoupeItem loupe:
                return record with { Kind = AnnotationKind.Circle, Bounds = loupe.Bounds, Fill = null };
            case HighlightMaskItem mask:
                return record with { Kind = AnnotationKind.Square, Bounds = mask.Rect, Fill = null };
            case TextMarkupItem markup:
                return record with
                {
                    Kind = markup.MarkupKind switch
                    {
                        TextMarkupKind.Underline => AnnotationKind.Underline,
                        TextMarkupKind.StrikeOut => AnnotationKind.StrikeOut,
                        _ => AnnotationKind.Highlight,
                    },
                    Fill = null,
                    QuadRects = markup.Quads.ToArray(),
                };
            case StagedRedactionItem redaction:
                return record with { Kind = AnnotationKind.Redact, Bounds = redaction.Rect, Stroke = ColorRgba.Black, Fill = ColorRgba.Black };
            default:
                throw new NotSupportedException($"The overlay item type {item.GetType().Name} cannot be exchanged.");
        }
    }

    /// <summary>Converts an exchange record to an item.</summary>
    /// <param name="record">The record.</param>
    /// <returns>The item (same identifier and page index). Records that cannot be edited come back as <see cref="PreservedAnnotationItem"/>.</returns>
    public virtual OverlayItem FromRecord(AnnotationRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        var pageIndex = Math.Max(0, record.PageIndex);
        var opacity = record.Stroke.A > 0 ? record.Stroke.A / 255.0 : 1;
        var style = new OverlayStyle
        {
            StrokeColor = record.Stroke.A > 0 ? record.Stroke.WithAlpha(255) : record.Stroke,
            StrokeWidth = double.IsFinite(record.StrokeWidth) ? Math.Max(0, record.StrokeWidth) : 1,
            FillColor = record.Fill is { } fill ? RemoveOpacity(fill, opacity) : null,
            Opacity = opacity,
        };

        var bounds = record.Bounds.Normalize();
        var vertices = record.Vertices ?? [];
        if (record.IsSignatureStamp && record.VectorAppearance is { } vector)
        {
            return FromSignatureRecord(record, vector, pageIndex);
        }

        if (record.Kind == AnnotationKind.FreeText && record.PrivateMarker == AnnotationPrivateMarkers.FormText)
        {
            return FromFormTextRecord(record, bounds, pageIndex);
        }

        OverlayItem? item = record.Kind switch
        {
            AnnotationKind.Highlight or AnnotationKind.Underline or AnnotationKind.StrikeOut => new TextMarkupItem
            {
                MarkupKind = record.Kind switch
                {
                    AnnotationKind.Underline => TextMarkupKind.Underline,
                    AnnotationKind.StrikeOut => TextMarkupKind.StrikeOut,
                    _ => TextMarkupKind.Highlight,
                },
                Quads = record.QuadRects is { Count: > 0 } quads ? quads : [bounds],
                Style = style with { FillColor = null },
            },
            AnnotationKind.Ink when record.InkPaths is { Count: > 0 } paths => new FreehandItem
            {
                Strokes = paths.Where(p => p is { Count: > 0 }).Select(p => (IReadOnlyList<InkPoint>)p.Select(pt => new InkPoint(pt)).ToArray()).ToArray(),
                Style = style with { FillColor = null },
            },
            AnnotationKind.Line => vertices.Count >= 2
                ? new LineItem { Start = vertices[0], End = vertices[^1], Style = style with { FillColor = null } }
                : new LineItem { Start = bounds.TopLeft, End = bounds.BottomRight, Style = style with { FillColor = null } },
            AnnotationKind.Arrow => CreateArrow(vertices, bounds, style with { FillColor = null }),
            AnnotationKind.Square when !bounds.IsEmpty => new RectangleItem { Rect = bounds, Style = style },
            AnnotationKind.Circle when !bounds.IsEmpty => new OvalItem { Rect = bounds, Style = style },
            AnnotationKind.Polygon when vertices.Count >= PolygonItem.MinVertexCount => new PolygonItem { Vertices = vertices, Style = style },
            AnnotationKind.FreeText => FromTextBoxRecord(record, bounds, style),
            AnnotationKind.Note => new StickyNoteItem
            {
                Rect = bounds.IsEmpty ? new RectD(bounds.X, bounds.Y, 24, 24) : bounds,
                Contents = record.Contents ?? string.Empty,
                IsExpanded = record.IsOpen,
                Style = StickyNoteItem.DefaultNoteStyle with { FillColor = record.Stroke.A > 0 ? record.Stroke.WithAlpha(255) : StickyNoteItem.DefaultNoteColor },
            },
            AnnotationKind.Redact when !bounds.IsEmpty => new StagedRedactionItem { Rect = bounds, Style = style },
            _ => null,
        };

        if (item is null)
        {
            return new PreservedAnnotationItem
            {
                Id = record.Id,
                PageIndex = pageIndex,
                Record = record,
                Author = record.Author,
                Modified = record.Modified,
            };
        }

        var carriesText = item is TextBoxItem or StickyNoteItem;
        return item with
        {
            Id = record.Id,
            PageIndex = pageIndex,
            Author = record.Author,
            Modified = record.Modified,
            Comment = carriesText ? null : record.Contents,
        };
    }

    private static TextBoxItem FromTextBoxRecord(AnnotationRecord record, RectD bounds, OverlayStyle style)
    {
        var box = new TextBoxItem
        {
            Rect = bounds,
            Text = record.Contents ?? string.Empty,
            TextColor = record.Stroke.WithAlpha(255),
            Style = style with { StrokeColor = (record.BorderColor ?? record.Stroke).WithAlpha(255) },
        };
        if (record.TextLayout is not { } layout)
        {
            // Nothing says how the text is set: the defaults, which AnnotationTextLayout.Unspecified repeats.
            return box;
        }

        // The item's opacity is the highest alpha; each colour keeps the rest of its own. An invisible box stays invisible.
        var border = record.BorderColor ?? record.Stroke;
        var highest = Math.Max(record.Stroke.A, Math.Max(record.Fill?.A ?? 0, record.StrokeWidth > 0 ? border.A : (byte)0));
        var opacity = highest > 0 ? highest / 255.0 : 1;
        return box with
        {
            FontFamily = layout.FontFamily,
            FontSize = layout.FontSize,
            TextRotationDegrees = layout.RotationDegrees,
            Alignment = FromRecordAlignment(layout.Alignment),
            Padding = layout.Padding,
            TextColor = RemoveOpacity(record.Stroke, opacity),
            Style = style with
            {
                Opacity = opacity,
                StrokeColor = RemoveOpacity(border, opacity),
                FillColor = record.Fill is { } fill ? RemoveOpacity(fill, opacity) : null,
                Dash = FromDashArray(record.BorderDash),
            },
        };
    }

    private static AnnotationTextAlignment ToRecordAlignment(TextAlignmentKind alignment) => alignment switch
    {
        TextAlignmentKind.Center => AnnotationTextAlignment.Center,
        TextAlignmentKind.Right => AnnotationTextAlignment.Right,
        TextAlignmentKind.Justify => AnnotationTextAlignment.Justify,
        _ => AnnotationTextAlignment.Left,
    };

    private static TextAlignmentKind FromRecordAlignment(AnnotationTextAlignment alignment) => alignment switch
    {
        AnnotationTextAlignment.Center => TextAlignmentKind.Center,
        AnnotationTextAlignment.Right => TextAlignmentKind.Right,
        AnnotationTextAlignment.Justify => TextAlignmentKind.Justify,
        _ => TextAlignmentKind.Left,
    };

    /// <summary>Returns the dash style whose pattern a record carries (a pattern no style has becomes dashes).</summary>
    private static DashStyle FromDashArray(IReadOnlyList<double>? dash)
        => dash is not { Count: > 0 }
            ? DashStyle.Solid
            : Enum.GetValues<DashStyle>().FirstOrDefault(
                s => new OverlayStyle { Dash = s }.GetDashArray() is { Count: > 0 } known && known.Count == dash.Count && known.Zip(dash).All(p => Math.Abs(p.First - p.Second) < 0.01),
                DashStyle.Dash);

    /// <summary>Returns the polyline written for an arrow (two points, or the flattened curve).</summary>
    /// <param name="arrow">The arrow.</param>
    /// <returns>The vertices from start to end.</returns>
    public static IReadOnlyList<PointD> GetArrowVertices(ArrowItem arrow)
    {
        ArgumentNullException.ThrowIfNull(arrow);
        if (!arrow.IsCurved)
        {
            return [arrow.Start, arrow.End];
        }

        var points = new PointD[CurvedArrowSegments + 1];
        for (var i = 0; i <= CurvedArrowSegments; i++)
        {
            points[i] = arrow.PointOnCurve((double)i / CurvedArrowSegments);
        }

        points[0] = arrow.Start;
        points[^1] = arrow.End;
        return points;
    }

    private static ArrowItem CreateArrow(IReadOnlyList<PointD> vertices, RectD bounds, OverlayStyle style)
    {
        if (vertices.Count < 2)
        {
            return new ArrowItem { Start = bounds.TopLeft, End = bounds.BottomRight, Style = style };
        }

        var start = vertices[0];
        var end = vertices[^1];
        if (vertices.Count >= 3)
        {
            // A polyline written by GetArrowVertices has an odd number of points whose middle one is the curve midpoint.
            var middle = vertices.Count % 2 == 1
                ? vertices[vertices.Count / 2]
                : new PointD((vertices[(vertices.Count / 2) - 1].X + vertices[vertices.Count / 2].X) / 2, (vertices[(vertices.Count / 2) - 1].Y + vertices[vertices.Count / 2].Y) / 2);
            var chordMid = new PointD((start.X + end.X) / 2, (start.Y + end.Y) / 2);
            if (middle.DistanceTo(chordMid) > 1e-6 * Math.Max(1, start.DistanceTo(end)))
            {
                return new ArrowItem { Start = start, End = end, Control = ArrowItem.ControlForMidpoint(start, end, middle), Style = style };
            }
        }

        return new ArrowItem { Start = start, End = end, Style = style };
    }

    private static IReadOnlyList<PointD> FlattenOutline(OverlayItem item)
    {
        var figures = OverlayOutline.Build(item).Flatten(OutlineTolerance);
        var points = figures.Count > 0 ? figures[0].Points.ToList() : [];
        if (points.Count > 1 && points[0].IsNear(points[^1], 1e-9))
        {
            points.RemoveAt(points.Count - 1);
        }

        // Drop consecutive duplicates produced at segment joins.
        var result = new List<PointD>(points.Count);
        foreach (var p in points)
        {
            if (result.Count == 0 || !result[^1].IsNear(p, 1e-9))
            {
                result.Add(p);
            }
        }

        return result.Count >= PolygonItem.MinVertexCount ? result : [item.Bounds.TopLeft, item.Bounds.TopRight, item.Bounds.BottomRight, item.Bounds.BottomLeft];
    }

    /// <summary>Converts a signature item to a <c>/Stamp</c> record with a vector appearance and the signature marker.</summary>
    /// <param name="signature">The item.</param>
    /// <returns>The record.</returns>
    public static AnnotationRecord ToSignatureRecord(SignatureItem signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var ink = ApplyOpacity(signature.InkColor.WithAlpha(255), signature.Style.Opacity);
        return new AnnotationRecord(
            signature.Id, AnnotationKind.Stamp, signature.PageIndex, signature.Rect, ink, ink, 0,
            signature.Comment, signature.Author, signature.Modified, null, null, null, false) // the vault name stays private
        {
            VectorAppearance = new AnnotationVectorAppearance(signature.Contours, ink),
            PrivateMarker = AnnotationPrivateMarkers.Signature,
            SignatureId = signature.SignatureId,
        };
    }

    /// <summary>Converts a form text item to a borderless <c>/FreeText</c> record with the form-text marker.</summary>
    /// <param name="formText">The item.</param>
    /// <returns>The record (the font size is always written explicitly so the PDF matches what the overlay shows).</returns>
    public static AnnotationRecord ToFormTextRecord(FormTextItem formText)
    {
        ArgumentNullException.ThrowIfNull(formText);
        var style = formText.Style;
        ColorRgba? background = style.FillColor is { } fill ? ApplyOpacity(fill, style.Opacity) : null;
        return new AnnotationRecord(
            formText.Id, AnnotationKind.FreeText, formText.PageIndex, formText.Rect, ApplyOpacity(formText.TextColor.WithAlpha(255), style.Opacity),
            background, 0, formText.DisplayText, formText.Author, formText.Modified, null, null, null, false)
        {
            PrivateMarker = AnnotationPrivateMarkers.FormText,
            HasBorder = false,
            FontSize = formText.EffectiveFontSize,
            CombCells = formText.CombCells,
        };
    }

    private static SignatureItem FromSignatureRecord(AnnotationRecord record, AnnotationVectorAppearance vector, int pageIndex)
    {
        var opacity = vector.Fill.A > 0 ? vector.Fill.A / 255.0 : 1;
        var rect = record.Bounds.Normalize();
        if (rect.IsEmpty)
        {
            rect = vector.ControlBounds;
        }

        return new SignatureItem
        {
            Id = record.Id,
            PageIndex = pageIndex,
            Rect = rect,
            Contours = vector.Paths,
            InkColor = vector.Fill.WithAlpha(255),
            SignatureId = record.SignatureId,
            SignatureName = record.Contents,
            Style = OverlayStyle.Default with { Opacity = opacity },
            Author = record.Author,
            Modified = record.Modified,
        };
    }

    private static FormTextItem FromFormTextRecord(AnnotationRecord record, RectD bounds, int pageIndex)
    {
        var opacity = record.Stroke.A > 0 ? record.Stroke.A / 255.0 : 1;
        var text = record.Contents ?? string.Empty;
        var combCells = Math.Max(0, record.CombCells);

        // An explicit size equal to the automatic size of the field came from an auto-sized item: keep it automatic.
        double? fontSize = record.FontSize is { } size && size > 0 && double.IsFinite(size)
            && Math.Abs(size - FormTextItem.GetAutoFontSize(bounds, text, combCells)) > 0.01
            ? size
            : null;
        return new FormTextItem
        {
            Id = record.Id,
            PageIndex = pageIndex,
            Rect = bounds,
            Text = text,
            CombCells = combCells,
            FontSize = fontSize,
            TextColor = record.Stroke.WithAlpha(255),
            Style = OverlayStyle.Default with
            {
                Opacity = opacity,
                FillColor = record.Fill is { } fill ? RemoveOpacity(fill, opacity) : null,
            },
            Author = record.Author,
            Modified = record.Modified,
        };
    }

    private static ColorRgba ApplyOpacity(ColorRgba color, double opacity)
        => opacity >= 1 ? color : color.WithAlpha((byte)Math.Round(color.A * Math.Clamp(opacity, 0, 1)));

    private static ColorRgba RemoveOpacity(ColorRgba color, double opacity)
        => opacity >= 1 || opacity <= 0 ? color : color.WithAlpha((byte)Math.Clamp(Math.Round(color.A / opacity), 0, 255));
}
