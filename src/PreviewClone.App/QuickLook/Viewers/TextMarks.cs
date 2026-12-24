using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// The coloured backgrounds of a text. XAML knows them only as positions in the whole text, so that the place of every character is
/// counted while the paragraphs are made: a line break is one, but neither the end of a paragraph nor an element inside the text is.
/// </summary>
internal sealed class TextMarks
{
    private readonly List<(int Start, int Length, int Background, int Foreground)> _marks = [];
    private int _paragraph;

    /// <summary>Removes the invisible character that gives an empty paragraph its height.</summary>
    /// <param name="text">Text of a document.</param>
    /// <returns>The text to copy.</returns>
    public static string Clean(string text) => text.Replace("\u200B", string.Empty, StringComparison.Ordinal);

    /// <summary>Gets the position behind everything that was counted.</summary>
    public int Position { get; private set; }

    /// <summary>Counts characters.</summary>
    /// <param name="length">How many.</param>
    /// <param name="background">The colour behind them as 0xRRGGBB, or <see langword="null"/>.</param>
    /// <param name="foreground">Their own colour.</param>
    public void Add(int length, int? background = null, int foreground = 0)
    {
        if (background is { } color && length > 0)
        {
            _marks.Add((Position, length, color, foreground));
        }

        Position += length;
    }

    /// <summary>
    /// Ends a paragraph. One without any characters (an empty one, a picture, a row of a table) gets one that nobody sees: XAML ends the
    /// whole process when it draws a coloured background behind such a paragraph.
    /// </summary>
    /// <param name="paragraph">The paragraph.</param>
    public void End(Paragraph paragraph)
    {
        if (Position == _paragraph)
        {
            paragraph.Inlines.Add(new Run { Text = "\u200B", FontSize = paragraph.Inlines.Count > 0 ? 1 : paragraph.FontSize });
            Position++;
        }

        _paragraph = Position;
    }

    /// <summary>Colours the text and forgets the marks; further paragraphs can follow.</summary>
    /// <param name="text">The element with the paragraphs that were counted.</param>
    public void Apply(RichTextBlock text)
    {
        foreach (var group in _marks.GroupBy(m => (m.Background, m.Foreground)))
        {
            var highlighter = new TextHighlighter { Background = FlowRenderer.Solid(group.Key.Background), Foreground = FlowRenderer.Solid(group.Key.Foreground) };
            foreach (var mark in group)
            {
                highlighter.Ranges.Add(new TextRange(mark.Start, mark.Length));
            }

            text.TextHighlighters.Add(highlighter);
        }

        _marks.Clear();
    }
}
