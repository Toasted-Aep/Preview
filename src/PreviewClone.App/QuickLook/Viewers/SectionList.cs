using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Elements one below the other that are made when they come into view, in a column that is not too wide to read.</summary>
internal sealed partial class SectionList : UserControl
{
    private readonly ScrollViewer _scroller;
    private readonly Grid _place = new();
    private ItemsRepeater _items;
    private Factory _factory = new();
    private double _columnWidth = 1000;
    private (int Index, double Share)? _held; // the reading position while the list is hidden
    private bool _isRenewed;

    /// <summary>Initializes a new instance of the <see cref="SectionList"/> class.</summary>
    public SectionList()
    {
        _items = CreateItems();
        _place.Children.Add(_items);
        _scroller = new ScrollViewer { Content = _place, HorizontalScrollMode = ScrollMode.Disabled, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Content = _scroller;
        _scroller.ViewChanged += (_, _) => Scrolled?.Invoke(this, EventArgs.Empty);
        _scroller.SizeChanged += (_, _) => ApplyZoom();
    }

    /// <summary>Gets the width the column has without a zoom.</summary>
    public double FittedWidth => Math.Max(1, Math.Min(ColumnWidth, _scroller.ActualWidth - ContentPadding.Left - ContentPadding.Right));

    /// <summary>Gets the zoom: 1 is the width of the window.</summary>
    public double Zoom { get; private set; } = 1;

    /// <summary>Makes the elements wider or narrower. What is in the middle stays there.</summary>
    /// <param name="zoom">The zoom.</param>
    public void ZoomTo(double zoom)
    {
        zoom = Math.Clamp(zoom, 0.25, 6);
        var factor = zoom / Zoom;
        var (x, y) = (_scroller.HorizontalOffset + (_scroller.ViewportWidth / 2), _scroller.VerticalOffset + (_scroller.ViewportHeight / 2));
        Zoom = zoom;
        ApplyZoom();
        _scroller.UpdateLayout();
        _scroller.ChangeView((x * factor) - (_scroller.ViewportWidth / 2), (y * factor) - (_scroller.ViewportHeight / 2), null, true);
    }

    private void ApplyZoom()
    {
        var isZoomed = Math.Abs(Zoom - 1) > 0.001;
        _items.Width = isZoomed ? FittedWidth * Zoom : double.NaN;
        _items.MaxWidth = isZoomed ? double.PositiveInfinity : ColumnWidth;
        _items.HorizontalAlignment = isZoomed ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
        _scroller.HorizontalScrollMode = Zoom > 1 ? ScrollMode.Auto : ScrollMode.Disabled;
        _scroller.HorizontalScrollBarVisibility = Zoom > 1 ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled;
    }

    /// <summary>Raised when the user scrolled.</summary>
    public event EventHandler? Scrolled;

    /// <summary>Gets or sets the space around the content.</summary>
    public Thickness ContentPadding
    {
        get => _items.Margin;
        set => _items.Margin = value;
    }

    /// <summary>Gets or sets the space between two elements.</summary>
    public double Spacing
    {
        get => ((StackLayout)_items.Layout).Spacing;
        set => ((StackLayout)_items.Layout).Spacing = value;
    }

    /// <summary>Gets or sets the largest width of the column.</summary>
    public double ColumnWidth
    {
        get => _columnWidth;
        set
        {
            _columnWidth = value;
            ApplyZoom();
        }
    }

    /// <summary>Gets the number of elements.</summary>
    public int Count => _factory.Sections.Count;

    /// <summary>Gets how many elements were made so far.</summary>
    public int RealizedCount => _factory.Made.Count(m => m is not null);

    /// <summary>Gets the visible height.</summary>
    public double ViewportHeight => _scroller.ViewportHeight;

    /// <summary>Gets the position of the element in the middle of the view.</summary>
    public int CurrentIndex
    {
        get
        {
            var middle = _scroller.ViewportHeight / 2;
            var best = 0;
            for (var i = 0; i < _factory.Made.Length; i++)
            {
                if (_items.TryGetElement(i) is FrameworkElement { ActualHeight: > 0 } element && element.TransformToVisual(_scroller).TransformPoint(default).Y <= middle)
                {
                    best = i;
                }
            }

            return best;
        }
    }

    /// <summary>Shows or hides the list. It keeps its reading position, also when its elements change meanwhile.</summary>
    /// <param name="isShown">Whether it is visible.</param>
    public void Show(bool isShown)
    {
        if (isShown == (Visibility == Visibility.Visible))
        {
            return;
        }

        _held = isShown ? _held : ReadPlace();
        Visibility = Ui.Visible(isShown);
        if (isShown && _isRenewed)
        {
            _isRenewed = false;
            GoTo(_held);
        }
    }

    /// <summary>Changes the elements. The one at the top edge stays there.</summary>
    /// <param name="sections">Functions that make them.</param>
    public void SetSections(IReadOnlyList<Func<FrameworkElement>> sections)
    {
        var isShown = Visibility == Visibility.Visible;
        var place = isShown && RealizedCount > 0 ? ReadPlace() : null;
        _isRenewed |= !isShown;
        if (RealizedCount > 0)
        {
            // An ItemsRepeater keeps every element it was given, only out of sight. So the elements of before go with their list.
            var before = _items;
            before.ItemsSource = null;
            Close();
            _factory = new Factory();
            _items = CreateItems();
            (_items.Margin, _items.Width, _items.MaxWidth, _items.HorizontalAlignment) = (before.Margin, before.Width, before.MaxWidth, before.HorizontalAlignment);
            ((StackLayout)_items.Layout).Spacing = ((StackLayout)before.Layout).Spacing;
            _place.Children.Clear();
            _place.Children.Add(_items);
        }

        _factory.Sections = sections;
        _factory.Made = new UIElement[sections.Count];
        _items.ItemsSource = Enumerable.Range(0, sections.Count).ToList();
        GoTo(place);
    }

    /// <summary>Gets the element at the top edge and which share of its height is above the edge.</summary>
    private (int Index, double Share)? ReadPlace()
    {
        for (var i = 0; _scroller.VerticalOffset > 0 && i < _factory.Made.Length; i++)
        {
            if (_items.TryGetElement(i) is FrameworkElement { ActualHeight: > 0 } element && element.TransformToVisual(_scroller).TransformPoint(default).Y is var top && top + element.ActualHeight > 0)
            {
                return (i, Math.Clamp(-top / element.ActualHeight, 0, 1));
            }
        }

        return null;
    }

    /// <summary>Scrolls to a place. A new list only guesses how high the elements above it are, so it is told which one to make.</summary>
    private void GoTo((int Index, double Share)? place)
    {
        if (place is not { } to || to.Index >= Count)
        {
            return;
        }

        _scroller.UpdateLayout();
        if (_items.GetOrCreateElement(to.Index) is FrameworkElement element)
        {
            _scroller.UpdateLayout();
            var above = to.Share * element.ActualHeight;
            _scroller.ChangeView(null, element.TransformToVisual(_place).TransformPoint(default).Y + above, null, true);
            _scroller.UpdateLayout();

            // The list holds on to an element it was told to make until that comes into view this way; without it, everything stays
            // empty where the user scrolls to next.
            element.StartBringIntoView(new BringIntoViewOptions { AnimationDesired = false, VerticalAlignmentRatio = 0, TargetRect = new Windows.Foundation.Rect(0, above, 1, 1) });
        }
    }

    /// <summary>
    /// Makes no more elements. XAML never lets go of a factory that leads back to its list, and functions that make elements for a
    /// view lead there: without this, the view stays in memory after it was closed.
    /// </summary>
    public void Close() => (_factory.Sections, _factory.Made) = ([], []);

    private ItemsRepeater CreateItems() => new() { Layout = new StackLayout(), ItemTemplate = _factory, HorizontalAlignment = HorizontalAlignment.Stretch, MaxWidth = 1000, VerticalCacheLength = 1 };

    /// <summary>Copies the selected text.</summary>
    /// <returns>Whether there was one.</returns>
    public bool CopySelection() => CopySelection(_factory.Made.OfType<DependencyObject>());

    /// <summary>Copies the selected text of some elements.</summary>
    /// <param name="elements">The elements.</param>
    /// <returns>Whether there was one.</returns>
    public static bool CopySelection(IEnumerable<DependencyObject> elements)
    {
        var parts = elements.SelectMany(TextsIn).Select(TextMarks.Clean).Where(t => t.Length > 0).ToArray();
        if (parts.Length == 0)
        {
            return false;
        }

        Ai.ClipboardWriter.SetText(string.Join(Environment.NewLine, parts));
        return true;

        static IEnumerable<string> TextsIn(DependencyObject element)
        {
            switch (element)
            {
                case RichTextBlock text:
                    yield return text.SelectedText;
                    break;
                case TextBlock text:
                    yield return text.SelectedText;
                    yield break;
            }

            for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            {
                foreach (var inner in TextsIn(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i)))
                {
                    yield return inner;
                }
            }
        }
    }

    /// <summary>Makes each element once and keeps it, so that a selection survives scrolling.</summary>
    private sealed partial class Factory : IElementFactory
    {
        public IReadOnlyList<Func<FrameworkElement>> Sections { get; set; } = [];

        public UIElement?[] Made { get; set; } = [];

        public UIElement GetElement(ElementFactoryGetArgs args)
        {
            var index = (int)args.Data;
            return index < Made.Length ? Made[index] ??= Make(index) : Make(index);
        }

        public void RecycleElement(ElementFactoryRecycleArgs args)
        {
        }

        private FrameworkElement Make(int index)
        {
            FrameworkElement? element = null;
            if (index < Sections.Count)
            {
                UiThread.Guard(() => element = Sections[index]());
            }

            return element ?? new Border { Height = 1 }; // a part that cannot be shown does not take the others with it
        }
    }
}
