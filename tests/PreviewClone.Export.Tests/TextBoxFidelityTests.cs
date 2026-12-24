using System.Globalization;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Overlay;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Overlay;
using PreviewClone.Overlay.Commands;
using PreviewClone.Overlay.Model;
using PreviewClone.Pdf.Syntax;
using PreviewClone.Pdf.Tests.TestSupport;
using static PreviewClone.Pdf.Tests.TestSupport.DirectTextRenderer;

namespace PreviewClone.Export.Tests;

/// <summary>
/// A text box is saved and looks in the file like on the canvas: the same font, size, colour with opacity, alignment,
/// rotation, fill and border. The way is the one of the App: overlay item, Save, a new document from the saved file. The
/// pictures come from PDFium and, as the reference, from Direct2D, which draws the canvas.
/// </summary>
/// <remarks>
/// Windows' own PDF renderer (Windows.Data.Pdf) showed the same pictures when these tests were written. It is not used here:
/// it makes a Direct3D device while the process ends, which fails and leaves the test process hanging or crashed.
/// </remarks>
public sealed class TextBoxFidelityTests : IAsyncDisposable
{
    private const double PageWidth = 400;
    private const double PageHeight = 420;
    private const string Pangram = "Sphinx of black quartz, judge my vow. 0123456789 (Größe: 12 €)";

    private readonly string _folder = TestDocs.NewFolder();
    private readonly List<PreviewDocument> _opened = [];
    private readonly ServiceProvider _services = new ServiceCollection()
        .AddSingleton<IOverlaySceneGraphFactory, OverlaySceneGraphFactory>()
        .AddPreviewClonePdf()
        .BuildServiceProvider();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IPdfEngine Engine => _services.GetRequiredService<IPdfEngine>();

    public async ValueTask DisposeAsync()
    {
        foreach (var document in _opened)
        {
            await document.DisposeAsync();
        }

        await _services.DisposeAsync();
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    // ------------------------------------------------------------------ size

    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(36)]
    [InlineData(288)]
    public async Task TheTextHasTheChosenHeight(double size)
    {
        var rect = size > 100 ? new RectD(20, 5, 360, 410) : new RectD(40, 100, 300, 60);
        var path = await SaveAsync(Box("H", rect) with { FontSize = size });

        // The capital letters of Segoe UI are 0.7 em high (1434 of 2048 units).
        var ink = Bounds(await RenderAsync(path, 4));
        Assert.InRange(ink.Height, (size * 0.7) - 0.5, (size * 0.7) + 0.5);

        AssertSame(await RenderAsync(path, 4), DrawBoxes(PageWidth, PageHeight, 4, Reference("H", rect, size)));
        Assert.Equal(size, Assert.IsType<TextBoxItem>(Assert.Single(Items(await OpenAsync(path)))).FontSize);
    }

    // ------------------------------------------------------------------ font, alignment, padding, line breaks

    [Theory]
    [InlineData("Segoe UI")]
    [InlineData("Segoe UI Variable Text")]
    [InlineData("Arial")]
    [InlineData("Calibri")]
    [InlineData("Cambria")]
    [InlineData("Consolas")]
    [InlineData("Georgia")]
    [InlineData("Times New Roman")]
    [InlineData("Verdana")]
    public async Task EveryFontOfTheToolbar_IsSavedWithItsShapesAndLineBreaks(string family)
    {
        var rect = new RectD(30, 40, 190, 220);
        var path = await SaveAsync(Box(Pangram + "\n" + Pangram, rect) with { FontFamily = family, FontSize = 17 });

        var expected = DrawBoxes(PageWidth, PageHeight, 4, Reference(Pangram + "\n" + Pangram, rect, 17) with { Font = family });
        AssertSame(await RenderAsync(path, 4), expected);
        Assert.Equal(family, Assert.IsType<TextBoxItem>(Assert.Single(Items(await OpenAsync(path)))).FontFamily);
    }

