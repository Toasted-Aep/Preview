using System.Globalization;
using System.Net;
using Markdig;
using Markdig.Extensions.Tables;
using Markdig.Extensions.TaskLists;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace PreviewClone.QuickLook.Content;

/// <summary>Reads Markdown as GitHub does: with tables, check boxes, struck out text and plain addresses.</summary>
public static class MarkdownReader
{
    private const int DeepestNesting = 24;
    private static readonly MarkdownPipeline s_pipeline = new MarkdownPipelineBuilder().UsePipeTables().UseTaskLists().UseEmphasisExtras().UseAutoLinks().UseYamlFrontMatter().Build();

    /// <summary>Reads a document.</summary>
    /// <param name="markdown">The source.</param>
    /// <param name="folder">The folder of the file, for the pictures next to it; <see langword="null"/> for none.</param>
    /// <returns>The document.</returns>
    public static FlowDocument Read(string markdown, string? folder)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        MarkdownDocument document;
        try
        {
            document = Markdown.Parse(markdown, s_pipeline);
        }
        catch (ArgumentException)
        {
            // Nested so deeply that nobody wrote it by hand: the source is all there is to show.
            return new FlowDocument([new FlowCode(string.Empty, markdown.ReplaceLineEndings("\n").Split('\n'))]);
        }

