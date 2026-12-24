using System.Globalization;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace PreviewClone.QuickLook.Content;

/// <summary>A presentation.</summary>
/// <param name="Width">The width of a slide in DIP.</param>
/// <param name="Height">The height of a slide in DIP.</param>
/// <param name="Slides">The slides.</param>
public sealed record SlideDeck(double Width, double Height, IReadOnlyList<Slide> Slides);

/// <summary>A slide.</summary>
/// <param name="Background">Its colours from top to bottom; one for a plain background.</param>
/// <param name="Picture">A picture that fills it, or <see langword="null"/>.</param>
/// <param name="Shapes">What is on it, from back to front.</param>
public sealed record Slide(IReadOnlyList<int> Background, FlowImage? Picture, IReadOnlyList<SlideShape> Shapes);

/// <summary>Something on a slide.</summary>
/// <param name="X">The left edge in DIP.</param>
/// <param name="Y">The top edge.</param>
/// <param name="Width">The width.</param>
/// <param name="Height">The height.</param>
public sealed record SlideShape(double X, double Y, double Width, double Height)
{
    /// <summary>Gets the rotation in degrees.</summary>
    public double Rotation { get; init; }

    /// <summary>Gets a value indicating whether left and right are exchanged.</summary>
    public bool IsFlippedX { get; init; }

    /// <summary>Gets a value indicating whether top and bottom are exchanged.</summary>
    public bool IsFlippedY { get; init; }

    /// <summary>Gets the name of the shape: rect, ellipse, roundRect, line, triangle…</summary>
    public string Geometry { get; init; } = "rect";

    /// <summary>Gets the colours that fill it, from top to bottom; empty for none.</summary>
    public IReadOnlyList<int> Fill { get; init; } = [];

    /// <summary>Gets the colour of its line, or <see langword="null"/>.</summary>
    public int? Line { get; init; }

    /// <summary>Gets the width of its line in DIP.</summary>
    public double LineWidth { get; init; }

    /// <summary>Gets its picture, or <see langword="null"/>.</summary>
    public FlowImage? Picture { get; init; }

    /// <summary>Gets the part of the picture that is cut off at the left, top, right and bottom, from 0 to 1.</summary>
    public IReadOnlyList<double> Crop { get; init; } = [];

    /// <summary>Gets its text.</summary>
    public IReadOnlyList<FlowParagraph> Text { get; init; } = [];

    /// <summary>Gets the place of the text: 0 at the top, 1 in the middle, 2 at the bottom.</summary>
    public int Anchor { get; init; }

    /// <summary>Gets the space around the text at the left, top, right and bottom.</summary>
    public IReadOnlyList<double> Inset { get; init; } = [9.6, 4.8, 9.6, 4.8];

    /// <summary>Gets a value indicating whether the lines of the text end at the edge of the shape.</summary>
    public bool Wraps { get; init; } = true;

    /// <summary>Gets its table, or <see langword="null"/>.</summary>
    public FlowTable? Table { get; init; }
}

/// <summary>
/// Reads PowerPoint files: backgrounds, shapes, pictures, tables and text with the formatting it takes from its layout and master.
/// Charts, diagrams and animations are left out; a chart shows its name.
/// </summary>
public static class SlidesReader
{
    private const int MostSlides = 1000;
    private const int DeepestGroup = 16;

