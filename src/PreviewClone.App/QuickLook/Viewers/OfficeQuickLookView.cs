using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;
using Path = System.IO.Path;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Word and RTF documents as pages, and presentations as slides, one below the other.</summary>
internal sealed class OfficeQuickLookView : QuickLookViewer
{
    private const int MostPages = 250;

    // The first pages come with the window; the others are made while they can already be read.
    private static readonly TimeSpan s_firstPortion = TimeSpan.FromMilliseconds(60);
    private static readonly TimeSpan s_portion = TimeSpan.FromMilliseconds(8);
    private readonly Grid _root = new();
    private readonly SectionList _list = new() { Spacing = 18, ContentPadding = new Thickness(24, 14, 24, 24) };
    private readonly StackPanel _pages = new() { Spacing = 18, HorizontalAlignment = HorizontalAlignment.Center, Padding = new Thickness(24, 14, 24, 24) };
    private readonly ScrollViewer _scroller = new() { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto, ZoomMode = ZoomMode.Enabled, MinZoomFactor = 0.3f, MaxZoomFactor = 5 };
    private readonly PagePill _pill = new();
    private readonly FlowDocument? _document;
    private readonly SlideDeck? _deck;
    private DocumentPages? _content;
    private bool _isDisposed;
    private bool _isWaiting;
    private bool _isComplete;
    private int _count;

    private OfficeQuickLookView(FlowDocument document)
    {
        _document = document;
        _scroller.Content = _pages;
        _root.Children.Add(_scroller);
        _root.Children.Add(_pill);
        _scroller.ViewChanged += (_, _) => OnScrolled();
        _scroller.SizeChanged += (_, _) =>
        {
            FitWidth();
            OnScrolled(); // more pages can be visible now
        };
        CreatePages();
    }

    private OfficeQuickLookView(SlideDeck deck)
    {
        _deck = deck;
        _count = deck.Slides.Count;
        _root.Children.Add(_list);
        _root.Children.Add(_pill);
        _list.ColumnWidth = 1600;
        _list.SetSections([.. deck.Slides.Select(s => (Func<FrameworkElement>)(() => CreateSlide(s)))]);
        _list.Scrolled += (_, _) => UpdatePill();
        _list.Loaded += (_, _) => UpdatePill();
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override SizeD NaturalSize => _deck is { } deck ? new SizeD(960, Math.Min(760, (912 * deck.Height / deck.Width) + 28 + QuickLookPeekWindow.TitleBarHeight)) : new SizeD(860, 900);

    /// <inheritdoc />
    public override bool KeepsShape => _deck is not null;

    /// <inheritdoc />
    public override bool CanZoom => true;

    /// <inheritdoc />
    public override bool IsActualSize => _deck is { } deck ? Math.Abs((_list.FittedWidth * _list.Zoom) - deck.Width) < deck.Width * 0.01 : Math.Abs(_scroller.ZoomFactor - 1) < 0.01;

    /// <inheritdoc />
    public override string Detail => _deck is not null ? $"Slides {_count}, {_list.RealizedCount} made, zoom {_list.Zoom:0.##}" : $"Document {_count} pages{(_isComplete ? string.Empty : _isWaiting ? " so far" : ", more are being made")}, {_document!.Blocks.Count} blocks";

    /// <summary>Opens a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer.</returns>
    public static async Task<OfficeQuickLookView> OpenAsync(string path, CancellationToken ct) => Path.GetExtension(path).ToUpperInvariant() switch
    {
        ".RTF" => new OfficeQuickLookView(await RtfReader.ReadAsync(path, ct)),
        ".PPTX" or ".PPTM" => new OfficeQuickLookView(await SlidesReader.ReadAsync(path, ct)),
        _ => new OfficeQuickLookView(await WordReader.ReadAsync(path, ct)),
    };

    /// <inheritdoc />
    public override void ZoomIn() => ZoomBy(1.2f);

    /// <inheritdoc />
    public override void ZoomOut() => ZoomBy(1 / 1.2f);

    /// <inheritdoc />
    public override void ZoomToFit()
    {
        if (_deck is null)
        {
            FitWidth();
        }
        else
        {
            ZoomSlides(1);
        }
    }

    /// <inheritdoc />
    public override void ZoomToActualSize()
    {
        if (_deck is { } deck)
        {
            ZoomSlides(deck.Width / _list.FittedWidth);
        }
        else
        {
            Zoom(1);
        }
    }

    /// <inheritdoc />
    public override bool Copy()
        => _deck is not null ? _list.CopySelection() : SectionList.CopySelection([_pages]);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _isDisposed = true;
        _list.Close();
    }

