using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.QuickLook.Content;
using Windows.Foundation;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// Puts a document on pages, little by little. Text flows from one page to the next by itself, but XAML does not break in front of
/// elements inside a text: a table would end at the end of its first page. So that rows and pictures are placed here, each as a whole.
/// </summary>
/// <param name="document">The document.</param>
/// <param name="pages">Receives the pages.</param>
internal sealed class DocumentPages(FlowDocument document, StackPanel pages)
{
    private const int LongestText = 80;
    private const double SpaceAfterTable = 8;

    // Each cell and paragraph is an element that needs about 30 KB. Most documents are complete below this; a table with thousands of
    // rows is not made further than somebody reads.
    private const int MostElementsAhead = 4000;
    private readonly List<int> _starts = [];
    private readonly FlowPage _page = document.Page ?? new FlowPage(794, 1123, 96, 96, 96, 96);
    private readonly FlowRenderer _renderer = new(isPaper: true, isDark: false);
    private IEnumerator<Item>? _items;
    private StackPanel _current = new();
    private double _free;
    private bool _isEmpty;
    private FlowingText? _flowing;
    private int _elements;

    /// <summary>Gets a value indicating whether the document goes on after the last page.</summary>
    public bool IsCut { get; private set; }

    private double TextWidth => Math.Max(50, _page.Width - _page.Left - _page.Right);

    private double TextHeight => Math.Max(50, _page.Height - _page.Top - _page.Bottom);

    /// <summary>Fills the first page as far as that is possible before the pages are visible.</summary>
    public void Begin()
    {
        AddPage();
        _items = CreateItems().GetEnumerator();
        while (_flowing is null && pages.Children.Count == 1 && _items.MoveNext())
        {
            Place(_items.Current);
        }
    }

    /// <summary>Goes on for some time.</summary>
    /// <param name="time">How long.</param>
    /// <param name="mostPages">Where the preview ends.</param>
    /// <returns>Whether there is more.</returns>
    public bool Continue(TimeSpan time, int mostPages)
    {
        var start = Stopwatch.GetTimestamp();
        do
        {
            if (_flowing is not null)
            {
                Flow();
            }
            else if (_items!.MoveNext())
            {
                Place(_items.Current);
            }
            else
            {
                return false;
            }
        }
        while (Stopwatch.GetElapsedTime(start) < time && pages.Children.Count <= mostPages);

        if (pages.Children.Count > mostPages)
        {
            pages.Children.RemoveAt(pages.Children.Count - 1); // it was only needed to see that there is one
            IsCut = true;
            return false;
        }

        return true;
    }

    /// <summary>Finds out whether there is enough below a page for now.</summary>
    /// <param name="page">The last page that is visible, from 0.</param>
    /// <returns>Whether making more can wait.</returns>
    public bool IsFarAhead(int page) => page < _starts.Count - 1 && _elements - _starts[Math.Max(0, page)] > MostElementsAhead;

    private static bool HasPicture(FlowParagraph paragraph) => paragraph.Runs.Any(r => r.Image is not null);

    private IEnumerable<Item> CreateItems()
    {
        var text = new List<FlowParagraph>();
        foreach (var block in document.Blocks)
        {
            if (text.Count > 0 && (block is not FlowParagraph next || next.StartsPage || HasPicture(next) || text.Count >= LongestText))
            {
                yield return new Item(_renderer.CreateText(text, TextWidth)) { FirstLine = text[0] };
                text.Clear();
            }

            switch (block)
            {
                case FlowParagraph paragraph:
                    if (paragraph.StartsPage)
                    {
                        yield return new Item(null);
                    }

                    if (HasPicture(paragraph))
                    {
                        yield return new Item(_renderer.CreateText([paragraph], TextWidth)) { IsWhole = true };
                    }
                    else
                    {
                        text.Add(paragraph);
                    }

                    break;
                case FlowTable table:
                    if (table.StartsPage)
                    {
                        yield return new Item(null);
                    }

                    foreach (var row in _renderer.CreateRows(table, TextWidth))
                    {
                        yield return new Item(row) { IsWhole = true };
                    }

                    yield return new Item(new Border { Height = SpaceAfterTable }) { IsWhole = true, IsSpace = true };
                    break;
            }
        }

        if (text.Count > 0)
        {
            yield return new Item(_renderer.CreateText(text, TextWidth)) { FirstLine = text[0] };
        }
    }

    private void AddPage()
    {
        _current = new StackPanel();
        _free = TextHeight;
        _isEmpty = true;
        _starts.Add(_elements);
        pages.Children.Add(new Border
        {
            Width = _page.Width,
            MinHeight = _page.Height, // a row or a picture that is higher than a page makes its page longer
            Background = new SolidColorBrush(Microsoft.UI.Colors.White),
            Padding = new Thickness(_page.Left, _page.Top, _page.Right, _page.Bottom),
            RequestedTheme = ElementTheme.Light,
            Shadow = new ThemeShadow(),
            Translation = new System.Numerics.Vector3(0, 0, 8),
            Child = _current,
        });
    }

    private void Place(Item item)
    {
        if (item.Element is null)
        {
            if (!_isEmpty)
            {
                AddPage();
            }

            return;
        }

        if (item.IsWhole)
        {
            item.Element.Measure(new Size(TextWidth, double.PositiveInfinity));
            var height = item.Element.DesiredSize.Height;
            if (item.IsSpace && (height > _free || _isEmpty))
            {
                return; // the end of the page is space enough
            }

            if (height > _free && !_isEmpty)
            {
                AddPage();
            }

            Add(item.Element);
            _free -= height;
            return;
        }

        if (_free < HeightOf(item.FirstLine) && !_isEmpty)
        {
            AddPage();
        }

        // What does not fit goes on in the next page.
        var text = (RichTextBlock)item.Element;
        text.MaxHeight = _free;
        Add(text);
        _flowing = new FlowingText(text, () => text.HasOverflowContent, new RichTextBlockOverflow());
        text.OverflowContentTarget = _flowing.Next;
    }

    private void Flow()
    {
        var (element, hasMore, next) = _flowing!;
        pages.UpdateLayout();
        if (!hasMore())
        {
            _free -= element.ActualHeight;
            _flowing = null;
            return;
        }

        AddPage();
        next.MaxHeight = _free;
        Add(next);
        _flowing = new FlowingText(next, () => next.HasOverflowContent, new RichTextBlockOverflow());
        next.OverflowContentTarget = _flowing.Next;
    }

    private void Add(FrameworkElement element)
    {
        _current.Children.Add(element);
        _elements += element switch { Grid row => row.Children.Count, RichTextBlock text => text.Blocks.Count, _ => 1 };
        _isEmpty = false;
    }

    private double HeightOf(FlowParagraph? line) => line is null ? 0 : line.SpaceBefore + (line.Runs.Max(r => r.Size > 0 ? r.Size : _renderer.TextSize) * 1.4 * line.LineHeight);

    /// <summary>Something for a page; nothing begins a new one.</summary>
    private sealed record Item(FrameworkElement? Element)
    {
        public bool IsWhole { get; init; }

        public bool IsSpace { get; init; }

        public FlowParagraph? FirstLine { get; init; }
    }

    /// <summary>A text whose end is not placed yet.</summary>
    private sealed record FlowingText(FrameworkElement Element, Func<bool> HasMore, RichTextBlockOverflow Next);
}