    /// <summary>Reads a presentation.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The presentation.</returns>
    public static Task<SlideDeck> ReadAsync(string path, CancellationToken ct) => Task.Run(
        () =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = PresentationDocument.Open(stream, false, OfficeXml.Settings);
            return Read(document.PresentationPart ?? throw new InvalidDataException("The file has no slides."), ct);
        },
        ct);

    private static SlideDeck Read(PresentationPart part, CancellationToken ct)
    {
        var presentation = OfficeXml.Load(part, ct);
        var size = presentation.El("sldSz");
        var deck = new List<Slide>();
        var masters = new Dictionary<SlideLayoutPart, Master>();
        var pictures = new OfficePictures();
        foreach (var id in presentation.El("sldIdLst").Els("sldId").Take(MostSlides))
        {
            ct.ThrowIfCancellationRequested();
            if (id.RelId() is { } relationship && part.TryGetPartById(relationship, out var target) && target is SlidePart slide && OfficeXml.Load(slide, ct) is { } root && root.At("show") is not ("0" or "false"))
            {
                deck.Add(ReadSlide(slide, root, masters, pictures, presentation, ct));
            }
        }

        return new SlideDeck(Math.Max(100, OfficeXml.Emu(size.Num("cx") ?? 12192000)), Math.Max(100, OfficeXml.Emu(size.Num("cy") ?? 6858000)), deck);
    }

    private sealed record Master(XElement? Layout, XElement? Root, SlideLayoutPart? LayoutPart, SlideMasterPart? MasterPart, OfficeTheme Theme, XElement? ThemeRoot);

    private sealed record Placement(double ScaleX, double ScaleY, double OffsetX, double OffsetY)
    {
        public static Placement None { get; } = new(1, 1, 0, 0);
    }

    private static Slide ReadSlide(SlidePart part, XElement root, Dictionary<SlideLayoutPart, Master> masters, OfficePictures pictures, XElement? presentation, CancellationToken ct)
    {
        Master master;
        if (part.SlideLayoutPart is { } layout)
        {
            if (!masters.TryGetValue(layout, out master!))
            {
                var masterRoot = OfficeXml.Load(layout.SlideMasterPart, ct);
                var theme = OfficeXml.Load(layout.SlideMasterPart?.ThemePart, ct);
                masters[layout] = master = new Master(OfficeXml.Load(layout, ct), masterRoot, layout, layout.SlideMasterPart, new OfficeTheme(theme, masterRoot.El("clrMap")), theme);
            }
        }
        else
        {
            master = new Master(null, null, null, null, new OfficeTheme(null), null);
        }

        var shapes = new List<SlideShape>();
        if (root.At("showMasterSp") is not ("0" or "false"))
        {
            if (master.Layout.At("showMasterSp") is not ("0" or "false") && master.MasterPart is not null)
            {
                Append(master.Root.El("cSld", "spTree"), master.MasterPart, isBackdrop: true, Placement.None, 0);
            }

            if (master.LayoutPart is not null)
            {
                Append(master.Layout.El("cSld", "spTree"), master.LayoutPart, isBackdrop: true, Placement.None, 0);
            }
        }

        Append(root.El("cSld", "spTree"), part, isBackdrop: false, Placement.None, 0);
        var (colors, picture) = ReadBackground();
        return new Slide(colors, picture, shapes);

        (IReadOnlyList<int> Colors, FlowImage? Picture) ReadBackground()
        {
            foreach (var (element, container) in ((XElement?, OpenXmlPartContainer?)[])[(root, part), (master.Layout, master.LayoutPart), (master.Root, master.MasterPart)])
            {
                var background = element.El("cSld", "bg");
                if (background.El("bgPr") is { } own && container is not null)
                {
                    if (pictures.Read(container, own.El("blipFill", "blip").RelId("embed")) is { } image)
                    {
                        return ([0xFFFFFF], new FlowImage(image, null, string.Empty));
                    }

                    if (ReadFill(own, master.Theme, null) is { Count: > 0 } fill)
                    {
                        return (fill, null);
                    }
                }

                if (background.El("bgRef") is { } reference)
                {
                    var color = master.Theme.Read(reference);
                    var index = (reference.Int("idx") ?? 1001) - 1001;
                    var style = master.ThemeRoot.El("themeElements", "fmtScheme", "bgFillStyleLst")?.Elements().ElementAtOrDefault(Math.Max(0, index));
                    var fill = style is null ? [] : ReadFill(new XElement("x", style), master.Theme, color);
                    return (fill.Count > 0 ? fill : color is { } plain ? [plain] : [0xFFFFFF], null);
                }
            }

            return ([0xFFFFFF], null);
        }

        void Append(XElement? tree, OpenXmlPartContainer container, bool isBackdrop, Placement placement, int depth)
        {
            foreach (var element in tree?.Elements() ?? [])
            {
                var source = element.Name.LocalName == "AlternateContent" ? (element.El("Fallback") ?? element.El("Choice"))?.Elements().FirstOrDefault() : element;
                if (source is null)
                {
                    continue;
                }

                switch (source.Name.LocalName)
                {
                    case "sp" or "cxnSp" or "pic" or "graphicFrame":
                        // Placeholders of a layout are only frames for the slide's own content.
                        var holder = source.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("nv", StringComparison.Ordinal)).El("nvPr", "ph");
                        var isHidden = source.Elements().FirstOrDefault(e => e.Name.LocalName.StartsWith("nv", StringComparison.Ordinal)).El("cNvPr").At("hidden") is "1" or "true";
                        if (!isHidden && (!isBackdrop || holder is null) && ReadShape(source, holder, container, placement) is { } shape)
                        {
                            shapes.Add(shape);
                        }

                        break;
                    case "grpSp" when depth < DeepestGroup:
                        var frame = source.El("grpSpPr", "xfrm");
                        double width = frame.El("chExt").Num("cx") ?? 0, height = frame.El("chExt").Num("cy") ?? 0;
                        var scaleX = width > 0 ? (frame.El("ext").Num("cx") ?? width) / width : 1;
                        var scaleY = height > 0 ? (frame.El("ext").Num("cy") ?? height) / height : 1;
                        var x = OfficeXml.Emu(frame.El("off").Num("x")) - (OfficeXml.Emu(frame.El("chOff").Num("x")) * scaleX);
                        var y = OfficeXml.Emu(frame.El("off").Num("y")) - (OfficeXml.Emu(frame.El("chOff").Num("y")) * scaleY);
                        Append(source, container, isBackdrop, new Placement(placement.ScaleX * scaleX, placement.ScaleY * scaleY, placement.OffsetX + (x * placement.ScaleX), placement.OffsetY + (y * placement.ScaleY)), depth + 1);
                        break;
                }
            }
        }

        SlideShape? ReadShape(XElement element, XElement? holder, OpenXmlPartContainer container, Placement placement)
        {
            var inLayout = Find(master.Layout, holder);
            var inMaster = Find(master.Root, holder, byType: true);
            var properties = element.El("spPr");
            var frame = properties.El("xfrm") ?? element.El("xfrm") ?? inLayout.El("spPr", "xfrm") ?? inMaster.El("spPr", "xfrm");
            if (frame is null)
            {
                return null;
            }

            var shape = new SlideShape(
                (OfficeXml.Emu(frame.El("off").Num("x")) * placement.ScaleX) + placement.OffsetX,
                (OfficeXml.Emu(frame.El("off").Num("y")) * placement.ScaleY) + placement.OffsetY,
                OfficeXml.Emu(frame.El("ext").Num("cx")) * placement.ScaleX,
                OfficeXml.Emu(frame.El("ext").Num("cy")) * placement.ScaleY)
            {
                Rotation = (frame.Num("rot") ?? 0) / 60000,
                IsFlippedX = frame.At("flipH") is "1" or "true",
                IsFlippedY = frame.At("flipV") is "1" or "true",
            };
            if (element.Name.LocalName == "graphicFrame")
            {
                var data = element.El("graphic", "graphicData");
                var name = element.El("nvGraphicFramePr", "cNvPr").At("name");
                return data.El("tbl") is { } table ? shape with { Table = ReadTable(table) }
                    : shape with { Line = 0xBFBFBF, LineWidth = 1, Anchor = 1, Text = [new FlowParagraph([new FlowRun(string.IsNullOrWhiteSpace(name) ? "Chart" : name) { Size = 16, Color = 0x7F7F7F }]) { Alignment = FlowAlignment.Center }] };
            }

            var style = element.El("style");
            var line = properties.El("ln");
            var fill = properties?.Elements().Any(e => e.Name.LocalName == "noFill") == true ? []
                : ReadFill(properties, master.Theme, null) is { Count: > 0 } own ? own
                : ReadFill(inLayout.El("spPr"), master.Theme, null) is { Count: > 0 } inherited ? inherited
                : style.El("fillRef") is { } fillRef && fillRef.Int("idx") is > 0 && master.Theme.Read(fillRef) is { } themed ? [themed]
                : [];
            var lineColor = line.El("noFill") is not null ? null
                : master.Theme.Read(line.El("solidFill")) ?? (style.El("lnRef") is { } lineRef && lineRef.Int("idx") is > 0 ? master.Theme.Read(lineRef) : null);
            shape = shape with
            {
                Geometry = properties.El("prstGeom").At("prst") ?? (properties.El("custGeom") is not null ? "custom" : element.Name.LocalName == "cxnSp" ? "line" : "rect"),
                Fill = fill,
                Line = lineColor,
                LineWidth = lineColor is null ? 0 : Math.Max(0.75, OfficeXml.Emu(line.Num("w") ?? 9525)),
            };
            if (element.Name.LocalName == "pic" || properties.El("blipFill") is not null)
            {
                var blip = element.El("blipFill") ?? properties.El("blipFill");
                if (pictures.Read(container, blip.El("blip").RelId("embed")) is { } image)
                {
                    var crop = blip.El("srcRect");
                    shape = shape with
                    {
                        Picture = new FlowImage(image, null, element.El("nvPicPr", "cNvPr").At("descr") ?? string.Empty),
                        Crop = crop is null || !crop.HasAttributes ? [] : [Cut("l"), Cut("t"), Cut("r"), Cut("b")],
                    };
                    double Cut(string side) => Math.Clamp((crop.Num(side) ?? 0) / 100000, 0, 0.95);
                }
                else if (element.Name.LocalName == "pic")
                {
                    return null;
                }
            }

            return element.El("txBody") is { } body ? ReadText(shape, body, holder, inLayout, inMaster, style) : shape.Fill.Count > 0 || shape.Line is not null || shape.Picture is not null ? shape : null;
        }

        SlideShape ReadText(SlideShape shape, XElement body, XElement? holder, XElement? inLayout, XElement? inMaster, XElement? style)
        {
            var type = holder.At("type") ?? (holder is null ? null : "body");
            var masterStyles = master.Root.El("txStyles");
            var sheet = type is "title" or "ctrTitle" ? masterStyles.El("titleStyle") : type is null or "dt" or "ftr" or "sldNum" ? masterStyles.El("otherStyle") : masterStyles.El("bodyStyle");
            XElement?[] levels = [presentation.El("defaultTextStyle"), sheet, inMaster.El("txBody", "lstStyle"), inLayout.El("txBody", "lstStyle"), body.El("lstStyle")];
            var settings = new[] { body.El("bodyPr"), inLayout.El("txBody", "bodyPr"), inMaster.El("txBody", "bodyPr") };
            var shrink = (body.El("bodyPr", "normAutofit").Num("fontScale") ?? 100000) / 100000;
            var fontColor = master.Theme.Read(style.El("fontRef"));
            var paragraphs = new List<FlowParagraph>();
            var numbers = new int[9];
            foreach (var paragraph in body.Els("p"))
            {
                var own = paragraph.El("pPr");
                var level = Math.Clamp(own.Int("lvl") ?? 0, 0, 8);
                XElement?[] looks = [own, .. levels.Reverse().Select(l => l.El($"lvl{level + 1}pPr"))];
                XElement?[] runLooks = [.. looks.Select(l => l.El("defRPr"))];
                var runs = new List<FlowRun>();
                foreach (var item in paragraph.Elements())
                {
                    switch (item.Name.LocalName)
                    {
                        case "r" or "fld":
                            runs.Add(CreateRun(item.El("t")?.Value ?? string.Empty, [item.El("rPr"), .. runLooks]));
                            break;
                        case "br":
                            runs.Add(CreateRun("\n", [item.El("rPr"), .. runLooks]));
                            break;
                    }
                }

                var size = (Pick(runLooks, "sz") ?? 1800) / 100 * 96 / 72 * shrink;
                var hasText = runs.Any(r => r.Text.Trim().Length > 0);
                var bullet = looks.Select(l => l?.Elements().FirstOrDefault(e => e.Name.LocalName is "buNone" or "buChar" or "buAutoNum" or "buBlip")).FirstOrDefault(b => b is not null);
                if (bullet?.Name.LocalName == "buAutoNum" && hasText)
                {
                    numbers[level]++;
                    Array.Clear(numbers, level + 1, 8 - level);
                }
                else if (bullet?.Name.LocalName != "buAutoNum" && level == 0)
                {
                    Array.Clear(numbers);
                }

                var spacing = looks.Select(l => l.El("lnSpc", "spcPct").Num()).FirstOrDefault(v => v is not null);
                paragraphs.Add(new FlowParagraph(runs.Count > 0 ? runs : [new FlowRun(string.Empty) { Size = size }])
                {
                    Alignment = looks.Select(l => l.At("algn")).FirstOrDefault(a => a is not null) switch { "ctr" => FlowAlignment.Center, "r" => FlowAlignment.Right, "just" or "dist" => FlowAlignment.Justify, _ => FlowAlignment.Left },
                    Marker = !hasText ? null : bullet?.Name.LocalName switch
                    {
                        "buChar" => bullet.At("char") is [>= '\uF000', ..] or "§" or "Ø" or "ü" ? "•" : bullet.At("char"),
                        "buBlip" => "•",
                        "buAutoNum" => AutoNumber(bullet.At("type"), numbers[level] + (bullet.Int("startAt") ?? 1) - 1),
                        _ => null,
                    },
                    Indent = Math.Max(0, OfficeXml.Emu(Pick(looks, "marL"))),
                    FirstLine = OfficeXml.Emu(Pick(looks, "indent")),
                    SpaceBefore = Space(looks, "spcBef", size),
                    SpaceAfter = Space(looks, "spcAft", size),
                    LineHeight = Math.Clamp((spacing ?? 100000) / 100000, 0.5, 4),
                });
            }

            return shape with
            {
                Text = paragraphs.Any(p => p.Text.Trim().Length > 0) ? paragraphs : [],
                Anchor = settings.Select(s => s.At("anchor")).FirstOrDefault(a => a is not null) switch { "ctr" => 1, "b" => 2, _ => 0 },
                Wraps = settings.Select(s => s.At("wrap")).FirstOrDefault(a => a is not null) != "none",
                Inset = [Inset("lIns", 91440), Inset("tIns", 45720), Inset("rIns", 91440), Inset("bIns", 45720)],
            };

            double Inset(string name, double usual) => OfficeXml.Emu(Pick(settings, name) ?? usual);

            FlowRun CreateRun(string text, XElement?[] looks)
            {
                var font = looks.Select(l => l.El("latin").At("typeface")).FirstOrDefault(f => f is not null);
                var color = looks.Select(l => master.Theme.Read(l.El("solidFill"))).FirstOrDefault(c => c is not null) ?? fontColor ?? master.Theme.ByName("tx1");
                return new FlowRun(text)
                {
                    IsBold = Flag(looks, "b"),
                    IsItalic = Flag(looks, "i"),
                    IsUnderlined = looks.Select(l => l.At("u")).FirstOrDefault(u => u is not null) is not (null or "none"),
                    IsStruck = looks.Select(l => l.At("strike")).FirstOrDefault(u => u is not null) is not (null or "noStrike"),
                    Size = Math.Clamp((Pick(looks, "sz") ?? 1800) / 100 * 96 / 72 * shrink, 2, 800),
                    Font = master.Theme.ResolveFont(font) ?? master.Theme.MinorFont,
                    Color = color,
                    Level = Pick(looks, "baseline") switch { > 0 => 1, < 0 => -1, _ => 0 },
                    Link = looks[0].El("hlinkClick").RelId() is { } id ? part.HyperlinkRelationships.FirstOrDefault(h => h.Id == id)?.Uri.ToString() : null,
                };
            }
        }

        FlowTable ReadTable(XElement table)
        {
            var isStyled = table.El("tblPr").At("bandRow") is "1" or "true";
            var hasHeader = table.El("tblPr").At("firstRow") is "1" or "true";
            var accent = master.Theme.ByName("accent1") ?? 0x4472C4;
            var rows = table.Els("tr").Select((row, r) => new FlowTableRow(
                [.. row.Els("tc").Where(c => c.At("hMerge") is not ("1" or "true")).Select(cell =>
                {
                    var isHeader = hasHeader && r == 0;
                    var fill = ReadFill(cell.El("tcPr"), master.Theme, null) is { Count: > 0 } own ? own[0] : isHeader ? accent : isStyled ? OfficeTheme.Tint(accent, (r % 2) == 1 ? 0.8 : 0.9) : (int?)null;
                    var paragraphs = cell.El("txBody").Els("p").Select(p => new FlowParagraph(
                        [.. p.Els("r").Select(run => new FlowRun(run.El("t")?.Value ?? string.Empty)
                        {
                            IsBold = run.El("rPr").At("b") is "1" or "true" || isHeader,
                            IsItalic = run.El("rPr").At("i") is "1" or "true",
                            Size = (run.El("rPr").Num("sz") ?? 1800) / 100 * 96 / 72,
                            Font = master.Theme.MinorFont,
                            Color = master.Theme.Read(run.El("rPr", "solidFill")) ?? (isHeader ? master.Theme.ByName("bg1") : master.Theme.ByName("tx1")),
                        })])
                    { Alignment = p.El("pPr").At("algn") switch { "ctr" => FlowAlignment.Center, "r" => FlowAlignment.Right, _ => FlowAlignment.Left } });
                    return new FlowTableCell([.. paragraphs], Math.Clamp(cell.Int("gridSpan") ?? 1, 1, 100), fill, cell.At("vMerge") is "1" or "true");
                })], hasHeader && r == 0)).ToArray();
            return new FlowTable(rows) { Widths = [.. table.El("tblGrid").Els("gridCol").Select(c => OfficeXml.Emu(c.Num("w")))] };
        }
    }

    /// <summary>Finds the placeholder a shape belongs to: by its number in a layout, by its kind in a master.</summary>
    private static XElement? Find(XElement? root, XElement? holder, bool byType = false)
    {
        if (root is null || holder is null)
        {
            return null;
        }

        var type = holder.At("type") ?? "body";
        var index = holder.At("idx");
        var all = root.El("cSld", "spTree").Els("sp").Select(s => (Shape: s, Holder: s.El("nvSpPr", "nvPr", "ph"))).Where(s => s.Holder is not null).ToArray();
        var found = byType ? null : all.FirstOrDefault(s => index is not null && s.Holder.At("idx") == index).Shape;
        return found ?? all.FirstOrDefault(s => Same(s.Holder.At("type") ?? "body", type)).Shape ?? (byType && type is "obj" or "subTitle" or "pic" or "tbl" or "chart" ? all.FirstOrDefault(s => (s.Holder.At("type") ?? "body") == "body").Shape : null);

        static bool Same(string a, string b) => a == b || (a is "title" or "ctrTitle" && b is "title" or "ctrTitle");
    }

    private static IReadOnlyList<int> ReadFill(XElement? parent, OfficeTheme theme, int? placeholder)
    {
        if (theme.Read(parent.El("solidFill"), placeholder) is { } plain)
        {
            return [plain];
        }

        return parent.El("gradFill") is { } gradient
            ? [.. gradient.El("gsLst").Els("gs").OrderBy(s => s.Num("pos") ?? 0).Select(s => theme.Read(s, placeholder)).OfType<int>()]
            : [];
    }

    private static double? Pick(IEnumerable<XElement?> looks, string name) => looks.Select(l => l.Num(name)).FirstOrDefault(v => v is not null);

    private static bool Flag(IEnumerable<XElement?> looks, string name) => looks.Select(l => l.At(name)).FirstOrDefault(v => v is not null) is "1" or "true";

    private static double Space(IEnumerable<XElement?> looks, string name, double size)
    {
        var space = looks.Select(l => l.El(name)).FirstOrDefault(s => s is not null);
        return space.El("spcPts").Num() is { } points ? points / 100 * 96 / 72 : space.El("spcPct").Num() is { } percent ? percent / 100000 * size : 0;
    }

    private static string AutoNumber(string? type, int number)
    {
        type ??= "arabicPeriod";
        var text = type.StartsWith("alphaLc", StringComparison.Ordinal) ? ((char)('a' + ((number - 1) % 26))).ToString()
            : type.StartsWith("alphaUc", StringComparison.Ordinal) ? ((char)('A' + ((number - 1) % 26))).ToString()
            : type.StartsWith("romanLc", StringComparison.Ordinal) ? WordReader.FormatNumber(number, "lowerRoman")
            : type.StartsWith("romanUc", StringComparison.Ordinal) ? WordReader.FormatNumber(number, "upperRoman")
            : number.ToString(CultureInfo.InvariantCulture);
        return type.EndsWith("ParenBoth", StringComparison.Ordinal) ? $"({text})" : type.EndsWith("ParenR", StringComparison.Ordinal) ? text + ")" : type.EndsWith("Plain", StringComparison.Ordinal) ? text : text + ".";
    }
}