    private void ZoomBy(float factor)
    {
        if (_deck is null)
        {
            Zoom(_scroller.ZoomFactor * factor);
        }
        else
        {
            ZoomSlides(_list.Zoom * factor);
        }
    }

    private void ZoomSlides(double zoom)
    {
        _list.ZoomTo(zoom);
        OnChanged();
    }

    private void Zoom(float zoom) => _scroller.ChangeView(null, null, zoom, true);

    private void FitWidth()
    {
        if (_document?.Page is { } page && _scroller.ViewportWidth > 0)
        {
            Zoom((float)Math.Clamp((_scroller.ViewportWidth - 1) / (page.Width + 48), 0.3, 1.6));
        }
    }

    // ---------------------------------------------------------------- pages

    private void CreatePages()
    {
        _content = new DocumentPages(_document!, _pages);
        _content.Begin();
        _count = _pages.Children.Count;
        _root.Loaded += OnLoaded;

        void OnLoaded(object sender, RoutedEventArgs e)
        {
            _root.Loaded -= OnLoaded;
            UiThread.Guard(() => MakePages(s_firstPortion));
        }
    }

    private void MakePages(TimeSpan time)
    {
        if (_isDisposed)
        {
            return;
        }

        var hasMore = _content!.Continue(time, MostPages);
        _count = _pages.Children.Count;
        _isComplete = !hasMore;
        _isWaiting = hasMore && _content.IsFarAhead(LastVisiblePage);
        UpdatePill();
        if (hasMore)
        {
            if (!_isWaiting)
            {
                MakeMorePages();
            }

            return;
        }

        if (_content.IsCut || _document!.IsCut)
        {
            _pages.Children.Add(new TextBlock { Text = "The document is longer than this preview.", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 4, 0, 12) }.WithBrush("SecondaryTextBrush"));
        }

