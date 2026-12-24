using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Signatures;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Geometry;
using PreviewClone.Overlay.Handles;
using PreviewClone.Overlay.Interaction;
using PreviewClone.Overlay.Model;
using PreviewClone.Overlay.Serialization;
using static PreviewClone.Overlay.Tests.TestSupport;

namespace PreviewClone.Overlay.Tests;

/// <summary>Milestone 3: SignatureItem and FormTextItem geometry, PDF exchange, commands and serialisation.</summary>
public sealed class M3OverlayTests
{
    /// <summary>A 2:1 test signature: two ink bars (x 0..0.5 and 1.5..2, full height) with an empty gap between them.</summary>
    private static VectorSignature TwoBarSignature() => new(
        Guid.NewGuid(),
        "Test Signer",
        new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero),
        [],
        [
            BezierContour.FromPolygon([new PointD(0, 0), new PointD(0.5, 0), new PointD(0.5, 1), new PointD(0, 1)]),
            BezierContour.FromPolygon([new PointD(1.5, 0), new PointD(2, 0), new PointD(2, 1), new PointD(1.5, 1)]),
        ],
        new RectD(0, 0, 2, 1),
        0.75,
        SignatureSource.Image);

    private static RectD ContourBounds(SignatureItem item) => item.PaintedBounds;

    [Fact]
    public void Signature_create_fits_aspect_centred_and_keeps_y_down_orientation_on_images()
    {
        var item = SignatureItem.Create(TwoBarSignature(), new RectD(100, 100, 400, 100), isYAxisUp: false, SignatureItem.BlueInk);

        Near(new RectD(200, 100, 200, 100), item.Rect);
        Near(item.Rect, ContourBounds(item), 1e-9);
        Assert.Equal(SignatureItem.BlueInk, item.InkColor);
        Assert.True(item.KeepsAspectRatio);

        // The left bar ends at x = 0.5 / 2 of the width: 200 + 50.
        var leftBar = item.Contours[0].ControlBounds;
        Near(new RectD(200, 100, 50, 100), leftBar, 1e-9);
    }

    [Fact]
    public void Signature_create_on_pdf_page_maps_the_visual_top_to_the_larger_y()
    {
        var signature = TwoBarSignature() with
        {
            Outlines = [BezierContour.FromPolygon([new PointD(0, 0), new PointD(2, 0), new PointD(2, 0.25), new PointD(0, 0.25)])],
        };
        var item = SignatureItem.Create(signature, new RectD(50, 500, 200, 100), isYAxisUp: true);

        // The ink band at the visual top (normalised y 0..0.25) lands at the top of the PDF rectangle (y 575..600).
        var band = item.Contours[0].ControlBounds;
        Near(575, band.Y, 1e-9);
        Near(600, band.Bottom, 1e-9);
    }

    [Fact]
    public void Signature_corner_resize_keeps_the_aspect_ratio_without_shift()
    {
        var item = SignatureItem.Create(TwoBarSignature(), new RectD(0, 0, 200, 100), isYAxisUp: false);
        var corner = HandleLayout.GetHandles(item).Single(h => h.Role == HandleRole.BottomRight);

        var resized = (SignatureItem)HandleDragMath.ApplyDrag(item, corner, corner.Position, new PointD(400, 120), PointerModifiers.None, ImageMapper());

        Near(2.0, resized.Rect.Width / resized.Rect.Height, 1e-6);
        Near(resized.Rect, ContourBounds(resized), 1e-6);
    }

    [Fact]
    public void Signature_hit_testing_follows_the_ink_outlines_not_the_rectangle()
    {
        var item = SignatureItem.Create(TwoBarSignature(), new RectD(0, 0, 400, 200), isYAxisUp: false);
        var tester = new OverlayHitTester(tolerancePixels: 2);
        var mapper = ImageMapper();

        Assert.True(tester.HitTest(item, mapper, new PointD(50, 100)));    // inside the left bar
        Assert.True(tester.HitTest(item, mapper, new PointD(375, 20)));    // inside the right bar
        Assert.False(tester.HitTest(item, mapper, new PointD(200, 100)));  // the gap inside the rectangle
    }

    [Fact]
    public void Signature_render_primitive_is_one_filled_nonzero_path_in_the_ink_colour()
    {
        var item = SignatureItem.Create(TwoBarSignature(), new RectD(0, 0, 200, 100), isYAxisUp: false, SignatureItem.BlueInk) with
        {
            Style = OverlayStyle.Default with { Opacity = 0.5 },
        };

        var primitives = OverlayGeometryBuilder.Default.BuildItem(item, OverlayRenderContext.ForImage(800, 600));

        var path = Assert.IsType<PathPrimitive>(Assert.Single(primitives));
        Assert.Equal(SignatureItem.BlueInk, path.Fill);
        Assert.Null(path.Stroke);
        Assert.Equal(0.5, path.Opacity);
        Assert.Equal(PathFillRule.NonZero, path.Path.FillRule);
        Assert.Equal(2, path.Path.FigureCount);
        Assert.Contains(path.Path.Segments, s => s.Kind == PathSegmentKind.CubicTo);
        Assert.Equal(item.Id, path.ItemId);
    }

    [Fact]
    public void Signature_follows_pixel_transforms_with_its_contours()
    {
        var item = SignatureItem.Create(TwoBarSignature(), new RectD(0, 0, 200, 100), isYAxisUp: false);

        // Rotate an 800 x 600 image 90 degrees clockwise: (x, y) -> (599 - y ... ) expressed as rotate + translate.
        var rotate = Matrix2D.CreateRotation(90) * Matrix2D.CreateTranslation(600, 0);
        var rotated = (SignatureItem)item.Transform(rotate);

        Near(rotate.TransformBounds(item.Rect), rotated.Rect, 1e-9);
        Near(rotated.Rect, ContourBounds(rotated), 1e-9);
        Assert.Equal(item.Id, rotated.Id);
    }

    [Fact]
    public void Signature_pdf_exchange_writes_a_marked_vector_stamp_and_reads_it_back()
    {
        var signature = TwoBarSignature();
        var item = SignatureItem.Create(signature, new RectD(72, 100, 144, 72), isYAxisUp: true, SignatureItem.BlueInk) with { PageIndex = 2 };

        var record = AnnotationRecordConverter.Default.ToRecord(item);

        Assert.Equal(AnnotationKind.Stamp, record.Kind);
        Assert.True(record.IsSignatureStamp);
        Assert.Equal(AnnotationPrivateMarkers.Signature, record.PrivateMarker);
        Assert.Equal(signature.Id, record.SignatureId);
        Assert.Equal(2, record.PageIndex);
        Assert.NotNull(record.VectorAppearance);
        Assert.Equal(SignatureItem.BlueInk, record.VectorAppearance!.Fill);
        Assert.Same(item.Contours, record.VectorAppearance.Paths);

        var back = Assert.IsType<SignatureItem>(AnnotationRecordConverter.Default.FromRecord(record));
        Assert.Equal(item.Id, back.Id);
        Assert.Equal(signature.Id, back.SignatureId);
        Assert.Equal(SignatureItem.BlueInk, back.InkColor);
        Assert.Null(record.Contents); // the vault signature's name is not written into shared documents
        Near(item.Rect, back.Rect);
        Assert.Equal(item.Contours.Count, back.Contours.Count);

        // A stamp without the marker is not mistaken for a signature.
        var foreign = AnnotationRecordConverter.Default.FromRecord(record with { PrivateMarker = null });
        Assert.IsType<PreservedAnnotationItem>(foreign);
    }

    [Fact]
    public void Form_text_auto_size_fits_the_height_comb_cells_and_long_text()
    {
        var field = new RectD(0, 0, 200, 20);

        Near((20 - (2 * FormTextItem.Padding)) / FormTextItem.LineHeightFactor, FormTextItem.GetAutoFontSize(field, "Ada", 0), 1e-9);

        // 10 cells of 10 units: a cell must hold its widest glyph.
        Near(10 / FormTextItem.MaxCharWidthFactor, FormTextItem.GetAutoFontSize(new RectD(0, 0, 100, 40), "12345", 10), 1e-9);

        // 100 characters cannot keep the height-fitted size in 200 units.
        var longText = new string('m', 100);
        Assert.True(FormTextItem.GetAutoFontSize(field, longText, 0) < 13);
        Assert.Equal(FormTextItem.MinAutoFontSize, FormTextItem.GetAutoFontSize(new RectD(0, 0, 10, 2), "x", 0));

        var item = new FormTextItem { Rect = field, Text = "Ada", FontSize = 9 };
        Assert.Equal(9, item.EffectiveFontSize);
        Assert.False(item.IsAutoSized);
    }

    [Fact]
    public void Form_text_comb_field_draws_one_centred_character_per_cell()
    {
        var item = new FormTextItem { Rect = new RectD(100, 50, 100, 20), Text = "AB\nC", CombCells = 5 };

        var primitives = OverlayGeometryBuilder.Default.BuildItem(item, OverlayRenderContext.ForImage(800, 600)).Cast<TextPrimitive>().ToArray();

        Assert.Equal(3, primitives.Length);
        Assert.Equal(new[] { "A", "B", "C" }, primitives.Select(p => p.PlainText));
        Assert.All(primitives, p => Assert.Equal(TextAlignmentKind.Center, p.Alignment));
        Assert.All(primitives, p => Assert.False(p.WordWrap));
        for (var i = 0; i < primitives.Length; i++)
        {
            // Each layout box starts at its cell's left edge and is one cell wide.
            var origin = primitives[i].LocalToSpace.Transform(PointD.Zero);
            Near(100 + (i * 20), origin.X, 1e-9);
            Near(20, primitives[i].LayoutSize.Width, 1e-9);
        }

        // Vertically centred: the box is centred on the field's middle.
        var centre = primitives[0].LocalToSpace.Transform(new PointD(10, primitives[0].LayoutSize.Height / 2));
        Near(60, centre.Y, 1e-9);
    }

    [Fact]
    public void Form_text_comb_cell_holds_a_whole_character_however_many_codes_it_takes()
    {
        // A surrogate pair, a letter with a combining mark, a family joined from three emoji: like in the saved PDF.
        var characters = new[] { "\U0001F600", "e\u0301", "\U0001F468\u200D\U0001F469\u200D\U0001F467", "7" };
        var item = new FormTextItem { Rect = new RectD(100, 50, 60, 20), Text = string.Concat(characters) + "89", CombCells = 4 };

        var primitives = OverlayGeometryBuilder.Default.BuildItem(item, OverlayRenderContext.ForImage(800, 600)).Cast<TextPrimitive>().ToArray();

        Assert.Equal(characters, primitives.Select(p => p.PlainText));
    }

    [Fact]
    public void Form_text_pdf_exchange_is_a_borderless_marked_free_text()
    {
        var auto = new FormTextItem { Rect = new RectD(72, 700, 144, 18), Text = "1234", CombCells = 4, PageIndex = 1, TextColor = new ColorRgba(0, 0, 128, 255) };

        var record = AnnotationRecordConverter.Default.ToRecord(auto);

        Assert.Equal(AnnotationKind.FreeText, record.Kind);
        Assert.Equal(AnnotationPrivateMarkers.FormText, record.PrivateMarker);
        Assert.False(record.HasBorder);
        Assert.Equal(0, record.StrokeWidth);
        Assert.Equal(4, record.CombCells);
        Assert.Equal(auto.EffectiveFontSize, record.FontSize);
        Assert.Equal("1234", record.Contents);
        Assert.Equal(new ColorRgba(0, 0, 128, 255), record.Stroke);

        var back = Assert.IsType<FormTextItem>(AnnotationRecordConverter.Default.FromRecord(record));
        Assert.True(back.IsAutoSized);
        Assert.Equal(4, back.CombCells);
        Assert.Equal("1234", back.Text);
        Assert.Equal(1, back.PageIndex);
        Near(auto.Rect, back.Rect);

        var explicitSize = auto with { FontSize = 7.5 };
        var explicitBack = Assert.IsType<FormTextItem>(AnnotationRecordConverter.Default.FromRecord(AnnotationRecordConverter.Default.ToRecord(explicitSize)));
        Assert.Equal(7.5, explicitBack.FontSize);

        // A plain bordered FreeText stays a text box.
        Assert.IsType<TextBoxItem>(AnnotationRecordConverter.Default.FromRecord(record with { PrivateMarker = null, HasBorder = true }));
    }

    [Fact]
    public async Task Place_signature_is_one_undo_step_and_selects_the_item()
    {
        var graph = PdfGraph();
        var pageId = Guid.NewGuid();
        var command = OverlayCommands.PlaceSignature(graph, TwoBarSignature(), 3, pageId, new RectD(100, 100, 200, 50), SignatureItem.BlueInk);

        await command.ExecuteAsync(Ct);

        var placed = Assert.IsType<SignatureItem>(Assert.Single(graph.Items));
        Assert.Equal(3, placed.PageIndex);
        Assert.Equal(pageId, placed.PageId);
        Assert.Equal("Add Signature", command.Description);
        Assert.True(graph.Selection.Contains(placed.Id));

        await command.UndoAsync(Ct);
        Assert.Empty(graph.Items);
    }

    [Fact]
    public async Task Fill_form_fields_adds_edits_and_removes_values_as_single_undo_steps()
    {
        var graph = ImageGraph();
        var name = new VirtualFormField(Guid.NewGuid(), 0, new RectD(10, 10, 200, 20), DetectedFormFieldKind.Text);
        var check = new VirtualFormField(Guid.NewGuid(), 0, new RectD(10, 40, 12, 12), DetectedFormFieldKind.Checkbox);

        var fill = OverlayCommands.FillFormFields(graph, [(name, "Ada Example"), (check, null)]);
        Assert.NotNull(fill);
        await fill!.ExecuteAsync(Ct);
        Assert.Equal(2, graph.Items.Count);
        Assert.Contains(graph.Items, i => i is FormTextItem { Text: FormTextItem.CheckboxMark } f && f.FieldId == check.Id);

        var edit = OverlayCommands.FillFormField(graph, name, "Grace Example");
        await edit!.ExecuteAsync(Ct);
        Assert.Equal(2, graph.Items.Count);
        Assert.Contains(graph.Items, i => i is FormTextItem { Text: "Grace Example" });
        Assert.Null(OverlayCommands.FillFormField(graph, name, "Grace Example"));

        await edit.UndoAsync(Ct);
        Assert.Contains(graph.Items, i => i is FormTextItem { Text: "Ada Example" });
        await fill.UndoAsync(Ct);
        Assert.Empty(graph.Items);
    }

    [Fact]
    public void Clipboard_round_trip_keeps_signature_contours_and_form_text()
    {
        var signature = SignatureItem.Create(TwoBarSignature(), new RectD(0, 0, 200, 100), isYAxisUp: false, SignatureItem.BlueInk);
        var form = new FormTextItem { Rect = new RectD(5, 5, 80, 16), Text = "42", CombCells = 2, FontSize = 9 };

        var json = OverlayItemSerializer.Serialize([signature, form], CoordinateSpaceKind.ImagePixels);

        Assert.True(OverlayItemSerializer.TryDeserialize(json, out var payload));
        var sig = Assert.IsType<SignatureItem>(payload!.Items[0]);
        Assert.Equal(signature.SignatureId, sig.SignatureId);
        Assert.Equal(SignatureItem.BlueInk, sig.InkColor);
        Assert.Equal(signature.Contours.Count, sig.Contours.Count);
        Assert.Equal(signature.Contours[1].Segments, sig.Contours[1].Segments);
        Assert.Null(sig.Signature);
        Assert.Equal(form, payload.Items[1]);
    }

    [Fact]
    public async Task Set_ink_colour_changes_signatures_and_form_values_only()
    {
        var signature = SignatureItem.Create(TwoBarSignature(), new RectD(0, 0, 200, 100), isYAxisUp: false);
        var form = new FormTextItem { Rect = new RectD(5, 5, 80, 16), Text = "x" };
        var box = new TextBoxItem { Rect = new RectD(0, 0, 50, 20), Text = "keep" };
        var graph = ImageGraph(signature, form, box);

        var command = OverlayCommands.SetInkColor(graph, [signature.Id, form.Id, box.Id], SignatureItem.BlueInk);
        await command!.ExecuteAsync(Ct);

        Assert.Equal(SignatureItem.BlueInk, ((SignatureItem)graph.Find(signature.Id)!).InkColor);
        Assert.Equal(SignatureItem.BlueInk, ((FormTextItem)graph.Find(form.Id)!).TextColor);
        Assert.Equal(box, graph.Find(box.Id));
    }

    [Fact]
    public void Default_signature_placement_centres_on_the_click_and_stays_inside_the_page()
    {
        var signature = TwoBarSignature();
        var page = new RectD(0, 0, 612, 792);

        var atClick = SignaturePlacement.GetDefaultRect(signature, page, clickPoint: new PointD(300, 400));
        Near(new PointD(300, 400), atClick.Center, 1e-9);
        Near(792 * SignaturePlacement.DefaultHeightFraction, atClick.Height, 1e-9);
        Near(2, atClick.Width / atClick.Height, 1e-9);

        var nearEdge = SignaturePlacement.GetDefaultRect(signature, page, clickPoint: new PointD(605, 5));
        Assert.True(nearEdge.Right <= page.Right + 1e-9 && nearEdge.Y >= page.Y - 1e-9);

        var visibleCentre = SignaturePlacement.GetDefaultRect(signature, page, visibleArea: new RectD(0, 0, 612, 200));
        Near(new PointD(306, 100), visibleCentre.Center, 1e-9);
    }
}
