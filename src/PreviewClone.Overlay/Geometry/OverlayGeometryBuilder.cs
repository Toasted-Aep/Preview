using System.Globalization;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;

namespace PreviewClone.Overlay.Geometry;

/// <summary>
/// Turns overlay items, selection chrome and handles into renderer-neutral <see cref="OverlayDrawing"/>s. Item drawings
/// are in <b>document</b> space (the App's Win2D presenter multiplies by
/// <see cref="IDocumentCoordinateMapper.DocumentToScreen"/>; the rasterise-on-save path by its own page-to-pixel
/// transform), so on-screen markup and flattened output share one source of truth. Selection chrome and handle
/// glyphs are in <b>screen</b> space so they keep a constant pixel size at every zoom.
/// </summary>
public sealed class OverlayGeometryBuilder
{
    /// <summary>The diameter of a handle glyph in screen pixels.</summary>
    public const double HandleGlyphSize = 9;

    /// <summary>The diameter of an insert-vertex (polygon edge midpoint) glyph in screen pixels.</summary>
    public const double InsertVertexGlyphSize = 7;

    /// <summary>The width of the selection outline in screen pixels.</summary>
    public const double SelectionOutlineWidth = 1;

    /// <summary>The colour of a staged redaction's hatch lines.</summary>
    public static readonly ColorRgba RedactionHatchColor = new(0x6E, 0x6E, 0x6E, 255);

    private const double Kappa = 0.5522847498307936;

    /// <summary>Gets the shared builder instance (the builder is stateless).</summary>
    public static OverlayGeometryBuilder Default { get; } = new();

    /// <summary>Gets the stroke width multiplier for an ink pressure (0.5, the mouse default, maps to 1).</summary>
    /// <param name="pressure">The pressure in [0, 1].</param>
    /// <returns>The width factor in [0.25, 1.75].</returns>
    public static double PressureWidthFactor(double pressure)
        => 0.25 + (1.5 * (double.IsNaN(pressure) ? InkPoint.DefaultPressure : Math.Clamp(pressure, 0, 1)));

    /// <summary>Builds the document-space drawing of items in z-order.</summary>
    /// <param name="items">The items, back to front.</param>
    /// <param name="context">The page or image the items are drawn on.</param>
    /// <returns>The drawing.</returns>
    public OverlayDrawing BuildItems(IEnumerable<OverlayItem> items, OverlayRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(context);
        var primitives = new List<OverlayPrimitive>();
        foreach (var item in items)
        {
            AddItem(primitives, item, context);
        }

        return new OverlayDrawing(OverlayDrawingSpace.Document, primitives);
    }

    /// <summary>Builds the document-space drawing of the items on one page of a scene graph.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="pageIndex">The page (0 for images).</param>
    /// <param name="context">The page or image the items are drawn on.</param>
    /// <returns>The drawing.</returns>
    public OverlayDrawing BuildPage(OverlaySceneGraph graph, int pageIndex, OverlayRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(graph);
        return BuildItems(graph.GetItemsOnPage(pageIndex), context);
    }

    /// <summary>Builds the document-space primitives of one item.</summary>
    /// <param name="item">The item.</param>
    /// <param name="context">The page or image the item is drawn on.</param>
    /// <returns>The primitives, back to front.</returns>
    public IReadOnlyList<OverlayPrimitive> BuildItem(OverlayItem item, OverlayRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(context);
        var primitives = new List<OverlayPrimitive>();
        AddItem(primitives, item, context);
        return primitives;
    }

    /// <summary>Builds the screen-space selection chrome (outlines and handle glyphs) of the selected items.</summary>
    /// <param name="graph">The scene graph.</param>
    /// <param name="pages">Resolves each item's page mapper; items on pages that are not laid out are skipped.</param>
    /// <returns>The drawing.</returns>
    public OverlayDrawing BuildSelectionChrome(OverlaySceneGraph graph, IOverlayPageResolver pages)
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(pages);
        var primitives = new List<OverlayPrimitive>();
        foreach (var item in graph.GetSelectedItems())
        {
            if (pages.GetPage(item.PageIndex)?.Mapper is { } mapper)
            {
                AddChrome(primitives, item, mapper);
            }
        }

