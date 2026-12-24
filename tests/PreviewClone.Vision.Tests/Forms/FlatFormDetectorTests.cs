using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Vision.Forms;
using PreviewClone.Vision.Tests.TestSupport;

namespace PreviewClone.Vision.Tests.Forms;

public sealed class FlatFormDetectorTests
{
    private static readonly FormDetectOptions Dpi150 = new(150, 150);
    private static readonly RectD TableArea = new(150, 600, 452, 146);

    [Fact]
    public void GeneratedForm_FindsUnderlinesBoxCombCheckboxesAndSignatureButNotTheTable()
    {
        var (page, context) = BuildForm();
        var fields = new FlatFormDetector().Detect(page, Dpi150, context, TestContext.Current.CancellationToken);

        Assert.Equal(7, fields.Count);
        Assert.DoesNotContain(fields, f => f.Bounds.IntersectsWith(TableArea));

        var name = Single(fields, 300, 120);
        Assert.Equal((DetectedFormFieldKind.Text, "Name"), (name.Kind, name.NearbyLabel));
        Assert.InRange(name.Bounds.Width, 396, 404);
        Assert.InRange(name.Bounds.Height, 18, 43);
        Assert.Equal("Date", Single(fields, 850, 120).NearbyLabel);

        var address = Single(fields, 150, 260);
        Assert.Equal((DetectedFormFieldKind.Text, "Address"), (address.Kind, address.NearbyLabel));

        var comb = Single(fields, 150, 390);
        Assert.Equal((DetectedFormFieldKind.Comb, 8, "Postal code"), (comb.Kind, comb.CombCells, comb.NearbyLabel));

        var yes = Single(fields, 150, 505);
        var no = Single(fields, 300, 505);
        Assert.Equal((DetectedFormFieldKind.Checkbox, "Yes"), (yes.Kind, yes.NearbyLabel));
        Assert.Equal((DetectedFormFieldKind.Checkbox, "No"), (no.Kind, no.NearbyLabel));

        var signature = Single(fields, 700, 540);
        Assert.Equal((DetectedFormFieldKind.Signature, "Signature"), (signature.Kind, signature.NearbyLabel));
        Assert.All(fields, f => Assert.InRange(f.Confidence, 0.5, 1));
    }