    [Theory]
    [InlineData(TextAlignmentKind.Center, 4)]
    [InlineData(TextAlignmentKind.Right, 4)]
    [InlineData(TextAlignmentKind.Left, 15)]
    [InlineData(TextAlignmentKind.Right, 0)]
    public async Task AlignmentAndPadding_AreKept(TextAlignmentKind alignment, double padding)
    {
        var rect = new RectD(30, 40, 200, 200);
        var item = Box(Pangram, rect) with { Alignment = alignment, Padding = padding, FontSize = 15 };
        var path = await SaveAsync(item);

        var expected = Reference(Pangram, rect, 15) with
        {
            Padding = padding,
            Alignment = alignment switch
            {
                TextAlignmentKind.Center => Vortice.DirectWrite.TextAlignment.Center,
                TextAlignmentKind.Right => Vortice.DirectWrite.TextAlignment.Trailing,
                _ => Vortice.DirectWrite.TextAlignment.Leading,
            },
        };
        AssertSame(await RenderAsync(path, 4), DrawBoxes(PageWidth, PageHeight, 4, expected));
        AssertSameBox(item, Assert.Single(Items(await OpenAsync(path))));
    }

    // ------------------------------------------------------------------ rotation

    [Theory]
    [InlineData(0, 90)]
    [InlineData(0, 180)]
    [InlineData(0, 270)]
    [InlineData(90, 270)]
    [InlineData(180, 180)]
    [InlineData(270, 90)]
    [InlineData(90, 0)]
    public async Task RotatedText_StandsAsOnTheCanvas_AlsoOnRotatedPages(int page, int text)
    {
        // The Text Box tool writes text upright on the screen: on a page turned by 90 degrees it turns the text back by 270.
        var rect = new RectD(50, 60, 120, 160);
        var item = Box("Turned text " + Pangram, rect) with { FontSize = 14, TextRotationDegrees = text };
        var path = await SaveAsync(BlankPdf(page), item);

        // The same box on the picture of the page, which the viewer turns clockwise.
        var place = page switch
        {
            90 => new RectD(rect.Y, rect.X, rect.Height, rect.Width),
            180 => new RectD(PageWidth - rect.Right, rect.Y, rect.Width, rect.Height),
            270 => new RectD(PageHeight - rect.Bottom, PageWidth - rect.Right, rect.Height, rect.Width),
            _ => new RectD(rect.X, PageHeight - rect.Bottom, rect.Width, rect.Height),
        };
        var (width, height) = page % 180 == 0 ? (PageWidth, PageHeight) : (PageHeight, PageWidth);
        var expected = DrawBoxes(width, height, 4, new Box(item.Text, "Segoe UI", 14, place, (page + text) % 360));
        AssertSame(await RenderAsync(path, 4), expected);
        AssertSameBox(item, Assert.Single(Items(await OpenAsync(path))));
    }

    // ------------------------------------------------------------------ colours