        OnChanged();
    }

    private void MakeMorePages() => _root.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => UiThread.Guard(() => MakePages(s_portion)));

    private void OnScrolled()
    {
        UpdatePill();
        if (_isWaiting && !_content!.IsFarAhead(LastVisiblePage))
        {
            _isWaiting = false;
            MakeMorePages();
        }
    }

    /// <summary>Gets the page in the middle of the window, from 0.</summary>
    private int CurrentPage => PageAt(_scroller.ViewportHeight / 2);

    private int LastVisiblePage => PageAt(_scroller.ViewportHeight);

    /// <summary>Returns the page at a height of the window, from 0.</summary>
    private int PageAt(double height)
    {
        var page = 0;
        var y = (_scroller.VerticalOffset + height) / _scroller.ZoomFactor;
        while (page + 1 < _count && _pages.Children[page + 1].ActualOffset is { Y: > 0 } next && next.Y <= y)
        {
            page++;
        }

        return page;
    }

    private void UpdatePill()
    {
        var current = _deck is not null ? Math.Clamp(_list.CurrentIndex, 0, Math.Max(0, _count - 1)) : CurrentPage;
        _pill.Show(_deck is not null ? "Slide" : "Page", current + 1, _count, _deck is null && !_isComplete);
    }

    // ---------------------------------------------------------------- slides

    private Viewbox CreateSlide(Slide slide)
    {
        var canvas = new Microsoft.UI.Xaml.Controls.Canvas { Width = _deck!.Width, Height = _deck.Height, Background = Fill(slide.Background), RequestedTheme = ElementTheme.Light };
        canvas.Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, _deck.Width, _deck.Height) };
        if (slide.Picture is { } picture)
        {
            canvas.Children.Add(DocumentImage.Create(picture with { Width = _deck.Width, Height = _deck.Height }, _deck.Width));
        }

        foreach (var shape in slide.Shapes)
        {
            var element = CreateShape(shape);
            Microsoft.UI.Xaml.Controls.Canvas.SetLeft(element, shape.X);
            Microsoft.UI.Xaml.Controls.Canvas.SetTop(element, shape.Y);
            canvas.Children.Add(element);
        }

        return new Viewbox { Stretch = Stretch.Uniform, Child = canvas };
    }

    private static Grid CreateShape(SlideShape shape)
    {
        var grid = new Grid { Width = Math.Max(1, shape.Width), Height = Math.Max(1, shape.Height) };
        if (shape.Rotation != 0)
        {
            grid.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
            grid.RenderTransform = new RotateTransform { Angle = shape.Rotation };
        }

        if (shape.Fill.Count > 0 || shape.Line is not null)
        {
            grid.Children.Add(CreateGeometry(shape));
        }

        if (shape.Picture is { } picture)
        {
            var (left, top, right, bottom) = shape.Crop.Count == 4 ? (shape.Crop[0], shape.Crop[1], shape.Crop[2], shape.Crop[3]) : (0, 0, 0, 0);
            var width = shape.Width / Math.Max(0.01, 1 - left - right);
            var height = shape.Height / Math.Max(0.01, 1 - top - bottom);
            var image = DocumentImage.Create(picture with { Width = width, Height = height }, width);
            image.HorizontalAlignment = HorizontalAlignment.Left;
            image.VerticalAlignment = VerticalAlignment.Top;
            image.Margin = new Thickness(-left * width, -top * height, -right * width, -bottom * height);
            grid.Children.Add(new Grid { Clip = new RectangleGeometry { Rect = new Windows.Foundation.Rect(0, 0, shape.Width, shape.Height) }, Children = { image } });
        }

        if (shape.IsFlippedX || shape.IsFlippedY)
        {
            foreach (var child in grid.Children)
            {
                child.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
                child.RenderTransform = new ScaleTransform { ScaleX = shape.IsFlippedX ? -1 : 1, ScaleY = shape.IsFlippedY ? -1 : 1 };
            }
        }

        var renderer = new FlowRenderer(isPaper: true, isDark: false);
        if (shape.Table is { } table)
        {
            grid.Children.Add(renderer.CreateTable(table, shape.Width));
        }
        else if (shape.Text.Count > 0)
        {
            var text = renderer.CreateText(shape.Text, shape.Width);
            text.TextWrapping = shape.Wraps ? TextWrapping.Wrap : TextWrapping.NoWrap;
            text.Margin = new Thickness(shape.Inset[0], shape.Inset[1], shape.Inset[2], shape.Inset[3]);
            text.VerticalAlignment = shape.Anchor switch { 1 => VerticalAlignment.Center, 2 => VerticalAlignment.Bottom, _ => VerticalAlignment.Top };

            grid.Children.Add(text);
        }

        return grid;
    }

    private static Shape CreateGeometry(SlideShape shape)
    {
        double w = shape.Width, h = shape.Height, short_ = Math.Min(w, h);
        Shape element = shape.Geometry switch
        {
            "ellipse" or "flowChartConnector" or "donut" => new Ellipse(),
            "roundRect" or "flowChartAlternateProcess" or "wedgeRoundRectCallout" => new Rectangle { RadiusX = short_ * 0.167, RadiusY = short_ * 0.167 },
            "line" or "straightConnector1" or "bentConnector3" or "curvedConnector3" => new Line { X2 = w, Y2 = h },
            "triangle" or "flowChartExtract" => Outline((w / 2, 0), (w, h), (0, h)),
            "rtTriangle" => Outline((0, 0), (w, h), (0, h)),
            "diamond" or "flowChartDecision" => Outline((w / 2, 0), (w, h / 2), (w / 2, h), (0, h / 2)),
            "parallelogram" or "flowChartInputOutput" => Outline((short_ * 0.25, 0), (w, 0), (w - (short_ * 0.25), h), (0, h)),
            "trapezoid" => Outline((short_ * 0.25, 0), (w - (short_ * 0.25), 0), (w, h), (0, h)),
            "hexagon" => Outline((short_ * 0.25, 0), (w - (short_ * 0.25), 0), (w, h / 2), (w - (short_ * 0.25), h), (short_ * 0.25, h), (0, h / 2)),
            "homePlate" => Outline((0, 0), (w - (short_ * 0.5), 0), (w, h / 2), (w - (short_ * 0.5), h), (0, h)),
            "chevron" => Outline((0, 0), (w - (short_ * 0.5), 0), (w, h / 2), (w - (short_ * 0.5), h), (0, h), (short_ * 0.5, h / 2)),
            "rightArrow" => Outline((0, h * 0.25), (w - (short_ * 0.5), h * 0.25), (w - (short_ * 0.5), 0), (w, h / 2), (w - (short_ * 0.5), h), (w - (short_ * 0.5), h * 0.75), (0, h * 0.75)),
            "leftArrow" => Outline((w, h * 0.25), (short_ * 0.5, h * 0.25), (short_ * 0.5, 0), (0, h / 2), (short_ * 0.5, h), (short_ * 0.5, h * 0.75), (w, h * 0.75)),
            "downArrow" => Outline((w * 0.25, 0), (w * 0.75, 0), (w * 0.75, h - (short_ * 0.5)), (w, h - (short_ * 0.5)), (w / 2, h), (0, h - (short_ * 0.5)), (w * 0.25, h - (short_ * 0.5))),
            "upArrow" => Outline((w * 0.25, h), (w * 0.75, h), (w * 0.75, short_ * 0.5), (w, short_ * 0.5), (w / 2, 0), (0, short_ * 0.5), (w * 0.25, short_ * 0.5)),
            "star5" => Outline([.. Enumerable.Range(0, 10).Select(i => ((w / 2) + (Math.Sin(i * Math.PI / 5) * w / 2 * (i % 2 == 0 ? 1 : 0.4)), (h / 2) - (Math.Cos(i * Math.PI / 5) * h / 2 * (i % 2 == 0 ? 1 : 0.4))))]),
            _ => new Rectangle(),
        };
        element.Fill = shape.Fill.Count > 0 && element is not Line ? Fill(shape.Fill) : null;
        if (shape.Line is { } line)
        {
            element.Stroke = FlowRenderer.Solid(line);
            element.StrokeThickness = shape.LineWidth;
        }

        return element;

        static Polygon Outline(params (double X, double Y)[] points)
        {
            var polygon = new Polygon { StrokeLineJoin = PenLineJoin.Round };
            foreach (var (x, y) in points)
            {
                polygon.Points.Add(new Windows.Foundation.Point(x, y));
            }

            return polygon;
        }
    }

    private static Brush Fill(IReadOnlyList<int> colors)
    {
        if (colors.Count == 1)
        {
            return FlowRenderer.Solid(colors[0]);
        }

        var brush = new LinearGradientBrush { StartPoint = new Windows.Foundation.Point(0.5, 0), EndPoint = new Windows.Foundation.Point(0.5, 1) };
        for (var i = 0; i < colors.Count; i++)
        {
            brush.GradientStops.Add(new GradientStop { Color = FlowRenderer.Solid(colors[i]).Color, Offset = i / (double)(colors.Count - 1) });
        }

        return brush;
    }
}
