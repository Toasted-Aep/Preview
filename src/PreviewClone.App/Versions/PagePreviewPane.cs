using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using PreviewClone.App.Imaging;

namespace PreviewClone.App.Versions;

/// <summary>
/// One side of the Version History browser: a caption and a vertically scrolling, read-only stack of pages (or image
/// frames), each fitted to the pane. Pages are rendered lazily around the viewport by the source's engine and dropped
/// again when they scroll far away, so large documents stay cheap.
/// </summary>
internal sealed partial class PagePreviewPane : UserControl, IDisposable
{
    private const double Inset = 24;
    private const double Gap = 16;
    private const double ImageInset = 12;

    private const string SkeletonXaml =
        """
        <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid.RowDefinitions><RowDefinition Height="Auto" /><RowDefinition Height="*" /></Grid.RowDefinitions>
          <StackPanel Margin="4,0,4,8" Spacing="1">
            <TextBlock x:Name="PaneTitle" Style="{StaticResource DocTitleTextStyle}" />
            <TextBlock x:Name="PaneDetail" Style="{StaticResource DocSubtitleTextStyle}" />
          </StackPanel>
          <Border Grid.Row="1" CornerRadius="8" Background="{ThemeResource CanvasBackdropBrush}" BorderBrush="{ThemeResource SidebarSeparatorBrush}" BorderThickness="1">
            <Grid>
              <ScrollViewer x:Name="PaneScroller" HorizontalScrollMode="Disabled" HorizontalScrollBarVisibility="Disabled" VerticalScrollMode="Auto" VerticalScrollBarVisibility="Auto" ZoomMode="Disabled" IsTabStop="True" UseSystemFocusVisuals="True">
                <StackPanel x:Name="PaneStack" HorizontalAlignment="Center" Spacing="16" Padding="24" />
              </ScrollViewer>
              <Border x:Name="PaneNoteHost" Visibility="Collapsed" Margin="16" Padding="10,5" CornerRadius="6" HorizontalAlignment="Center" VerticalAlignment="Bottom" Background="{ThemeResource CanvasBackdropBrush}">
                <TextBlock x:Name="PaneNote" Style="{StaticResource DocSubtitleTextStyle}" TextWrapping="Wrap" TextAlignment="Center" />
              </Border>
              <ProgressRing x:Name="PaneRing" Width="32" Height="32" IsActive="False" />
              <StackPanel x:Name="PaneMessageHost" Visibility="Collapsed" Margin="24" MaxWidth="360" HorizontalAlignment="Center" VerticalAlignment="Center" Spacing="14">
                <FontIcon x:Name="PaneGlyph" Visibility="Collapsed" FontSize="64" HorizontalAlignment="Center" FontFamily="{StaticResource ShellIconFontFamily}" Foreground="{ThemeResource SecondaryTextBrush}" />
                <TextBlock x:Name="PaneMessage" TextAlignment="Center" TextWrapping="Wrap" FontSize="13" Foreground="{ThemeResource SecondaryTextBrush}" />
              </StackPanel>
            </Grid>
          </Border>
        </Grid>
        """;

    private const string PaperSlotXaml =
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Border Background="{ThemeResource PageBrush}" BorderBrush="{ThemeResource PageShadowNearBrush}" BorderThickness="1"><Image Stretch="Fill" /></Border>
        </DataTemplate>
        """;

    private const string ImageSlotXaml =
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Border><Image Stretch="Fill" /></Border>
        </DataTemplate>
        """;

    private static DataTemplate? s_paperTemplate;
    private static DataTemplate? s_imageTemplate;

    private readonly ILogger _logger;
    private readonly TextBlock _title;
    private readonly TextBlock _detail;
    private readonly TextBlock _note;
    private readonly Border _noteHost;
    private readonly ScrollViewer _scroller;
    private readonly StackPanel _stack;
    private readonly ProgressRing _ring;
    private readonly TextBlock _message;
    private readonly StackPanel _messageHost;
    private readonly FontIcon _glyph;
    private readonly List<Slot> _slots = [];
    private IPagePreviewSource? _source;
    private CancellationTokenSource? _cts;
    private bool _pumping;
    private bool _pumpRequested;
    private int _pendingScrollPage = -1;
    private double _laidOutWidth;
    private double _laidOutHeight;