    [Fact]
    public async Task ThirtyPercentOpacity_AppliesToTextFillAndBorder_EachOnItsOwn()
    {
        var rect = new RectD(100, 100, 200, 120);
        var item = Box("HHHH", rect) with
        {
            FontSize = 60,
            TextColor = new ColorRgba(0, 0, 0, 255),
            Style = OverlayStyle.Default with { StrokeColor = new ColorRgba(0, 0, 255, 255), StrokeWidth = 8, FillColor = new ColorRgba(255, 0, 0, 255), Opacity = 0.3 },
        };
        var path = await SaveAsync(item);

        var image = await Engine.GetHandle(await OpenAsync(path)).RenderAsync(new PdfRenderRequest(0, 4, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        (int R, int G, int B) At(double x, double y)
        {
            var p = image.GetPixel((int)(x * 4), (int)((PageHeight - y) * 4));
            return (p[2], p[1], p[0]);
        }

        // Red at 30 percent on white, then blue at 30 percent on that for the inner half of the border, then black for the text.
        AssertColour((255, 179, 179), At(290, 110), "fill");
        AssertColour((179, 125, 202), At(200, 102), "inner half of the border");
        AssertColour((179, 179, 255), At(200, 98), "outer half of the border");
        AssertColour((255, 255, 255), At(200, 94), "outside");
        var darkest = Enumerable.Range(0, 720).Select(x => At(110 + (x / 4.0), 170)).MinBy(p => p.R);
        AssertColour((179, 125, 125), darkest, "text");

        AssertSameBox(item, Assert.Single(Items(await OpenAsync(path))));
    }

    [Fact]
    public async Task ColoursWithTheirOwnAlpha_AreKept()
    {
        var item = Box("alpha", new RectD(100, 100, 200, 80)) with
        {
            FontSize = 40,
            TextColor = new ColorRgba(10, 20, 30, 100),
            Style = OverlayStyle.Default with { StrokeColor = new ColorRgba(10, 20, 30, 200), StrokeWidth = 3, FillColor = new ColorRgba(200, 210, 0, 50) },
        };
        var read = Assert.IsType<TextBoxItem>(Assert.Single(Items(await OpenAsync(await SaveAsync(item)))));

        // What is seen is the alpha of a colour times the opacity of the item; how it is split does not show.
        static int Seen(ColorRgba c, TextBoxItem i) => (int)Math.Round(c.A * i.Style.Opacity);
        Assert.InRange(Seen(read.TextColor, read), 99, 101);
        Assert.InRange(Seen(read.Style.StrokeColor, read), 199, 201);
        Assert.InRange(Seen(read.Style.FillColor!.Value, read), 49, 51);
        Assert.Equal((10, 20, 30), (read.TextColor.R, read.TextColor.G, read.TextColor.B));
    }

    [Fact]
    public async Task ADashedBorder_HasGaps()
    {
        var item = Box("dash", new RectD(100, 100, 200, 80)) with
        {
            Style = OverlayStyle.Default with { StrokeColor = ColorRgba.Black, StrokeWidth = 4, Dash = DashStyle.Dash },
        };
        var path = await SaveAsync(item);

        var ink = await RenderAsync(path, 4);
        var row = (int)((PageHeight - 100) * 4);
        var changes = Enumerable.Range(400, 799).Count(x => ink[row, x] != ink[row, x + 1]);
        Assert.InRange(changes, 14, 24); // 200 points of dashes: 12 on, 8 off, with round ends
        AssertSameBox(item, Assert.Single(Items(await OpenAsync(path))));
    }

    // ------------------------------------------------------------------ a second save, moving, undo

    [Fact]
    public async Task ASecondSaveWithoutAChange_KeepsTheBoxAsItIs()
    {
        var path = await SaveAsync(
            Box(Pangram, new RectD(30, 40, 200, 200)) with { FontSize = 21.5, FontFamily = "Georgia", TextRotationDegrees = 90, Alignment = TextAlignmentKind.Center },
            Box("Second", new RectD(240, 40, 100, 60)) with { Style = OverlayStyle.Default with { StrokeWidth = 2.5, Opacity = 0.3, FillColor = new ColorRgba(1, 200, 3, 77) } });
        var before = await File.ReadAllBytesAsync(path, Ct);

        // Another item makes the document dirty, so the page is written again.
        var doc = await OpenAsync(path);
        var note = new RectangleItem { PageIndex = 0, Rect = new RectD(300, 200, 40, 40) };
        await ExecuteAsync(doc, new AddOverlayItemsCommand((OverlaySceneGraph)doc.Overlay, [note]));
        Assert.True((await SaveAsync(doc)).Written);

        var after = await File.ReadAllBytesAsync(path, Ct);
        Assert.Equal(Describe(before), Describe(after)[..Describe(before).Count]);
        Assert.Equal(3, Items(await OpenAsync(path)).Count);
    }

    [Fact]
    public async Task MovingAndUndo_AfterReopening_KeepEveryProperty()
    {
        var item = Box(Pangram, new RectD(30, 40, 160, 180)) with
        {
            FontSize = 26,
            FontFamily = "Cambria",
            TextRotationDegrees = 270,
            Alignment = TextAlignmentKind.Right,
            Style = OverlayStyle.Default with { StrokeColor = new ColorRgba(0, 0, 255, 255), StrokeWidth = 3, FillColor = new ColorRgba(255, 255, 200, 255) },
        };
        var path = await SaveAsync(item);
        var original = await RenderAsync(path, 4);

        var doc = await OpenAsync(path);
        var graph = (OverlaySceneGraph)doc.Overlay;
        var read = Assert.Single(graph.Items);
        await ExecuteAsync(doc, OverlayCommands.Move(graph, [read.Id], 100, 30)!);
        await SaveAsync(doc);
        var moved = Assert.IsType<TextBoxItem>(Assert.Single(Items(await OpenAsync(path))));
        AssertSameBox(item with { Rect = new RectD(130, 70, 160, 180) }, moved);
        AssertSame(await RenderAsync(path, 4), Shift(original, 400, -120));

        await doc.UndoStack.UndoAsync(Ct);
        await SaveAsync(doc);
        AssertSameBox(item, Assert.Single(Items(await OpenAsync(path))));
        AssertSame(await RenderAsync(path, 4), original);
    }

    // ------------------------------------------------------------------ files of older versions and of other programs

    [Theory]
    [InlineData("/PreviewCloneStroke (#000000FF)")]
    [InlineData("")]
    public async Task ABoxThatDoesNotSayHowItIsSet_OpensAsBefore_AndIsNotTouched(string keys)
    {
        var pdf = BlankPdf(0, $"<< /Type /Annot /Subtype /FreeText /Rect [40 100 240 160] /F 4 /Contents (Older text) /DA (/Helv 12 Tf 0 0 0 rg) /Border [0 0 0] {keys} /NM (6f1c1c1e-4b1c-4a55-9d3c-0d5a3a3b7a11) /AP << /N AP >> >>");
        var path = Path.Combine(_folder, "older.pdf");
        await File.WriteAllBytesAsync(path, pdf, Ct);

        var doc = await OpenAsync(path);
        var box = Assert.IsType<TextBoxItem>(Assert.Single(Items(doc)));
        Assert.Equal(new TextBoxItem().FontSize, box.FontSize);
        Assert.Equal(TextBoxItem.DefaultFontFamily, box.FontFamily);
        Assert.Equal((0, TextAlignmentKind.Left, new TextBoxItem().Padding), (box.TextRotationDegrees, box.Alignment, box.Padding));
        Assert.Equal(new RectD(40, 100, 200, 60), box.Rect);

        var graph = (OverlaySceneGraph)doc.Overlay;
        await ExecuteAsync(doc, new AddOverlayItemsCommand(graph, [new RectangleItem { PageIndex = 0, Rect = new RectD(300, 200, 40, 40) }]));
        await SaveAsync(doc);
        Assert.Contains("(Older appearance) Tj", Describe(await File.ReadAllBytesAsync(path, Ct))[0], StringComparison.Ordinal);

        // Once the user changes it, it is written as the canvas shows it.
        await ExecuteAsync(doc, OverlayCommands.SetText(graph, box.Id, "Newer text")!);
        await SaveAsync(doc);
        var expected = DrawBoxes(PageWidth, PageHeight, 4, Reference("Newer text", new RectD(40, 100, 200, 60), box.FontSize));
        AssertSame(await RenderAsync(path, 4), expected, new RectD(0, 0, 290, PageHeight));
    }

    // ------------------------------------------------------------------ form text

    [Theory]
    [InlineData("Größe 12", 0)]
    [InlineData("ABC123", 8)]
    [InlineData("Имя 名", 0)]
    public async Task FormText_KeepsSizeAndOpacity(string text, int cells)
    {
        var item = new FormTextItem
        {
            PageIndex = 0,
            Rect = new RectD(40, 100, 300, 40),
            Text = text,
            CombCells = cells,
            FontSize = 24,
            Style = OverlayStyle.Default with { Opacity = 0.3, FillColor = new ColorRgba(255, 255, 0, 255) },
        };
        var path = await SaveAsync(item);

        var image = await Engine.GetHandle(await OpenAsync(path)).RenderAsync(new PdfRenderRequest(0, 4, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        var blue = image.GetPixel(4 * 335, (int)((PageHeight - 104) * 4)).ToArray();
        AssertColour((255, 255, 179), (blue[2], blue[1], blue[0]), "fill");
        var darkest = (from y in Enumerable.Range((int)((PageHeight - 139) * 4), 38 * 4) from x in Enumerable.Range(41 * 4, 298 * 4) select image.GetPixel(x, y)[2]).Min();
        Assert.InRange(darkest, 176, 182);

        var read = Assert.IsType<FormTextItem>(Assert.Single(Items(await OpenAsync(path))));
        Assert.Equal((text, cells, 24.0), (read.Text, read.CombCells, read.FontSize!.Value));
        Assert.Equal(0.3, read.Style.Opacity, 2);
        Assert.Equal(item.Style.FillColor, read.Style.FillColor);
    }

    // ------------------------------------------------------------------ helpers

    private static TextBoxItem Box(string text, RectD rect) => new()
    {
        PageIndex = 0,
        Rect = rect,
        Text = text,
        TextColor = ColorRgba.Black,
        Style = OverlayStyle.Default with { StrokeColor = ColorRgba.Black, StrokeWidth = 0, FillColor = null },
    };

    /// <summary>The reference of a box that is given in page coordinates (y up) on a page that is not rotated.</summary>
    private static Box Reference(string text, RectD rect, double size)
        => new(text, "Segoe UI", size, new RectD(rect.X, PageHeight - rect.Bottom, rect.Width, rect.Height));

    private static void AssertSameBox(TextBoxItem expected, OverlayItem actual)
    {
        var read = Assert.IsType<TextBoxItem>(actual);
        Assert.Equal((expected.Text, expected.FontFamily, expected.TextRotationDegrees, expected.Alignment), (read.Text, read.FontFamily, read.TextRotationDegrees, read.Alignment));
        Assert.Equal(expected.FontSize, read.FontSize, 6);
        Assert.Equal(expected.Padding, read.Padding, 6);
        Assert.True(expected.Rect.IsNear(read.Rect, 0.01), $"{read.Rect} is not {expected.Rect}");
        Assert.Equal(expected.TextColor, read.TextColor);
        Assert.Equal(expected.Style.FillColor, read.Style.FillColor);
        Assert.Equal(expected.Style.Opacity, read.Style.Opacity, 2);
        Assert.Equal(expected.Style.HasStroke, read.Style.HasStroke);
        if (expected.Style.HasStroke)
        {
            Assert.Equal((expected.Style.StrokeColor, expected.Style.StrokeWidth, expected.Style.Dash), (read.Style.StrokeColor, read.Style.StrokeWidth, read.Style.Dash));
        }
    }

    private static void AssertColour((int R, int G, int B) expected, (int R, int G, int B) actual, string what)
        => Assert.True(
            Math.Abs(expected.R - actual.R) <= 3 && Math.Abs(expected.G - actual.G) <= 3 && Math.Abs(expected.B - actual.B) <= 3,
            $"{what}: {actual} instead of {expected}");

    private static void AssertSame(bool[,] actual, bool[,] expected, RectD? inside = null)
    {
        if (inside is { } r)
        {
            for (var y = 0; y < actual.GetLength(0); y++)
            {
                for (var x = 0; x < actual.GetLength(1); x++)
                {
                    actual[y, x] &= x / 4.0 >= r.Left && x / 4.0 < r.Right && y / 4.0 >= r.Top && y / 4.0 < r.Bottom;
                }
            }
        }

        var (missing, wanted) = Coverage(expected, actual);
        var (extra, drawn) = Coverage(actual, expected);
        Assert.True(wanted > 100, "the reference is empty");
        Assert.True(missing > 0.97 && extra > 0.97, $"{missing:P1} of {wanted:N0} expected pixels are drawn, {extra:P1} of {drawn:N0} drawn pixels are expected");
    }

    /// <summary>The ink of a picture in points.</summary>
    private static RectD Bounds(bool[,] ink)
    {
        var (left, top, right, bottom) = (int.MaxValue, int.MaxValue, -1, -1);
        for (var y = 0; y < ink.GetLength(0); y++)
        {
            for (var x = 0; x < ink.GetLength(1); x++)
            {
                if (ink[y, x])
                {
                    (left, top, right, bottom) = (Math.Min(left, x), Math.Min(top, y), Math.Max(right, x + 1), Math.Max(bottom, y + 1));
                }
            }
        }

        Assert.True(right > 0, "nothing is drawn");
        return RectD.FromLTRB(left / 4.0, top / 4.0, right / 4.0, bottom / 4.0);
    }

    private static bool[,] Shift(bool[,] ink, int dx, int dy)
    {
        var (h, w) = (ink.GetLength(0), ink.GetLength(1));
        var moved = new bool[h, w];
        for (var y = Math.Max(0, -dy); y < h && y + dy < h; y++)
        {
            for (var x = Math.Max(0, -dx); x < w && x + dx < w; x++)
            {
                moved[y + dy, x + dx] = ink[y, x];
            }
        }

        return moved;
    }

    private static byte[] BlankPdf(int rotation, string? annotation = null)
    {
        var b = new PdfByteBuilder();
        var pages = b.Reserve();
        var annots = string.Empty;
        if (annotation is not null)
        {
            const string Appearance = "BT /F1 12 Tf 44 144 Td (Older appearance) Tj ET";
            var ap = b.Add($"<< /Type /XObject /Subtype /Form /BBox [40 100 240 160] /Resources << /Font << /F1 << /Type /Font /Subtype /Type1 /BaseFont /Helvetica >> >> >> /Length {Appearance.Length} >>\nstream\n{Appearance}\nendstream");
            annots = $" /Annots [{b.Add(annotation.Replace("AP >>", $"{ap} 0 R >>", StringComparison.Ordinal))} 0 R]";
        }

        var page = b.Add(string.Create(CultureInfo.InvariantCulture, $"<< /Type /Page /Parent {pages} 0 R /MediaBox [0 0 {PageWidth} {PageHeight}] /Rotate {rotation}{annots} >>"));
        b.Set(pages, $"<< /Type /Pages /Count 1 /Kids [{page} 0 R] >>");
        return b.Build(b.Add($"<< /Type /Catalog /Pages {pages} 0 R >>"));
    }

    /// <summary>Every annotation of the first page as text, with its appearance.</summary>
    private static List<string> Describe(byte[] file)
    {
        var reader = PdfFileReader.Open(file);
        return ((PdfArray)reader.Resolve(reader.GetPages()[0]["Annots"])!).Items.Select(reader.ResolveDictionary).OfType<PdfDictionary>().Select(a =>
        {
            var text = new StringBuilder();
            foreach (var (key, value) in a.Entries.OrderBy(e => e.Key, StringComparer.Ordinal))
            {
                if (key != "AP")
                {
                    using var written = new MemoryStream();
                    PdfWriter.Write(written, value, r => (r.Number, r.Generation));
                    text.Append(key).Append('=').Append(Encoding.Latin1.GetString(written.ToArray())).Append('\n');
                }
            }

            if (reader.Resolve(reader.ResolveDictionary(a["AP"])?["N"]) is PdfStream normal)
            {
                text.Append(Encoding.Latin1.GetString(PdfFilters.Decode(normal, reader.Resolve)!));
            }

            return text.ToString();
        }).ToList();
    }

    private Task<string> SaveAsync(params OverlayItem[] items) => SaveAsync(BlankPdf(0), items);

    private async Task<string> SaveAsync(byte[] pdf, params OverlayItem[] items)
    {
        var path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".pdf");
        await File.WriteAllBytesAsync(path, pdf, Ct);
        var doc = await OpenAsync(path);
        await ExecuteAsync(doc, new AddOverlayItemsCommand((OverlaySceneGraph)doc.Overlay, items));

        // The App has shown the page before anybody can save it.
        await Engine.GetHandle(doc).RenderAsync(new PdfRenderRequest(0, 1, null, PdfRenderRequest.CanvasDisplayFlags, PdfRenderPurpose.Display), Ct);
        Assert.True((await SaveAsync(doc)).Written);
        return path;
    }

    private Task<Core.Abstractions.Persistence.DocumentSaveResult> SaveAsync(PreviewDocument doc)
        => new DocumentPersistenceService(null, Engine, _services.GetRequiredService<IPdfStructureEditor>(), [(IDocumentEngine)Engine]).SaveDocumentAsync(doc, Ct);

    private static IReadOnlyList<OverlayItem> Items(PreviewDocument doc) => ((OverlaySceneGraph)doc.Overlay).Items;

    private static async Task ExecuteAsync(PreviewDocument doc, Core.Commands.IDocumentCommand command) => await doc.UndoStack.ExecuteAsync(command, Ct);

    private async Task<PreviewDocument> OpenAsync(string path)
    {
        var doc = await Engine.OpenAsync(new FileDocumentSource(path), DocumentOpenOptions.Default, Ct);
        _opened.Add(doc);
        return doc;
    }

    private async Task<bool[,]> RenderAsync(string path, double scale)
    {
        var image = await Engine.GetHandle(await OpenAsync(path)).RenderAsync(new PdfRenderRequest(0, scale, null, PdfRenderFlags.Annotations, PdfRenderPurpose.Display), Ct);
        var ink = new bool[image.Height, image.Width];
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                ink[y, x] = image.GetPixel(x, y)[1] < 128;
            }
        }

        return ink;
    }
}