        return new FlowDocument(ReadBlocks(document, folder, 0));
    }

    /// <summary>Returns the picture an address means, if it is a file on this PC.</summary>
    /// <param name="address">The address in the document.</param>
    /// <param name="folder">The folder of the document.</param>
    /// <returns>The path, or <see langword="null"/>. A look at a file must not contact another computer, so that addresses in the
    /// internet or on a server are never opened.</returns>
    public static string? ResolveImage(string? address, string? folder)
    {
        if (string.IsNullOrWhiteSpace(address) || folder is null)
        {
            return null;
        }

        try
        {
            var name = address;
            if (Uri.TryCreate(address, UriKind.Absolute, out var uri))
            {
                if (!uri.IsFile || uri.IsUnc)
                {
                    return null;
                }

                name = uri.LocalPath;
            }
            else
            {
                var end = name.IndexOfAny(['?', '#']);
                name = Uri.UnescapeDataString(end < 0 ? name : name[..end]);
            }

            var path = Path.GetFullPath(name.Replace('/', Path.DirectorySeparatorChar), folder);

            // A document on a server may show the pictures next to it, but none leads to another server.
            return (FolderBoundary.Contains(path, Path.GetFullPath(folder)) || FolderBoundary.IsOnDrive(path)) && File.Exists(path) ? path : null;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return null;
        }
    }

    private static List<FlowBlock> ReadBlocks(ContainerBlock container, string? folder, int depth)
    {
        var blocks = new List<FlowBlock>();
        if (depth > DeepestNesting)
        {
            return blocks;
        }

        foreach (var block in container)
        {
            switch (block)
            {
                case HeadingBlock heading:
                    blocks.Add(new FlowParagraph(ReadInlines(heading.Inline, folder)) { Heading = Math.Clamp(heading.Level, 1, 6) });
                    break;
                case ParagraphBlock paragraph:
                    blocks.Add(new FlowParagraph(ReadInlines(paragraph.Inline, folder)));
                    break;
                case ThematicBreakBlock:
                    blocks.Add(new FlowRule());
                    break;
                case QuoteBlock quote:
                    blocks.Add(new FlowQuote(ReadBlocks(quote, folder, depth + 1)));
                    break;
                case ListBlock list:
                    blocks.Add(ReadList(list, folder, depth));
                    break;
                case Table table:
                    blocks.Add(ReadTable(table, folder, depth));
                    break;
                case Markdig.Extensions.Yaml.YamlFrontMatterBlock:
                    break; // settings for a web site, not content
                case HtmlBlock html when html.Type == HtmlBlockType.Comment:
                    break;
                case CodeBlock code:
                    blocks.Add(new FlowCode((code as FencedCodeBlock)?.Info ?? (block is HtmlBlock ? "html" : string.Empty), ReadLines(code)));
                    break;
                case LeafBlock leaf when leaf is not LinkReferenceDefinition && ReadLines(leaf) is { Count: > 0 } lines:
                    blocks.Add(leaf is HtmlBlock ? new FlowCode("html", lines) : new FlowParagraph([new FlowRun(string.Join('\n', lines))]));
                    break;
                case LinkReferenceDefinitionGroup:
                    break;
                case ContainerBlock other:
                    blocks.AddRange(ReadBlocks(other, folder, depth + 1));
                    break;
            }
        }

        return blocks;
    }

    private static FlowList ReadList(ListBlock list, string? folder, int depth)
    {
        var number = int.TryParse(list.OrderedStart, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 1;
        var bullet = (depth % 3) switch { 0 => "•", 1 => "◦", _ => "▪" };
        var items = new List<FlowListItem>();
        foreach (var item in list.OfType<ListItemBlock>())
        {
            bool? isChecked = null;
            if (item.FirstOrDefault() is ParagraphBlock { Inline: { } inlines } && inlines.FirstChild is TaskList task)
            {
                isChecked = task.Checked;
            }

            items.Add(new FlowListItem(list.IsOrdered ? string.Create(CultureInfo.InvariantCulture, $"{number++}.") : bullet, isChecked, ReadBlocks(item, folder, depth + 1)));
        }

        return new FlowList(items);
    }

    private static FlowTable ReadTable(Table table, string? folder, int depth)
    {
        var rows = new List<FlowTableRow>();
        foreach (var row in table.OfType<TableRow>())
        {
            var cells = new List<FlowTableCell>();
            foreach (var cell in row.OfType<TableCell>())
            {
                var column = cell.ColumnIndex >= 0 ? cell.ColumnIndex : cells.Count;
                var alignment = column < table.ColumnDefinitions.Count ? table.ColumnDefinitions[column].Alignment switch
                {
                    TableColumnAlign.Center => FlowAlignment.Center,
                    TableColumnAlign.Right => FlowAlignment.Right,
                    _ => FlowAlignment.Left,
                } : FlowAlignment.Left;
                cells.Add(new FlowTableCell([.. ReadBlocks(cell, folder, depth + 1).Select(b => b is FlowParagraph p ? p with { Alignment = alignment } : b)], Math.Max(1, cell.ColumnSpan)));
            }

            rows.Add(new FlowTableRow(cells, row.IsHeader));
        }

        return new FlowTable(rows);
    }

    private static List<string> ReadLines(LeafBlock block)
    {
        var lines = new List<string>();
        for (var i = 0; i < block.Lines.Count; i++)
        {
            lines.Add(block.Lines.Lines[i].Slice.ToString());
        }

        while (lines.Count > 0 && lines[^1].Length == 0)
        {
            lines.RemoveAt(lines.Count - 1);
        }

        return lines;
    }

    private static List<FlowRun> ReadInlines(ContainerInline? container, string? folder)
    {
        var runs = new List<FlowRun>();
        if (container is not null)
        {
            Append(container, new FlowRun(string.Empty), 0);
        }

        return runs;

        void Append(ContainerInline inlines, FlowRun style, int depth)
        {
            if (depth > DeepestNesting)
            {
                return;
            }

            var isAfterBox = false;
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case TaskList:
                        isAfterBox = true;
                        break;
                    case LiteralInline literal:
                        var text = literal.Content.ToString();
                        runs.Add(style with { Text = isAfterBox ? text.TrimStart() : text });
                        isAfterBox = false;
                        break;
                    case CodeInline code:
                        runs.Add(style with { Text = code.Content, IsCode = true });
                        break;
                    case LineBreakInline line:
                        runs.Add(style with { Text = line.IsHard ? "\n" : " " });
                        break;
                    case HtmlEntityInline entity:
                        runs.Add(style with { Text = entity.Transcoded.ToString() });
                        break;
                    case AutolinkInline link:
                        runs.Add(style with { Text = link.Url, Link = link.IsEmail ? "mailto:" + link.Url : link.Url });
                        break;
                    case HtmlInline html:
                        // Tags have no meaning here, except the line break that many people write.
                        if (html.Tag.StartsWith("<br", StringComparison.OrdinalIgnoreCase))
                        {
                            runs.Add(style with { Text = "\n" });
                        }

                        break;
                    case LinkInline { IsImage: true } image:
                        var description = string.Concat(image.Descendants<LiteralInline>().Select(l => l.Content.ToString()));
                        var path = ResolveImage(image.Url, folder);
                        runs.Add(path is not null
                            ? style with { Text = string.Empty, Image = new FlowImage(null, path, description) }
                            : style with { Text = description.Length > 0 ? $"[Picture: {description}]" : "[Picture]", IsItalic = true, Link = style.Link ?? (IsWeb(image.Url) ? image.Url : null) });
                        break;
                    case LinkInline link:
                        Append(link, style with { Link = link.GetDynamicUrl?.Invoke() ?? link.Url }, depth + 1);
                        break;
                    case EmphasisInline emphasis:
                        Append(emphasis, emphasis.DelimiterChar switch
                        {
                            '~' when emphasis.DelimiterCount == 1 => style with { Level = -1 },
                            '~' => style with { IsStruck = true },
                            '^' => style with { Level = 1 },
                            '+' => style with { IsUnderlined = true },
                            '=' => style with { Highlight = 0xFFE58A },
                            _ when emphasis.DelimiterCount >= 2 => style with { IsBold = true },
                            _ => style with { IsItalic = true },
                        }, depth + 1);
                        break;
                    case ContainerInline other:
                        Append(other, style, depth + 1);
                        break;
                    default:
                        runs.Add(style with { Text = WebUtility.HtmlDecode(inline.ToString() ?? string.Empty) });
                        break;
                }
            }
        }
    }

    private static bool IsWeb(string? address) => Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);
}