        return new OverlayDrawing(OverlayDrawingSpace.Screen, primitives);
    }

    /// <summary>Builds the screen-space selection chrome of one item.</summary>
    /// <param name="item">The item.</param>
    /// <param name="mapper">The mapper of the item's page.</param>
    /// <returns>The primitives: the selection outline followed by one glyph per visible handle.</returns>
    public IReadOnlyList<OverlayPrimitive> BuildChrome(OverlayItem item, IDocumentCoordinateMapper mapper)
    {
        ArgumentNullException.ThrowIfNull(item);
        ArgumentNullException.ThrowIfNull(mapper);
        var primitives = new List<OverlayPrimitive>();
        AddChrome(primitives, item, mapper);
        return primitives;
    }

    /// <summary>Builds the screen-space drawing of a tool preview: the pending item (mapped to screen) and the marquee.</summary>
    /// <param name="preview">The preview from <see cref="ToolController.Preview"/>.</param>
    /// <param name="pages">Resolves the pending item's page mapper.</param>
    /// <param name="context">The render context of the pending item's page.</param>
    /// <returns>The drawing.</returns>
    public OverlayDrawing BuildPreview(OverlayToolPreview preview, IOverlayPageResolver pages, OverlayRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(preview);
        ArgumentNullException.ThrowIfNull(pages);
        ArgumentNullException.ThrowIfNull(context);
        var primitives = new List<OverlayPrimitive>();
        if (preview.PendingItem is { } pending && pages.GetPage(preview.PageIndex)?.Mapper is { } mapper)
        {
            var toScreen = mapper.DocumentToScreen;
            foreach (var primitive in BuildItem(pending, context))
            {
                primitives.Add(TransformPrimitive(primitive, toScreen));
            }
        }

        if (preview.MarqueeScreenRect is { } marquee)
        {
            primitives.Add(new PathPrimitive(new OverlayPathBuilder().AddRectangle(marquee).Build())
            {
                Fill = OverlayHandle.BoundsColor.WithAlpha(0x26),
                Stroke = new OverlayStroke(OverlayHandle.BoundsColor, SelectionOutlineWidth, []),
            });
        }

        return new OverlayDrawing(OverlayDrawingSpace.Screen, primitives);
    }

    /// <summary>Transforms a document-space primitive into another space (for example screen pixels).</summary>
    /// <param name="primitive">The primitive.</param>
    /// <param name="transform">The transform.</param>
    /// <returns>The transformed primitive. Stroke widths scale by the transform's mean scale factor.</returns>
    public static OverlayPrimitive TransformPrimitive(OverlayPrimitive primitive, Matrix2D transform)
    {
        ArgumentNullException.ThrowIfNull(primitive);
        var scale = Math.Sqrt(Math.Abs(transform.Determinant));
        return primitive switch
        {
            PathPrimitive path => path with
            {
                Path = path.Path.Transform(transform),
                Stroke = path.Stroke is { } stroke ? stroke with { Width = stroke.Width * scale } : null,
            },
            TextPrimitive text => text with { LocalToSpace = text.LocalToSpace * transform },
            MagnifierPrimitive magnifier => magnifier with { Center = transform.Transform(magnifier.Center), Radius = magnifier.Radius * scale },
            HandleGlyph glyph => glyph with { Position = transform.Transform(glyph.Position) },
            _ => primitive,
        };
    }

    private static OverlayStroke? StrokeOf(OverlayStyle style, double widthFactor = 1)
        => style.HasStroke ? new OverlayStroke(style.StrokeColor, style.StrokeWidth * widthFactor, style.GetDashArray()) : null;

    private static PathPrimitive Shape(OverlayItem item, OverlayPath path, OverlayStyle style, bool fill = true, bool stroke = true) => new(path)
    {
        ItemId = item.Id,
        Opacity = style.Opacity,
        HasShadow = style.HasShadow,
        Fill = fill && style.HasFill ? style.FillColor : null,
        Stroke = stroke ? StrokeOf(style) : null,
    };

    private static void AddItem(List<OverlayPrimitive> output, OverlayItem item, OverlayRenderContext context)
    {
        var style = item.Style;
        switch (item)
        {
            case SketchItem sketch:
                var displayed = sketch.GetDisplayedItem() with { Id = sketch.Id };
                AddItem(output, displayed, context);
                break;
            case ArrowItem arrow:
                AddArrow(output, arrow);
                break;
            case FreehandItem ink:
                AddInk(output, ink);
                break;
            case TextBoxItem text:
                if (style.HasFill || style.HasStroke)
                {
                    output.Add(Shape(item, OverlayOutline.Build(item), style));
                }

                output.Add(CreateText(text, context));
                break;
            case StickyNoteItem note:
                AddNote(output, note, context);
                break;
            case LoupeItem loupe:
                output.Add(new MagnifierPrimitive(loupe.Center, loupe.Radius, loupe.Magnification)
                {
                    ItemId = item.Id,
                    Opacity = style.Opacity,
                    HasShadow = style.HasShadow,
                });
                output.Add(Shape(item, OverlayOutline.Build(item), style, fill: false));
                break;
            case HighlightMaskItem mask:
                AddMask(output, mask, context);
                break;
            case TextMarkupItem markup:
                AddTextMarkup(output, markup, context);
                break;
            case StagedRedactionItem redaction:
                AddRedaction(output, redaction, context);
                break;
            case SignatureItem signature:
                output.Add(CreateSignature(signature));
                break;
            case FormTextItem formText:
                AddFormText(output, formText, context);
                break;
            case PreservedAnnotationItem:
                // The PDF engine keeps painting preserved annotations (stamps and other records the overlay cannot
                // edit) from their own appearance streams; drawing an outline here would cover them.
                break;
            case LineItem:
                output.Add(Shape(item, OverlayOutline.Build(item), style, fill: false));
                break;
            default:
                output.Add(Shape(item, OverlayOutline.Build(item), style));
                break;
        }
    }

    private static void AddArrow(List<OverlayPrimitive> output, ArrowItem arrow)
    {
        var style = arrow.Style;
        output.Add(Shape(arrow, OverlayOutline.Build(arrow), style, fill: false));
        if (!style.HasStroke)
        {
            return;
        }

        var size = 3 + (style.StrokeWidth * 3);
        AddArrowHead(output, arrow, arrow.EndHead, arrow.End, arrow.TangentAt(1), size);
        AddArrowHead(output, arrow, arrow.StartHead, arrow.Start, -arrow.TangentAt(0), size);
    }

    private static void AddArrowHead(List<OverlayPrimitive> output, ArrowItem arrow, ArrowHeadStyle head, PointD tip, PointD direction, double size)
    {
        var length = direction.Length;
        if (head == ArrowHeadStyle.None || length < 1e-12)
        {
            return;
        }

        var d = direction * (1 / length);
        var n = new PointD(-d.Y, d.X);
        var style = arrow.Style;
        var solid = new OverlayStroke(style.StrokeColor, style.StrokeWidth, []);
        var b = new OverlayPathBuilder();
        var filled = true;
        switch (head)
        {
            case ArrowHeadStyle.OpenArrow:
                b.MoveTo(tip - (d * size) + (n * (size * 0.5))).LineTo(tip).LineTo(tip - (d * size) - (n * (size * 0.5)));
                filled = false;
                break;
            case ArrowHeadStyle.ClosedArrow:
                b.MoveTo(tip).LineTo(tip - (d * size) + (n * (size * 0.5))).LineTo(tip - (d * size) - (n * (size * 0.5))).Close();
                break;
            case ArrowHeadStyle.Circle:
                b.AddCircle(tip, size * 0.4);
                break;
            case ArrowHeadStyle.Square:
                var h = size * 0.35;
                b.MoveTo(tip + (d * h) + (n * h)).LineTo(tip - (d * h) + (n * h)).LineTo(tip - (d * h) - (n * h)).LineTo(tip + (d * h) - (n * h)).Close();
                break;
            case ArrowHeadStyle.Diamond:
                var r = size * 0.5;
                b.MoveTo(tip + (d * r)).LineTo(tip + (n * (r * 0.6))).LineTo(tip - (d * r)).LineTo(tip - (n * (r * 0.6))).Close();
                break;
            case ArrowHeadStyle.Bar:
                b.MoveTo(tip + (n * (size * 0.5))).LineTo(tip - (n * (size * 0.5)));
                filled = false;
                break;
        }

        output.Add(new PathPrimitive(b.Build())
        {
            ItemId = arrow.Id,
            Opacity = style.Opacity,
            HasShadow = style.HasShadow,
            Fill = filled ? style.StrokeColor : null,
            Stroke = solid with { LineJoin = filled ? StrokeLineJoin.Miter : StrokeLineJoin.Round },
        });
    }

    private static void AddInk(List<OverlayPrimitive> output, FreehandItem ink)
    {
        var style = ink.Style;
        if (!style.HasStroke)
        {
            return;
        }

        foreach (var stroke in ink.Strokes.Where(s => s.Count > 0))
        {
            var p0 = stroke[0].ClampedPressure();
            var uniform = stroke.All(p => Math.Abs(p.ClampedPressure() - p0) < 1e-3);
            if (uniform)
            {
                var b = new OverlayPathBuilder();
                b.AddPolyline(stroke.Count == 1 ? [stroke[0].Position, stroke[0].Position] : stroke.Select(p => p.Position).ToArray(), closed: false);
                output.Add(new PathPrimitive(b.Build())
                {
                    ItemId = ink.Id,
                    Opacity = style.Opacity,
                    HasShadow = style.HasShadow,
                    Stroke = new OverlayStroke(style.StrokeColor, style.StrokeWidth * PressureWidthFactor(p0), style.GetDashArray()),
                });
                continue;
            }

            output.Add(new PathPrimitive(BuildPressureRibbon(stroke, style.StrokeWidth))
            {
                ItemId = ink.Id,
                Opacity = style.Opacity,
                HasShadow = style.HasShadow,
                Fill = style.StrokeColor,
            });
        }
    }

    /// <summary>
    /// Builds a variable-width stroke outline as the union (non-zero fill, every figure wound the same way) of one quad
    /// per segment and one disc per sample, so joints are round and translucent ink has no double-covered seams.
    /// </summary>
    private static OverlayPath BuildPressureRibbon(IReadOnlyList<InkPoint> stroke, double baseWidth)
    {
        var b = new OverlayPathBuilder();
        double HalfWidth(InkPoint p) => Math.Max(1e-3, baseWidth * PressureWidthFactor(p.ClampedPressure()) / 2);
        for (var i = 0; i < stroke.Count; i++)
        {
            AddDisc(b, stroke[i].Position, HalfWidth(stroke[i]));
            if (i == 0)
            {
                continue;
            }

            var a = stroke[i - 1].Position;
            var c = stroke[i].Position;
            var d = c - a;
            var length = d.Length;
            if (length < 1e-12)
            {
                continue;
            }

            var n = new PointD(-d.Y / length, d.X / length);
            var wa = HalfWidth(stroke[i - 1]);
            var wc = HalfWidth(stroke[i]);
            b.MoveTo(a + (n * wa)).LineTo(c + (n * wc)).LineTo(c - (n * wc)).LineTo(a - (n * wa)).Close();
        }

        return b.Build(PathFillRule.NonZero);
    }

    /// <summary>Adds a circle wound in the same direction as the ribbon quads (negative shoelace area).</summary>
    private static void AddDisc(OverlayPathBuilder b, PointD c, double r)
    {
        var k = r * Kappa;
        var east = new PointD(c.X + r, c.Y);
        var north = new PointD(c.X, c.Y - r);
        var west = new PointD(c.X - r, c.Y);
        var south = new PointD(c.X, c.Y + r);
        b.MoveTo(east)
            .CubicTo(new PointD(east.X, east.Y - k), new PointD(north.X + k, north.Y), north)
            .CubicTo(new PointD(north.X - k, north.Y), new PointD(west.X, west.Y - k), west)
            .CubicTo(new PointD(west.X, west.Y + k), new PointD(south.X - k, south.Y), south)
            .CubicTo(new PointD(south.X + k, south.Y), new PointD(east.X, east.Y + k), east)
            .Close();
    }

    /// <summary>Gets the transform from a top-left-origin, y-down text layout box of <paramref name="layout"/> size to document space.</summary>
    internal static Matrix2D GetTextLayoutTransform(RectD rect, int rotationDegrees, bool isYAxisUp, out SizeD layout)
    {
        rect = rect.Normalize();
        var quarter = ((rotationDegrees / 90 % 4) + 4) % 4;
        layout = quarter % 2 == 1 ? new SizeD(rect.Height, rect.Width) : new SizeD(rect.Width, rect.Height);

        // Work in the page's visual frame (y down): identical to document space for images, y-flipped for PDF pages.
        var center = rect.Center;
        var visualCenter = isYAxisUp ? new PointD(center.X, -center.Y) : center;
        var transform = Matrix2D.CreateTranslation(-layout.Width / 2, -layout.Height / 2)
            * Matrix2D.CreateRotation(quarter * 90)
            * Matrix2D.CreateTranslation(visualCenter.X, visualCenter.Y);
        return isYAxisUp ? transform * Matrix2D.CreateScale(1, -1) : transform;
    }

    private static TextPrimitive CreateText(TextBoxItem text, OverlayRenderContext context)
    {
        var transform = GetTextLayoutTransform(text.Rect, text.TextRotationDegrees, context.IsYAxisUp, out var layout);
        return new TextPrimitive([new TextRun(text.Text, text.FontFamily, text.FontSize, text.TextColor)], layout, transform)
        {
            ItemId = text.Id,
            Opacity = text.Style.Opacity,
            HasShadow = text.Style.HasShadow,
            Alignment = text.Alignment,
            Padding = text.Padding,
        };
    }

    /// <summary>Builds the filled path primitive of a signature (non-zero winding, ink colour, no stroke).</summary>
    /// <param name="signature">The signature item.</param>
    /// <returns>The primitive.</returns>
    public static PathPrimitive CreateSignature(SignatureItem signature)
    {
        ArgumentNullException.ThrowIfNull(signature);
        var builder = new OverlayPathBuilder();
        OverlayOutline.AddContours(builder, signature.Contours);
        return new PathPrimitive(builder.Build(PathFillRule.NonZero))
        {
            ItemId = signature.Id,
            Opacity = signature.Style.Opacity,
            Fill = signature.InkColor,
        };
    }

    /// <summary>
    /// Builds the text primitives of a form value: one centred primitive per comb cell, or one left-aligned line box,
    /// vertically centred in the field (no wrapping, no clipping).
    /// </summary>
    /// <param name="formText">The form text item.</param>
    /// <param name="context">The render context (axis direction).</param>
    /// <returns>The primitives (empty when there is no text).</returns>
    public static IReadOnlyList<TextPrimitive> CreateFormText(FormTextItem formText, OverlayRenderContext context)
    {
        ArgumentNullException.ThrowIfNull(formText);
        ArgumentNullException.ThrowIfNull(context);
        var text = formText.DisplayText;
        if (text.Length == 0 || formText.Rect.IsEmpty)
        {
            return [];
        }

        var size = formText.EffectiveFontSize;
        var toSpace = GetTextLayoutTransform(formText.Rect, 0, context.IsYAxisUp, out var layout);
        var lines = formText.CombCells > 0 ? 1 : text.Split('\n').Length;
        var contentHeight = lines * size * FormTextItem.LineHeightFactor;
        var result = new List<TextPrimitive>();
        if (formText.CombCells > 0)
        {
            var cell = layout.Width / formText.CombCells;
            var top = (layout.Height - contentHeight) / 2;

            // A character can take several codes (emoji, combining marks); the saved PDF puts it into one cell, too.
            var characters = StringInfo.GetTextElementEnumerator(text);
            for (var i = 0; i < formText.CombCells && characters.MoveNext(); i++)
            {
                result.Add(new TextPrimitive(
                    [new TextRun(characters.GetTextElement(), formText.FontFamily, size, formText.TextColor)],
                    new SizeD(cell, contentHeight),
                    Matrix2D.CreateTranslation(i * cell, top) * toSpace)
                {
                    ItemId = formText.Id,
                    Opacity = formText.Style.Opacity,
                    Alignment = TextAlignmentKind.Center,
                    Padding = 0,
                    WordWrap = false,
                    ClipToBounds = false,
                });
            }

            return result;
        }

        var boxHeight = contentHeight + (2 * FormTextItem.Padding);
        result.Add(new TextPrimitive(
            [new TextRun(text, formText.FontFamily, size, formText.TextColor)],
            new SizeD(layout.Width, boxHeight),
            Matrix2D.CreateTranslation(0, (layout.Height - boxHeight) / 2) * toSpace)
        {
            ItemId = formText.Id,
            Opacity = formText.Style.Opacity,
            Alignment = TextAlignmentKind.Left,
            Padding = FormTextItem.Padding,
            WordWrap = false,
            ClipToBounds = false,
        });
        return result;
    }

    private static void AddFormText(List<OverlayPrimitive> output, FormTextItem formText, OverlayRenderContext context)
    {
        if (formText.Style.HasFill)
        {
            output.Add(Shape(formText, OverlayOutline.Build(formText), formText.Style, fill: true, stroke: false));
        }

        output.AddRange(CreateFormText(formText, context));
    }

    private static void AddNote(List<OverlayPrimitive> output, StickyNoteItem note, OverlayRenderContext context)
    {
        var style = note.Style with { FillColor = note.NoteColor };
        output.Add(Shape(note, OverlayOutline.Build(note), style));

        // Folded corner and two text lines make the icon read as a note at any size.
        var r = note.Rect;
        var visualTop = context.IsYAxisUp ? r.Bottom : r.Y;
        var down = context.IsYAxisUp ? -1.0 : 1.0;
        var fold = Math.Min(r.Width, r.Height) * 0.3;
        var glyph = new OverlayPathBuilder()
            .MoveTo(new PointD(r.Right - fold, visualTop)).LineTo(new PointD(r.Right - fold, visualTop + (down * fold))).LineTo(new PointD(r.Right, visualTop + (down * fold)))
            .MoveTo(new PointD(r.X + (r.Width * 0.2), visualTop + (down * r.Height * 0.5))).LineTo(new PointD(r.Right - (r.Width * 0.2), visualTop + (down * r.Height * 0.5)))
            .MoveTo(new PointD(r.X + (r.Width * 0.2), visualTop + (down * r.Height * 0.72))).LineTo(new PointD(r.Right - (r.Width * 0.35), visualTop + (down * r.Height * 0.72)))
            .Build();
        output.Add(new PathPrimitive(glyph)
        {
            ItemId = note.Id,
            Opacity = style.Opacity,
            Stroke = new OverlayStroke(style.StrokeColor, Math.Max(0.5, Math.Min(r.Width, r.Height) / 24), []),
        });

        if (!note.IsExpanded)
        {
            return;
        }

        var popup = OverlayOutline.GetNotePopupRect(note, context.IsYAxisUp);
        output.Add(new PathPrimitive(new OverlayPathBuilder().AddRectangle(popup).Build())
        {
            ItemId = note.Id,
            HasShadow = true,
            Fill = note.NoteColor,
            Stroke = new OverlayStroke(style.StrokeColor, Math.Max(0.5, style.StrokeWidth), []),
        });

        var runs = new List<TextRun>();
        var header = string.Join(" — ", new[] { note.Author, (note.Modified ?? note.Created)?.ToString("g", System.Globalization.CultureInfo.CurrentCulture) }.Where(s => !string.IsNullOrEmpty(s)));
        if (header.Length > 0)
        {
            runs.Add(new TextRun(header + "\n", TextBoxItem.DefaultFontFamily, 10, ColorRgba.Black, IsBold: true));
        }

        runs.Add(new TextRun(note.Contents, TextBoxItem.DefaultFontFamily, 12, ColorRgba.Black));
        var transform = GetTextLayoutTransform(popup, 0, context.IsYAxisUp, out var layout);
        output.Add(new TextPrimitive(runs, layout, transform) { ItemId = note.Id, Padding = 6 });
    }

    private static void AddMask(List<OverlayPrimitive> output, HighlightMaskItem mask, OverlayRenderContext context)
    {
        var spot = mask.Rect.Normalize();
        var outer = context.DocumentBounds?.Normalize() ?? spot.Inflate(Math.Max(spot.Width, spot.Height) * 50 + 10_000);
        outer = outer.Union(spot);
        var b = new OverlayPathBuilder().AddRectangle(outer);
        if (mask.Shape == SpotlightShape.Ellipse)
        {
            b.AddEllipse(spot);
        }
        else
        {
            b.AddRectangle(spot);
        }

        var alpha = (byte)Math.Round(Math.Clamp(mask.DimOpacity, 0, 1) * mask.DimColor.A);
        output.Add(new PathPrimitive(b.Build(PathFillRule.EvenOdd))
        {
            ItemId = mask.Id,
            Opacity = mask.Style.Opacity,
            Fill = mask.DimColor.WithAlpha(alpha),
        });
    }

    private static void AddTextMarkup(List<OverlayPrimitive> output, TextMarkupItem markup, OverlayRenderContext context)
    {
        var color = markup.Style.StrokeColor;
        if (markup.MarkupKind == TextMarkupKind.Highlight)
        {
            var b = new OverlayPathBuilder();
            foreach (var quad in markup.Quads)
            {
                b.AddRectangle(quad);
            }

            output.Add(context.IsDarkAppearance
                ? new PathPrimitive(b.Build())
                {
                    ItemId = markup.Id,
                    Opacity = markup.Style.Opacity * DarkAwareHighlight.FillOpacity,
                    Fill = DarkAwareHighlight.MapFill(color),
                    Blend = DarkAwareHighlight.Blend,
                }
                : new PathPrimitive(b.Build())
                {
                    ItemId = markup.Id,
                    Opacity = markup.Style.Opacity,
                    Fill = color,
                    Blend = OverlayBlendHint.Multiply,
                });
            return;
        }

        foreach (var quad in markup.Quads)
        {
            var h = quad.Height;
            var width = Math.Max(0.5, h * 0.07);
            double y;
            if (markup.MarkupKind == TextMarkupKind.StrikeOut)
            {
                y = quad.Center.Y;
            }
            else
            {
                // The underline sits just above the visual bottom edge of the line box.
                y = context.IsYAxisUp ? quad.Y + (h * 0.1) : quad.Bottom - (h * 0.1);
            }

            output.Add(new PathPrimitive(new OverlayPathBuilder().MoveTo(new PointD(quad.X, y)).LineTo(new PointD(quad.Right, y)).Build())
            {
                ItemId = markup.Id,
                Opacity = markup.Style.Opacity,
                Stroke = new OverlayStroke(color, width, [], StrokeLineCap.Flat),
            });
        }
    }

    private static void AddRedaction(List<OverlayPrimitive> output, StagedRedactionItem redaction, OverlayRenderContext context)
    {
        var rect = redaction.Rect.Normalize();
        output.Add(new PathPrimitive(new OverlayPathBuilder().AddRectangle(rect).Build())
        {
            ItemId = redaction.Id,
            Fill = ColorRgba.Black,
        });

        if (!context.ShowRedactionHatch || rect.Width <= 0 || rect.Height <= 0)
        {
            return;
        }

        // 45-degree hatch clipped analytically to the box: lines x - y = c.
        var spacing = Math.Max(Math.Min(rect.Width, rect.Height) / 6, Math.Max(rect.Width, rect.Height) / 60);
        var hatch = new OverlayPathBuilder();
        for (var c = rect.X - rect.Bottom + spacing; c < rect.Right - rect.Y; c += spacing)
        {
            var x0 = Math.Max(rect.X, rect.Y + c);
            var x1 = Math.Min(rect.Right, rect.Bottom + c);
            if (x1 - x0 > 1e-9)
            {
                hatch.MoveTo(new PointD(x0, x0 - c)).LineTo(new PointD(x1, x1 - c));
            }
        }

        var path = hatch.Build();
        if (!path.IsEmpty)
        {
            output.Add(new PathPrimitive(path)
            {
                ItemId = redaction.Id,
                Stroke = new OverlayStroke(RedactionHatchColor, spacing * 0.18, [], StrokeLineCap.Flat),
            });
        }
    }

    private static void AddChrome(List<OverlayPrimitive> output, OverlayItem item, IDocumentCoordinateMapper mapper)
    {
        var shown = item is SketchItem sketch ? sketch.GetDisplayedItem() : item;
        if (shown is not LineItem and not ArrowItem)
        {
            var outline = shown.HasBoundsHandles
                ? new OverlayPathBuilder().AddRectangle(mapper.ToScreen(item.Bounds.Normalize()).Normalize()).Build()
                : OverlayOutline.Build(shown).Transform(mapper.DocumentToScreen);
            output.Add(new PathPrimitive(outline)
            {
                ItemId = item.Id,
                Stroke = new OverlayStroke(OverlayHandle.BoundsColor, SelectionOutlineWidth, shown.HasBoundsHandles ? [] : [3, 3], StrokeLineCap.Flat),
            });
        }

        foreach (var handle in HandleLayout.GetHandles(item))
        {
            if (!handle.HasGlyph)
            {
                continue;
            }

            var insert = handle.Role == HandleRole.InsertVertex;
            output.Add(new HandleGlyph(
                mapper.ToScreen(handle.Position),
                handle.Kind,
                handle.Role,
                handle.Index,
                insert ? ColorRgba.White : handle.Color,
                insert ? handle.Color : ColorRgba.White,
                insert ? InsertVertexGlyphSize : HandleGlyphSize,
                insert ? HandleGlyphShape.HollowCircle : handle.Role == HandleRole.LoupeMagnification ? HandleGlyphShape.Diamond : HandleGlyphShape.Circle)
            {
                ItemId = item.Id,
            });
        }
    }
}