    /// <summary>Initializes a new instance of the <see cref="PagePreviewPane"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public PagePreviewPane(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        var root = (Grid)XamlReader.Load(SkeletonXaml);
        _title = (TextBlock)root.FindName("PaneTitle");
        _detail = (TextBlock)root.FindName("PaneDetail");
        _note = (TextBlock)root.FindName("PaneNote");
        _noteHost = (Border)root.FindName("PaneNoteHost");
        _scroller = (ScrollViewer)root.FindName("PaneScroller");
        _stack = (StackPanel)root.FindName("PaneStack");
        _ring = (ProgressRing)root.FindName("PaneRing");
        _message = (TextBlock)root.FindName("PaneMessage");
        _messageHost = (StackPanel)root.FindName("PaneMessageHost");
        _glyph = (FontIcon)root.FindName("PaneGlyph");
        _scroller.ViewChanged += (_, _) => RequestRender();
        _scroller.SizeChanged += (_, _) => Relayout();
        Content = root;
    }

    /// <summary>Gets the scroller (keyboard focus target).</summary>
    public Control FocusTarget => _scroller;

    /// <summary>Gets the index of the page at the top of the viewport.</summary>
    public int CurrentPage
    {
        get
        {
            var top = _scroller.VerticalOffset;
            var y = Inset;
            for (var i = 0; i < _slots.Count; i++)
            {
                y += _slots[i].Height + Gap;
                if (y > top + 1)
                {
                    return i;
                }
            }

            return Math.Max(0, _slots.Count - 1);
        }
    }

    /// <summary>Sets the caption above the pages.</summary>
    /// <param name="title">The first line (13 px semibold).</param>
    /// <param name="detail">The second line (11 px secondary).</param>
    public void SetCaption(string title, string detail)
    {
        _title.Text = title;
        _detail.Text = detail;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_scroller, $"{title} — {detail}");
    }

    /// <summary>Clears the pages and shows a progress ring.</summary>
    public void ShowBusy()
    {
        ClearPages();
        _messageHost.Visibility = Visibility.Collapsed;
        _ring.IsActive = true;
    }

    /// <summary>Clears the pages and shows a centred message.</summary>
    /// <param name="message">The message.</param>
    public void ShowMessage(string message) => ShowMessage(message, glyph: null);

    /// <summary>Clears the pages and shows a large document-type icon with a message under it (no preview can be drawn).</summary>
    /// <param name="glyph">The glyph (Segoe Fluent Icons), or <see langword="null"/> for the message alone.</param>
    /// <param name="message">The message.</param>
    public void ShowMessage(string message, string? glyph)
    {
        ClearPages();
        _ring.IsActive = false;
        _message.Text = message;
        _glyph.Glyph = glyph ?? string.Empty;
        _glyph.Visibility = glyph is null ? Visibility.Collapsed : Visibility.Visible;
        _messageHost.Visibility = Visibility.Visible;
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_messageHost, message);
    }

    /// <summary>Shows the pages of <paramref name="source"/>, scrolled to <paramref name="startPage"/>.</summary>
    /// <param name="source">The page source.</param>
    /// <param name="startPage">The page to show first.</param>
    public void SetSource(IPagePreviewSource source, int startPage)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (source is PreviewPlaceholderSource placeholder)
        {
            ShowMessage(placeholder.Message, placeholder.Glyph);
            return;
        }

        ClearPages();
        _ring.IsActive = false;
        _messageHost.Visibility = source.PageCount == 0 ? Visibility.Visible : Visibility.Collapsed;
        _glyph.Visibility = Visibility.Collapsed;
        _message.Text = "This version has no pages.";
        _note.Text = source.Note ?? string.Empty;
        _noteHost.Visibility = source.Note is null ? Visibility.Collapsed : Visibility.Visible;
        _source = source;
        _cts = new CancellationTokenSource();
        var template = source.IsPaper
            ? s_paperTemplate ??= (DataTemplate)XamlReader.Load(PaperSlotXaml)
            : s_imageTemplate ??= (DataTemplate)XamlReader.Load(ImageSlotXaml);
        for (var i = 0; i < source.PageCount; i++)
        {
            var border = (Border)template.LoadContent();
            var slot = new Slot(border, (Image)border.Child, source.GetPageSize(i));
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(border, source.IsPaper ? $"Page {i + 1}" : $"Frame {i + 1}");
            _slots.Add(slot);
            _stack.Children.Add(border);
        }

        _pendingScrollPage = Math.Clamp(startPage, 0, Math.Max(0, source.PageCount - 1));
        _laidOutWidth = _laidOutHeight = 0;
        Relayout();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        ClearPages();
    }

    private void ClearPages()
    {
        _cts?.Cancel();
        _cts?.Dispose();
        _cts = null;
        _source = null;
        _noteHost.Visibility = Visibility.Collapsed;
        foreach (var slot in _slots)
        {
            slot.Image.Source = null;
        }

        _slots.Clear();
        _stack.Children.Clear();
    }

    private void Relayout()
    {
        if (_source is null || _slots.Count == 0)
        {
            return;
        }

        var width = Math.Max(0, _scroller.ViewportWidth > 0 ? _scroller.ViewportWidth : _scroller.ActualWidth);
        var height = Math.Max(0, _scroller.ViewportHeight > 0 ? _scroller.ViewportHeight : _scroller.ActualHeight);
        if (width < 1 || height < 1 || (Math.Abs(width - _laidOutWidth) < 0.5 && Math.Abs(height - _laidOutHeight) < 0.5))
        {
            return;
        }

        _laidOutWidth = width;
        _laidOutHeight = height;
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var availableWidth = Math.Max(48, width - (2 * Inset) - 4);
        var availableHeight = Math.Max(48, height - (2 * Inset));
        foreach (var slot in _slots)
        {
            var size = slot.NaturalSize;
            var fit = Math.Min(availableWidth / size.Width, availableHeight / size.Height);
            if (!_source.IsPaper)
            {
                // Images are never enlarged beyond one image pixel per device pixel.
                fit = Math.Min(fit, 1.0 / scale);
                fit = Math.Min(fit, (availableWidth - ImageInset) / size.Width);
            }

            slot.Width = Math.Max(16, Math.Round(size.Width * fit));
            slot.Height = Math.Max(16, Math.Round(size.Height * fit));
            slot.Border.Width = slot.Width;
            slot.Border.Height = slot.Height;
        }

        if (_pendingScrollPage >= 0)
        {
            var target = Inset;
            for (var i = 0; i < _pendingScrollPage && i < _slots.Count; i++)
            {
                target += _slots[i].Height + Gap;
            }

            _pendingScrollPage = -1;
            var offset = Math.Max(0, target - Inset);
            DispatcherQueue.TryEnqueue(() => _scroller.ChangeView(null, offset, null, disableAnimation: true));
        }

        RequestRender();
    }

    private void RequestRender()
    {
        _pumpRequested = true;
        if (!_pumping)
        {
            _ = PumpAsync();
        }
    }

    private async Task PumpAsync()
    {
        _pumping = true;
        try
        {
            while (_pumpRequested)
            {
                _pumpRequested = false;
                if (_source is not { } source || _cts is not { } cts)
                {
                    return;
                }

                var ct = cts.Token;
                var scale = XamlRoot?.RasterizationScale ?? 1.0;
                var top = _scroller.VerticalOffset;
                var viewport = Math.Max(1, _scroller.ViewportHeight);
                var y = Inset;
                for (var i = 0; i < _slots.Count; i++)
                {
                    if (ct.IsCancellationRequested || !ReferenceEquals(source, _source))
                    {
                        return;
                    }

                    var slot = _slots[i];
                    var slotTop = y;
                    var slotBottom = y + slot.Height;
                    y = slotBottom + Gap;
                    var near = slotBottom >= top - viewport && slotTop <= top + (2 * viewport);
                    var far = slotBottom < top - (4 * viewport) || slotTop > top + (5 * viewport);
                    if (far && slot.RenderedWidth > 0)
                    {
                        slot.Image.Source = null;
                        slot.RenderedWidth = 0;
                        continue;
                    }

                    var wanted = (int)Math.Ceiling(slot.Width * scale);
                    if (!near || slot.RenderedWidth >= wanted * 0.9)
                    {
                        continue;
                    }

                    try
                    {
                        var pixels = await source.RenderAsync(i, wanted, ct).ConfigureAwait(true);
                        if (ct.IsCancellationRequested || !ReferenceEquals(source, _source) || i >= _slots.Count || !ReferenceEquals(_slots[i], slot))
                        {
                            return;
                        }

                        slot.Image.Source = FrameBufferConversions.ToWriteableBitmap(pixels);
                        slot.RenderedWidth = wanted;
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        _logger.LogWarning(ex, "Rendering page {Page} of a version preview failed.", i + 1);
                        slot.RenderedWidth = wanted; // Do not retry in a loop; the page stays blank.
                    }

                    // The view may have scrolled while rendering: re-evaluate from the start.
                    _pumpRequested = true;
                    break;
                }
            }
        }
        finally
        {
            _pumping = false;
            if (_pumpRequested && _source is not null)
            {
                // A new source or scroll arrived while an older pass was bailing out.
                _ = PumpAsync();
            }
        }
    }

    private sealed class Slot(Border border, Image image, Core.Geometry.SizeD naturalSize)
    {
        public Border Border { get; } = border;

        public Image Image { get; } = image;

        public Core.Geometry.SizeD NaturalSize { get; } = naturalSize;

        public double Width { get; set; }

        public double Height { get; set; }

        public int RenderedWidth { get; set; }
    }
}
