using System.Globalization;
using System.Text;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;

namespace PreviewClone.QuickLook.Content;

/// <summary>Reads Word documents: text, styles, lists, tables and pictures. Text boxes, charts, headers and footers are left out.</summary>
public static class WordReader
{
    private const int MostBlocks = 30_000; // paragraphs, and cells of tables
    private const int LongestMarker = 64;
    private const int DeepestTable = 6;

    /// <summary>Reads a document.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The document.</returns>
    public static Task<FlowDocument> ReadAsync(string path, CancellationToken ct) => Task.Run(
        () =>
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var document = WordprocessingDocument.Open(stream, false, OfficeXml.Settings);
            return new Reader(document.MainDocumentPart ?? throw new InvalidDataException("The file has no document."), ct).Read();
        },
        ct);

    /// <summary>Writes a number as a list does.</summary>
    /// <param name="value">The number.</param>
    /// <param name="format">The name of the format in the file.</param>
    /// <returns>The text.</returns>
    internal static string FormatNumber(int value, string format) => Reader.Number(value, format);

    private sealed record RunLook(bool Bold, bool Italic, bool Underline, bool Strike, bool Hidden, bool Caps, double Size, string? Font, int? Color, int? Highlight, int Level)
    {
        public static RunLook Default { get; } = new(false, false, false, false, false, false, 0, null, null, null, 0);
    }

    private sealed record ParagraphLook(FlowAlignment Alignment, double Left, double Right, double FirstLine, double Before, double After, double Line, bool StartsPage, string? List, int Level, int Heading)
    {
        public static ParagraphLook Default { get; } = new(FlowAlignment.Left, 0, 0, 0, 0, 0, 1, false, null, 0, 0);
    }

    private sealed record ListLevel
    {
        public string Format { get; init; } = "decimal";

        public string Text { get; init; } = "%1.";

        public int Start { get; init; } = 1;

        public double? Left { get; init; }

        public double? FirstLine { get; init; }
    }

    private sealed class Reader(MainDocumentPart part, CancellationToken ct)
    {
        private readonly Dictionary<string, XElement> _styles = new(StringComparer.Ordinal);
        private readonly Dictionary<string, (ParagraphLook Paragraph, RunLook Run)> _resolved = new(StringComparer.Ordinal);
        private readonly Dictionary<string, ListLevel[]> _lists = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int[]> _counters = new(StringComparer.Ordinal);
        private readonly OfficePictures _pictures = new();
        private readonly HashSet<XElement> _pageEnds = []; // the sections behind which a page begins
        private OfficeTheme _theme = new(null);
        private (ParagraphLook Paragraph, RunLook Run) _default = (ParagraphLook.Default, RunLook.Default);
        private string? _defaultStyle;
        private int _count;
        private bool _breakBefore;

        public FlowDocument Read()
        {
            _theme = new OfficeTheme(OfficeXml.Load(part.ThemePart, ct));
            var styles = OfficeXml.Load(part.StyleDefinitionsPart, ct);
            foreach (var style in styles.Els("style"))
            {
                if (style.At("styleId") is { } id)
                {
                    _styles[id] = style;
                    if (style.At("type") == "paragraph" && style.At("default") is "1" or "true")
                    {
                        _defaultStyle = id;
                    }
                }
            }

            var defaults = styles.El("docDefaults");
            _default = (Apply(ParagraphLook.Default, defaults.El("pPrDefault", "pPr")), Apply(RunLook.Default, defaults.El("rPrDefault", "rPr")));
            ReadLists();
            var body = OfficeXml.Load(part, ct).El("body") ?? throw new InvalidDataException("The file has no text.");
            var blocks = new List<FlowBlock>();
            ReadSections(body);
            Append(body, blocks, 0);
            return new FlowDocument(blocks) { Page = ReadPage(body), IsCut = _count > MostBlocks };
        }

        /// <summary>The kind of a section says how it begins itself, not how the next one does.</summary>
        private void ReadSections(XElement body)
        {
            var sections = body.Descendants().Where(e => e.Name.LocalName == "sectPr" && e.Parent!.Name.LocalName is "pPr" or "body").ToList();
            for (var i = 0; i < sections.Count; i++)
            {
                if (i + 1 == sections.Count || sections[i + 1].El("type").Val() != "continuous")
                {
                    _pageEnds.Add(sections[i]);
                }
            }
        }

        private static FlowPage ReadPage(XElement body)
        {
            var section = body.El("sectPr") ?? body.Els("p").Select(p => p.El("pPr", "sectPr")).LastOrDefault(s => s is not null);
            var size = section.El("pgSz");
            var margin = section.El("pgMar");
            var width = size.Num("w") is > 1000 and var w ? OfficeXml.Twips(w) : 794;
            var height = size.Num("h") is > 1000 and var h ? OfficeXml.Twips(h) : 1123;
            return new FlowPage(width, height, Margin("left", 96), Margin("top", 96), Margin("right", 96), Margin("bottom", 96));

            double Margin(string name, double usual) => margin.Num(name) is { } value ? Math.Clamp(Math.Abs(OfficeXml.Twips(value)), 0, 300) : usual;
        }

        private void Append(XElement container, List<FlowBlock> blocks, int depth)
        {
            foreach (var element in container.Elements())
            {
                ct.ThrowIfCancellationRequested();
                if (_count > MostBlocks)
                {
                    return;
                }

                switch (element.Name.LocalName)
                {
                    case "p":
                        _count++;
                        AppendParagraph(element, blocks);
                        break;
                    case "tbl" when depth < DeepestTable:
                        var startsPage = depth == 0 && _breakBefore; // the first paragraph in the table must not take it
                        _breakBefore &= depth > 0;
                        blocks.Add(ReadTable(element, depth) with { StartsPage = startsPage || (depth == 0 && BreaksBefore(element)) });
                        break;
                    case "sdt":
                        if (element.El("sdtContent") is { } content)
                        {
                            Append(content, blocks, depth);
                        }

                        break;
                    case "ins" or "moveTo" or "customXml" or "smartTag":
                        Append(element, blocks, depth);
                        break;
                }
            }
        }

        private void AppendParagraph(XElement element, List<FlowBlock> blocks)
        {
            var properties = element.El("pPr");
            var (look, run) = Resolve(properties.El("pStyle").Val() ?? _defaultStyle);
            look = Apply(look, properties);
            string? marker = null;
            var list = look.List is { } id && id != "0" ? _lists.GetValueOrDefault(id) : null;
            if (list is not null && look.Level < list.Length)
            {
                marker = Count(look.List!, list, look.Level);
                var isOwn = properties.El("ind") is not null;
                look = look with { Left = isOwn ? look.Left : list[look.Level].Left ?? look.Left, FirstLine = isOwn ? look.FirstLine : list[look.Level].FirstLine ?? look.FirstLine };
            }

            var runs = new List<FlowRun>();
            var startsPage = look.StartsPage || _breakBefore;
            _breakBefore = false;
            AppendRuns(element, runs, run, null, 0);

            // The page break is a character of the text; the paragraph that follows begins the page.
            var breakAt = runs.FindIndex(r => r.Text == "\f");
            while (breakAt >= 0)
            {
                if (breakAt > 0)
                {
                    blocks.Add(Create(runs[..breakAt], startsPage));
                    marker = null;
                }

                startsPage = true;
                runs = runs[(breakAt + 1)..];
                breakAt = runs.FindIndex(r => r.Text == "\f");
            }

            if (startsPage && runs.Count == 0)
            {
                _breakBefore = true;
            }
            else
            {
                blocks.Add(Create(runs, startsPage));
            }

            if (properties.El("sectPr") is { } section && _pageEnds.Contains(section))
            {
                _breakBefore = true;
            }

            FlowParagraph Create(List<FlowRun> content, bool isFirst) => new(content.Count > 0 ? content : [new FlowRun(string.Empty) { Size = run.Size }])
            {
                Heading = look.Heading,
                Alignment = look.Alignment,
                Marker = marker,
                Indent = Math.Clamp(look.Left, 0, 500),
                FirstLine = look.FirstLine,
                SpaceBefore = look.Before,
                SpaceAfter = look.After,
                LineHeight = look.Line,
                StartsPage = isFirst,
            };
        }

        private void AppendRuns(XElement container, List<FlowRun> runs, RunLook look, string? link, int field)
        {
            foreach (var element in container.Elements())
            {
                switch (element.Name.LocalName)
                {
                    case "r":
                        AppendRun(element, runs, look, link, ref field);
                        break;
                    case "hyperlink":
                        var target = element.RelId() is { } id ? part.HyperlinkRelationships.FirstOrDefault(h => h.Id == id)?.Uri.ToString() : null;
                        AppendRuns(element, runs, look, target, 0);
                        break;
                    case "sdt":
                        if (element.El("sdtContent") is { } content)
                        {
                            AppendRuns(content, runs, look, link, 0);
                        }

                        break;
                    case "ins" or "moveTo" or "smartTag" or "customXml" or "fldSimple" or "dir" or "bdo":
                        AppendRuns(element, runs, look, link, 0);
                        break;
                    case "oMath" or "oMathPara":
                        var math = string.Concat(element.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                        runs.Add(Create(math, look, link) with { Font = "Cambria Math" });
                        break;
                }
            }
        }

        // field: 1 between the begin of a field and its result: that text is an instruction, not content.
        private void AppendRun(XElement element, List<FlowRun> runs, RunLook look, string? link, ref int field)
        {
            var properties = element.El("rPr");
            if (properties.El("rStyle").Val() is { } style)
            {
                look = ApplyStyle(look, style, 0);
            }

            look = Apply(look, properties);
            foreach (var child in element.Elements())
            {
                switch (child.Name.LocalName)
                {
                    case "fldChar":
                        field = child.At("fldCharType") == "begin" ? 1 : 0;
                        break;
                    case "t" when field == 0:
                        Add(child.Value);
                        break;
                    case "tab" or "ptab" when field == 0:
                        Add("\t");
                        break;
                    case "noBreakHyphen":
                        Add("\u2011");
                        break;
                    case "sym" when int.TryParse(child.At("char"), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var symbol) && !look.Hidden:
                        runs.Add(Create(((char)symbol).ToString(), look, link) with { Font = child.At("font") });
                        break;
                    case "br":
                        if (child.At("type") == "page")
                        {
                            runs.Add(new FlowRun("\f"));
                        }
                        else if (child.At("type") != "column")
                        {
                            Add("\n");
                        }

                        break;
                    case "cr":
                        Add("\n");
                        break;
                    case "footnoteReference" or "endnoteReference" when child.At("id") is { } note:
                        runs.Add(Create(note, look, link) with { Level = 1 });
                        break;
                    case "drawing":
                        AddDrawing(child);
                        break;
                    case "AlternateContent":
                        if ((child.El("Choice") ?? child.El("Fallback")).El("drawing") is { } drawing)
                        {
                            AddDrawing(drawing);
                        }

                        break;
                    case "pict" or "object":
                        var data = child.Descendants().FirstOrDefault(e => e.Name.LocalName == "imagedata");
                        if (_pictures.Read(part, data.RelId()) is { } old)
                        {
                            var (width, height) = ReadVmlSize(data!.Parent.At("style"));
                            runs.Add(new FlowRun(string.Empty) { Image = new FlowImage(old, null, data.At("title") ?? string.Empty, width, height), Link = link });
                        }

                        break;
                }
            }

            void Add(string text)
            {
                if (!look.Hidden && text.Length > 0)
                {
                    runs.Add(Create(look.Caps ? text.ToUpper(CultureInfo.CurrentCulture) : text, look, link));
                }
            }

            void AddDrawing(XElement drawing)
            {
                var frame = drawing.Elements().FirstOrDefault();
                foreach (var blip in drawing.Descendants().Where(e => e.Name.LocalName == "blip"))
                {
                    if (_pictures.Read(part, blip.RelId("embed")) is { } image)
                    {
                        var extent = frame.El("extent");
                        runs.Add(new FlowRun(string.Empty) { Image = new FlowImage(image, null, frame.El("docPr").At("descr") ?? string.Empty, OfficeXml.Emu(extent.Num("cx")), OfficeXml.Emu(extent.Num("cy"))), Link = link });
                    }
                }
            }
        }

        private static (double Width, double Height) ReadVmlSize(string? style)
        {
            double width = 0, height = 0;
            foreach (var item in (style ?? string.Empty).Split(';'))
            {
                var parts = item.Split(':');
                if (parts.Length == 2 && parts[1].Trim() is ['0' or '1' or '2' or '3' or '4' or '5' or '6' or '7' or '8' or '9' or '.', .., 'p', 't'] text && double.TryParse(text[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var points))
                {
                    _ = parts[0].Trim() switch { "width" => width = points * 96 / 72, "height" => height = points * 96 / 72, _ => 0 };
                }
            }

            return (width, height);
        }

        private static FlowRun Create(string text, RunLook look, string? link) => new(text)
        {
            IsBold = look.Bold,
            IsItalic = look.Italic,
            IsUnderlined = look.Underline,
            IsStruck = look.Strike,
            Size = look.Size,
            Font = look.Font,
            Color = look.Color,
            Highlight = look.Highlight,
            Level = look.Level,
            Link = link,
        };

        private FlowTable ReadTable(XElement table, int depth)
        {
            var widths = table.El("tblGrid").Els("gridCol").Select(c => OfficeXml.Twips(c.Num("w"))).ToArray();
            var properties = table.El("tblPr");
            var borders = properties.El("tblBorders") ?? (properties.El("tblStyle").Val() is { } style ? FindInStyle(style) : null);
            var rows = new List<FlowTableRow>();
            foreach (var row in Rows(table).TakeWhile(_ => _count <= MostBlocks))
            {
                ct.ThrowIfCancellationRequested();
                var cells = new List<FlowTableCell>();
                foreach (var cell in Cells(row))
                {
                    if (++_count > MostBlocks)
                    {
                        break;
                    }

                    var look = cell.El("tcPr");
                    var blocks = new List<FlowBlock>();
                    Append(cell, blocks, depth + 1);
                    var isCovered = look.El("vMerge") is { } merge && merge.Val() is null or "continue";
                    cells.Add(new FlowTableCell(blocks, Math.Clamp(look.El("gridSpan").Int() ?? 1, 1, 100), look.El("shd").At("fill") is { } fill and not "auto" ? OfficeXml.Hex(fill) : null, isCovered));
                }

                if (cells.Count > 0)
                {
                    rows.Add(new FlowTableRow(cells, row.El("trPr", "tblHeader").OnOff() == true));
                }
            }

            var alignment = properties.El("jc").Val() switch { "center" => FlowAlignment.Center, "right" or "end" => FlowAlignment.Right, _ => FlowAlignment.Left };
            return new FlowTable(rows) { Widths = widths, Alignment = alignment, HasBorders = borders?.Elements().Any(b => b.Val() is not (null or "none" or "nil")) == true || table.Descendants().Any(e => e.Name.LocalName == "tcBorders") };

            XElement? FindInStyle(string id)
            {
                for (var i = 0; i < 10 && _styles.TryGetValue(id, out var element); i++)
                {
                    if (element.El("tblPr", "tblBorders") is { } found)
                    {
                        return found;
                    }

                    id = element.El("basedOn").Val() ?? string.Empty;
                }

                return null;
            }
        }

        /// <summary>A table begins a page when the first paragraph of a cell in its first row does.</summary>
        private bool BreaksBefore(XElement table) => Rows(table).Take(1).SelectMany(Cells).Any(c =>
            c.Elements().FirstOrDefault(e => e.Name.LocalName != "tcPr") is { Name.LocalName: "p" } first
            && Apply(Resolve(first.El("pPr", "pStyle").Val() ?? _defaultStyle).Paragraph, first.El("pPr")).StartsPage);

        private static IEnumerable<XElement> Rows(XElement table) => table.Elements().SelectMany(e => e.Name.LocalName switch { "tr" => [e], "sdt" => e.El("sdtContent").Els("tr"), "ins" => e.Els("tr"), _ => Enumerable.Empty<XElement>() });

        private static IEnumerable<XElement> Cells(XElement row) => row.Elements().SelectMany(e => e.Name.LocalName switch { "tc" => [e], "sdt" => e.El("sdtContent").Els("tc"), _ => Enumerable.Empty<XElement>() });

        // ------------------------------------------------------------ styles

        private (ParagraphLook Paragraph, RunLook Run) Resolve(string? id, int depth = 0)
        {
            if (id is null || depth > 20 || !_styles.TryGetValue(id, out var style))
            {
                return _default;
            }

            if (!_resolved.TryGetValue(id, out var look))
            {
                var (paragraph, run) = Resolve(style.El("basedOn").Val(), depth + 1);
                paragraph = Apply(paragraph, style.El("pPr"));
                var name = style.El("name").Val() ?? string.Empty;
                var heading = name.StartsWith("heading ", StringComparison.OrdinalIgnoreCase) && int.TryParse(name.AsSpan(8), NumberStyles.None, CultureInfo.InvariantCulture, out var level) ? Math.Clamp(level, 1, 6)
                    : name.Equals("Title", StringComparison.OrdinalIgnoreCase) ? 1 : paragraph.Heading;
                _resolved[id] = look = (paragraph with { Heading = heading }, Apply(run, style.El("rPr")));
            }

            return look;
        }

        private RunLook ApplyStyle(RunLook look, string id, int depth)
        {
            if (depth > 20 || !_styles.TryGetValue(id, out var style))
            {
                return look;
            }

            if (style.El("basedOn").Val() is { } parent)
            {
                look = ApplyStyle(look, parent, depth + 1);
            }

            return Apply(look, style.El("rPr"));
        }

        private RunLook Apply(RunLook look, XElement? p)
        {
            if (p is null)
            {
                return look;
            }

            var fonts = p.El("rFonts");
            var color = p.El("color");
            var shade = p.El("shd").At("fill");
            return new RunLook(
                p.El("b").OnOff() ?? look.Bold,
                p.El("i").OnOff() ?? look.Italic,
                p.El("u") is { } u ? u.Val() is not (null or "none") : look.Underline,
                (p.El("strike") ?? p.El("dstrike")).OnOff() ?? look.Strike,
                (p.El("vanish") ?? p.El("webHidden")).OnOff() ?? look.Hidden,
                p.El("caps").OnOff() ?? look.Caps,
                p.El("sz").Num() is { } half ? Math.Clamp(half / 2 * 96 / 72, 4, 400) : look.Size,
                _theme.ResolveFont(fonts.At("asciiTheme")) ?? fonts.At("ascii") ?? fonts.At("hAnsi") ?? look.Font,
                color is null ? look.Color : color.Val() == "auto" ? null : (color.At("themeColor") is { } theme && color.At("themeTint") is null && color.At("themeShade") is null ? _theme.ByName(Map(theme)) : null) ?? OfficeXml.Hex(color.Val()) ?? look.Color,
                p.El("highlight").Val() is { } highlight ? Highlight(highlight) : shade is not null and not "auto" ? OfficeXml.Hex(shade) : look.Highlight,
                p.El("vertAlign").Val() switch { "superscript" => 1, "subscript" => -1, null => look.Level, _ => 0 });

            static string Map(string name) => name switch { "text1" => "dk1", "text2" => "dk2", "background1" => "lt1", "background2" => "lt2", "dark1" => "dk1", "light1" => "lt1", "dark2" => "dk2", "light2" => "lt2", "hyperlink" => "hlink", _ => name };
        }

        private static ParagraphLook Apply(ParagraphLook look, XElement? p)
        {
            if (p is null)
            {
                return look;
            }

            var indent = p.El("ind");
            var spacing = p.El("spacing");
            var list = p.El("numPr");
            var line = spacing.Num("line");
            return look with
            {
                Alignment = p.El("jc").Val() switch { "center" => FlowAlignment.Center, "right" or "end" => FlowAlignment.Right, "both" or "distribute" => FlowAlignment.Justify, "left" or "start" => FlowAlignment.Left, _ => look.Alignment },
                Left = (indent.Num("left") ?? indent.Num("start")) is { } left ? OfficeXml.Twips(left) : look.Left,
                Right = (indent.Num("right") ?? indent.Num("end")) is { } right ? OfficeXml.Twips(right) : look.Right,
                FirstLine = indent.Num("hanging") is { } hanging ? -OfficeXml.Twips(hanging) : indent.Num("firstLine") is { } first ? OfficeXml.Twips(first) : look.FirstLine,
                Before = spacing.Num("before") is { } before ? OfficeXml.Twips(before) : look.Before,
                After = spacing.Num("after") is { } after ? OfficeXml.Twips(after) : look.After,
                Line = line is { } l && spacing.At("lineRule") is null or "auto" ? Math.Clamp((line ?? 240) / 240, 0.5, 5) : look.Line,
                StartsPage = p.El("pageBreakBefore").OnOff() ?? look.StartsPage,
                List = list.El("numId").Val() ?? look.List,
                Level = Math.Clamp(list.El("ilvl").Int() ?? look.Level, 0, 8),
                Heading = p.El("outlineLvl").Int() is >= 0 and < 6 and var outline ? outline + 1 : look.Heading,
            };
        }

        private static int? Highlight(string name) => name switch
        {
            "yellow" => 0xFFFF00,
            "green" => 0x00FF00,
            "cyan" => 0x00FFFF,
            "magenta" => 0xFF00FF,
            "blue" => 0x0000FF,
            "red" => 0xFF0000,
            "darkBlue" => 0x000080,
            "darkCyan" => 0x008080,
            "darkGreen" => 0x008000,
            "darkMagenta" => 0x800080,
            "darkRed" => 0x800000,
            "darkYellow" => 0x808000,
            "darkGray" => 0x808080,
            "lightGray" => 0xC0C0C0,
            "black" => 0,
            _ => null,
        };

        // ------------------------------------------------------------ lists

        private void ReadLists()
        {
            var numbering = OfficeXml.Load(part.NumberingDefinitionsPart, ct);
            var templates = numbering.Els("abstractNum").Where(a => a.At("abstractNumId") is not null).GroupBy(a => a.At("abstractNumId")!).ToDictionary(g => g.Key, g => g.First());
            foreach (var number in numbering.Els("num"))
            {
                if (number.At("numId") is not { } id || !templates.TryGetValue(number.El("abstractNumId").Val() ?? string.Empty, out var template))
                {
                    continue;
                }

                var levels = Enumerable.Range(0, 9).Select(_ => new ListLevel()).ToArray();
                foreach (var level in template.Els("lvl").Concat(number.Els("lvlOverride").Select(o => o.El("lvl")).OfType<XElement>()))
                {
                    if (level.Int("ilvl") is >= 0 and < 9 and var index)
                    {
                        var indent = level.El("pPr", "ind");
                        levels[index] = new ListLevel
                        {
                            Format = level.El("numFmt").Val() ?? "decimal",
                            Text = Short(level.El("lvlText").Val() ?? string.Empty),
                            Start = Math.Clamp(level.El("start").Int() ?? 1, 0, 32767),
                            Left = (indent.Num("left") ?? indent.Num("start")) is { } left ? OfficeXml.Twips(left) : null,
                            FirstLine = indent.Num("hanging") is { } hanging ? -OfficeXml.Twips(hanging) : indent.Num("firstLine") is { } first ? OfficeXml.Twips(first) : null,
                        };
                    }
                }

                // "Set Numbering Value" lets a list begin anywhere.
                foreach (var change in number.Els("lvlOverride"))
                {
                    if (change.Int("ilvl") is >= 0 and < 9 and var index && change.El("startOverride").Int() is { } start)
                    {
                        levels[index] = levels[index] with { Start = Math.Clamp(start, 0, 32767) };
                    }
                }

                _lists[id] = levels;
            }
        }

        private static string Short(string marker) => marker.Length > LongestMarker ? marker[..LongestMarker] : marker;

        private string? Count(string id, ListLevel[] levels, int level)
        {
            if (!_counters.TryGetValue(id, out var counters))
            {
                _counters[id] = counters = new int[9];
            }

            counters[level]++;
            Array.Clear(counters, level + 1, 8 - level);
            if (levels[level].Format == "none")
            {
                return null;
            }

            if (levels[level].Format == "bullet")
            {
                // The bullets of the symbol fonts have private characters that no other font has.
                return levels[level].Text is [>= '\uF000' and <= '\uF0FF' and var symbol, ..] ? symbol switch { '\uF0A7' => "▪", '\uF06F' or 'o' => "◦", '\uF0FC' => "✓", '\uF0D8' => "➢", _ => "•" }
                    : levels[level].Text is "o" ? "◦" : levels[level].Text;
            }

            var text = new StringBuilder(levels[level].Text);
            for (var i = 0; i <= level; i++)
            {
                text.Replace($"%{i + 1}", Number(Math.Max(1, counters[i]) + levels[i].Start - 1, levels[i].Format));
                if (text.Length > 1000)
                {
                    break; // a number that is named again and again
                }
            }

            return Short(text.ToString());
        }

        internal static string Number(int value, string format)
        {
            switch (format)
            {
                case "lowerLetter" or "upperLetter" when value < 1:
                    return string.Empty;
                case "lowerLetter" or "upperLetter":
                    var letters = new string((char)('a' + ((value - 1) % 26)), Math.Min(40, ((value - 1) / 26) + 1));
                    return format == "upperLetter" ? letters.ToUpperInvariant() : letters;
                case "lowerRoman" or "upperRoman":
                    var result = new StringBuilder();
                    foreach (var (size, name) in ((int, string)[])[(1000, "m"), (900, "cm"), (500, "d"), (400, "cd"), (100, "c"), (90, "xc"), (50, "l"), (40, "xl"), (10, "x"), (9, "ix"), (5, "v"), (4, "iv"), (1, "i")])
                    {
                        for (; value >= size && result.Length < 40; value -= size)
                        {
                            result.Append(name);
                        }
                    }

                    return format == "upperRoman" ? result.ToString().ToUpperInvariant() : result.ToString();
                case "decimalZero":
                    return value.ToString("00", CultureInfo.InvariantCulture);
                default:
                    return value.ToString(CultureInfo.InvariantCulture);
            }
        }
    }
}