    [Fact]
    public void FilledUnderlinesAndExistingWidgets_AreDiscarded()
    {
        var (page, context) = BuildForm();
        var fields = new FlatFormDetector().Detect(page, Dpi150, context, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(fields, f => f.Bounds.IntersectsWith(new RectD(700, 280, 300, 22)));  // ink right above the line
        Assert.DoesNotContain(fields, f => f.Bounds.IntersectsWith(new RectD(700, 380, 300, 42)));  // existing AcroForm widget

        // Without the context, the widget-covered underline is a field again (and labels are absent).
        var bare = new FlatFormDetector().Detect(page, Dpi150, null, TestContext.Current.CancellationToken);
        Assert.Contains(bare, f => f.Bounds.IntersectsWith(new RectD(700, 380, 300, 42)) && f.NearbyLabel is null);
    }

    [Fact]
    public void InstructionLineAboveTheForm_LosesAgainstTheLabelOnTheFieldsRow()
    {
        // "Name ____" right under a wide instruction line that starts at the page margin (the M3 flat-form sample layout).
        var page = TestImages.Page(1200, 600);
        var instruction = new List<OcrWord>();
        var x = 150.0;
        foreach (var w in new[] { "Please", "print", "clearly.", "All", "information", "is", "fictitious." })
        {
            instruction.Add(new OcrWord(w, QuadD.FromRect(new RectD(x, 150, w.Length * 11, 22))));
            TestImages.FillRect(page, (int)x, 154, w.Length * 11, 14);
            x += (w.Length * 11) + 8;
        }

        var label = new OcrWord("Name", QuadD.FromRect(new RectD(150, 232, 44, 22)));
        TestImages.FillRect(page, 151, 236, 42, 14);
        TestImages.FillRect(page, 312, 255, 730, 2);
        var context = new FormDetectionContext([OcrLine.FromWords(instruction), OcrLine.FromWords([label])], []);

        var fields = new FlatFormDetector().Detect(page, Dpi150, context, TestContext.Current.CancellationToken);

        Assert.Equal("Name", Single(fields, 320, 255).NearbyLabel);
    }

    [Fact]
    public void TextInsideABox_FromTheTextLayer_DiscardsTheBox()
    {
        var (page, context) = BuildForm();
        var word = new OcrWord("Filled", QuadD.FromRect(new RectD(170, 262, 120, 26)));
        var withText = context with { TextLines = [.. context.TextLines, OcrLine.FromWords([word])] };
        var fields = new FlatFormDetector().Detect(page, Dpi150, withText, TestContext.Current.CancellationToken);
        Assert.DoesNotContain(fields, f => f.Bounds.Contains(new PointD(160, 270)));
    }

    [Fact]
    public void SauvolaBinarisation_FindsAnUnderlineOnAnUnevenNoisyScan()
    {
        var page = ImageFrameBuffer.Create(900, 400, PixelFormatKind.Gray8);
        for (var y = 0; y < page.Height; y++)
        {
            var row = page.GetRow(y);
            for (var x = 0; x < page.Width; x++)
            {
                row[x] = TestImages.B(170 + (x * 60 / page.Width) + TestImages.Noise(x, y, 12));
            }
        }

        TestImages.FillRect(page, 200, 250, 450, 3, 70);
        var fields = new FlatFormDetector().Detect(page, Dpi150, null, TestContext.Current.CancellationToken);

        var field = Assert.Single(fields);
        Assert.Equal(DetectedFormFieldKind.Text, field.Kind);
        Assert.InRange(field.Bounds.X, 198, 202);
        Assert.InRange(field.Bounds.Bottom, 248, 253);
    }

    private static DetectedFormField Single(IReadOnlyList<DetectedFormField> fields, double x, double y)
        => Assert.Single(fields, f => f.Bounds.Inflate(4, 4).Contains(new PointD(x + 2, y - 1)) || f.Bounds.Inflate(4, 4).Contains(new PointD(x + 2, y + 1)));

    private static (ImageFrameBuffer Page, FormDetectionContext Context) BuildForm()
    {
        var page = TestImages.Page(1200, 900);
        var lines = new List<OcrLine>();

        void Label(double x, double y, params string[] words)
        {
            var list = new List<OcrWord>();
            foreach (var w in words)
            {
                var width = w.Length * 11;
                list.Add(new OcrWord(w, QuadD.FromRect(new RectD(x, y, width, 22))));
                for (var i = 0; i < w.Length; i++)
                {
                    TestImages.FillRect(page, (int)x + (i * 11) + 1, (int)y + 4, 7, 14);   // glyph-like ink
                }

                x += width + 8;
            }

            lines.Add(OcrLine.FromWords(list));
        }

        Label(150, 95, "Name:");
        TestImages.FillRect(page, 300, 120, 400, 2);
        Label(780, 95, "Date");
        TestImages.FillRect(page, 850, 120, 250, 2);

        Label(150, 222, "Address");
        TestImages.StrokeRect(page, 150, 250, 500, 50);

        Label(20, 392, "Postal", "code");
        TestImages.StrokeRect(page, 150, 380, 272, 44);
        for (var i = 1; i < 8; i++)
        {
            TestImages.FillRect(page, 150 + (34 * i), 380, 2, 44);
        }

        TestImages.StrokeRect(page, 150, 500, 24, 24);
        Label(185, 502, "Yes");
        TestImages.StrokeRect(page, 300, 500, 24, 24);
        Label(335, 502, "No");

        // A filled underline (ink right above it) and an underline under an existing widget.
        TestImages.FillRect(page, 700, 300, 300, 2);
        TestImages.FillRect(page, 720, 283, 150, 13);
        TestImages.FillRect(page, 700, 420, 300, 2);

        Label(590, 515, "Signature");
        TestImages.FillRect(page, 700, 540, 350, 2);

        // A 4 × 3 table with cell content: must not become fields.
        for (var r = 0; r <= 4; r++)
        {
            TestImages.FillRect(page, 150, 600 + (36 * r), 452, 2);
        }

        for (var c = 0; c <= 3; c++)
        {
            TestImages.FillRect(page, 150 + (150 * c), 600, 2, 146);
        }

        for (var r = 0; r < 4; r++)
        {
            for (var c = 0; c < 3; c++)
            {
                TestImages.FillRect(page, 165 + (150 * c), 612 + (36 * r), 60, 10);
            }
        }

        return (page, new FormDetectionContext(lines, [new RectD(700, 380, 300, 40)]));
    }

    [Fact]
    public void FieldsOfOneRow_KeepLeftToRightOrder_DespiteAPixelOfJitter()
    {
        var right = new DetectedFormField(DetectedFormFieldKind.Text, new RectD(400, 82, 200, 22), 0, "City", 0.9);
        var left = new DetectedFormField(DetectedFormFieldKind.Text, new RectD(50, 83, 300, 22), 0, "Street", 0.9);
        var below = new DetectedFormField(DetectedFormFieldKind.Checkbox, new RectD(10, 140, 20, 20), 0, "Agree", 0.9);

        Assert.Equal([left, right, below], FlatFormDetector.OrderInRows([below, right, left]));
    }
}
