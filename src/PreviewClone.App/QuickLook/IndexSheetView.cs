using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.QuickLook.Viewers;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Shell;

namespace PreviewClone.App.QuickLook;

/// <summary>
/// All selected files as thumbnails. The grid makes only the rows that are visible, and each of them loads its thumbnail when it
/// comes into view.
/// </summary>
internal sealed partial class IndexSheetView : Grid
{
    // The largest size icons have. Windows enlarges them badly beyond it.
    private const int ThumbnailPixels = 256;
    private readonly GridView _grid = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, Padding = new Thickness(24, 12, 24, 24), HorizontalAlignment = HorizontalAlignment.Stretch };
    private CancellationTokenSource? _loading;

    /// <summary>Initializes a new instance of the <see cref="IndexSheetView"/> class.</summary>
    public IndexSheetView()
    {
        AutomationProperties.SetName(_grid, "Index Sheet");
        _grid.ItemClick += (_, e) => Chosen?.Invoke(this, _grid.Items.IndexOf(e.ClickedItem));
        _grid.ContainerContentChanging += OnContainerContentChanging;
        Children.Add(_grid);
        Visibility = Visibility.Collapsed;
    }

    /// <summary>Raised with the position of the file that was chosen.</summary>
    public event EventHandler<int>? Chosen;

    /// <summary>Returns the size of a window with room for the files, as near to a square as they allow.</summary>
    /// <param name="count">The number of files.</param>
    /// <returns>The size without the title bar.</returns>
    public static SizeD GetNaturalSize(int count)
    {
        const double Column = 196, Row = 206;
        var columns = Math.Clamp((int)Math.Ceiling(Math.Sqrt(count * 1.5)), 3, 6);
        var rows = Math.Max(1, (count + columns - 1) / columns);
        return new SizeD((columns * Column) + 64, (rows * Row) + 40);
    }

    /// <summary>Gets the position of the highlighted file.</summary>
    public int SelectedIndex => Math.Max(0, _grid.SelectedIndex);

    /// <summary>Shows the files.</summary>
    /// <param name="selection">The files; the current one is highlighted.</param>
    public void Open(QuickLookSelection selection)
    {
        ArgumentNullException.ThrowIfNull(selection);
        _loading?.Cancel();
        _loading = new CancellationTokenSource();
        _grid.ItemsSource = selection.Items.Select(p => new IndexSheetItem(p)).ToList();
        _grid.SelectedIndex = selection.Index;
        Visibility = Visibility.Visible;
        _grid.UpdateLayout();
        _grid.ScrollIntoView(_grid.SelectedItem);
    }

    /// <summary>Hides the sheet and frees its thumbnails.</summary>
    public void Close()
    {
        _loading?.Cancel();
        Visibility = Visibility.Collapsed;
        _grid.ItemsSource = null;
    }

    /// <summary>Gives the keyboard to the highlighted file.</summary>
    public void FocusSelected()
    {
        if (_grid.ContainerFromIndex(SelectedIndex) is GridViewItem item)
        {
            item.Focus(FocusState.Keyboard);
        }
        else
        {
            _grid.Focus(FocusState.Programmatic);
        }
    }

    private void OnContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue || args.Item is not IndexSheetItem item)
        {
            return;
        }

        // Without a template of its own the container shows this element for the item.
        args.ItemContainer.ContentTemplate = null;
        args.ItemContainer.Content = item.Element;
        AutomationProperties.SetName(args.ItemContainer, item.Name);
        args.ItemContainer.Margin = new Thickness(6);
        args.Handled = true;
        if (_loading is { } loading)
        {
            UiThread.Run(() => item.LoadAsync(loading.Token));
        }
    }

    /// <summary>One file of the sheet.</summary>
    private sealed class IndexSheetItem(string path)
    {
        private Image? _image;
        private FrameworkElement? _element;
        private bool _isLoaded;

        public string Name { get; } = Path.GetFileName(Path.TrimEndingDirectorySeparator(path)) is { Length: > 0 } name ? name : path;

        public FrameworkElement Element => _element ??= Create();

        public async Task LoadAsync(CancellationToken ct)
        {
            if (_isLoaded)
            {
                return;
            }

            _isLoaded = true;
            foreach (var iconOnly in (bool[])[true, false]) // some programs take seconds for a thumbnail
            {
                if (await Task.Run(() => ct.IsCancellationRequested ? null : ShellFileInfo.GetPicture(path, ThumbnailPixels, iconOnly), ct) is { } picture && !ct.IsCancellationRequested)
                {
                    _image!.Source = InfoCardView.ToBitmap(picture);
                }
            }
        }

        private StackPanel Create()
        {
            _image = new Image { Stretch = Stretch.Uniform, Width = 168, Height = 132 };
            return new StackPanel
            {
                Width = 180,
                Padding = new Thickness(6, 8, 6, 8),
                Spacing = 8,
                Children =
                {
                    _image,
                    new TextBlock { Text = Name, FontSize = 12, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.Wrap, MaxLines = 2, Height = 34 },
                },
            };
        }
    }
}
