using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Workbooks and tables, with the tabs of the sheets at the bottom.</summary>
internal sealed class SheetViewer : QuickLookViewer
{
    private const double TabHeight = 40;
    private readonly Workbook _workbook;
    private readonly Grid _root = new();
    private readonly Dictionary<int, SheetView> _views = [];
    private readonly List<ToggleButton> _tabs = [];
    private readonly TextBlock _note = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(16, 6, 16, 6) }.WithBrush("SecondaryTextBrush");
    private readonly CancellationTokenSource _stop = new();
    private int _index;
    private Sheet _sheet;

    private SheetViewer(Workbook workbook, Sheet first)
    {
        _workbook = workbook;
        _sheet = first;
        _root.RowDefinitions.Add(new RowDefinition());
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(_note, 1);
        _root.Children.Add(_note);
        if (workbook.SheetNames.Count > 1)
        {
            var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Padding = new Thickness(10, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            for (var i = 0; i < workbook.SheetNames.Count; i++)
            {
                var index = i;
                var tab = new ToggleButton { Style = (Style)Application.Current.Resources["CapsuleToggleButtonStyle"], Width = double.NaN, Height = 28, Content = new TextBlock { Text = workbook.SheetNames[i], FontSize = 12, Margin = new Thickness(14, 0, 14, 0) } };
                AutomationProperties.SetName(tab, workbook.SheetNames[i]);
                tab.Click += (_, _) => UiThread.Run(() => ShowAsync(index));
                _tabs.Add(tab);
                tabs.Children.Add(tab);
            }

            var bar = new ScrollViewer { Content = tabs, Height = TabHeight, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, HorizontalScrollMode = ScrollMode.Auto, VerticalScrollMode = ScrollMode.Disabled, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled };
            Grid.SetRow(bar, 2);
            _root.Children.Add(bar);
        }

        Show(0, first);
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override SizeD NaturalSize => new(Math.Clamp(_views[_index].ContentWidth + 20, 640, 1100), Math.Clamp(_views[_index].ContentHeight + (_tabs.Count > 0 ? TabHeight : 0) + 20, 320, 720));

    /// <inheritdoc />
    public override string Detail => $"Sheet {_workbook.SheetNames[_index]} of {_workbook.SheetNames.Count}: {_sheet.RowCount} x {_sheet.ColumnCount}{(_note.Text.Length > 0 ? ", " + _note.Text : string.Empty)}";

    /// <summary>Opens a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer.</returns>
    public static async Task<SheetViewer> OpenAsync(string path, CancellationToken ct)
    {
        var workbook = await Workbook.OpenAsync(path, ct);
        try
        {
            return workbook.SheetNames.Count == 0 ? throw new InvalidDataException("The workbook has no visible sheet.") : new SheetViewer(workbook, await workbook.ReadSheetAsync(0, ct));
        }
        catch
        {
            workbook.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override void ZoomIn() => _views[_index].Zoom(1.15);

    /// <inheritdoc />
    public override void ZoomOut() => _views[_index].Zoom(1 / 1.15);

    /// <inheritdoc />
    public override void ZoomToFit() => _views[_index].Zoom(0);

    /// <inheritdoc />
    public override bool Copy() => _views[_index].CopySelection();

    /// <summary>Selects everything and returns it, for automated checks.</summary>
    /// <returns>The text.</returns>
    public string SelectAllText()
    {
        _views[_index].SelectAll();
        return _views[_index].GetSelectedText();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _stop.Cancel();
        foreach (var view in _views.Values)
        {
            view.Dispose();
        }

        _ = Task.Run(_workbook.Dispose); // it can still be reading a sheet
    }

    private async Task ShowAsync(int index)
    {
        for (var i = 0; i < _tabs.Count; i++)
        {
            _tabs[i].IsChecked = i == index;
        }

        try
        {
            Show(index, await _workbook.ReadSheetAsync(index, _stop.Token));
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !_stop.IsCancellationRequested)
        {
            // The sheet that is still visible keeps its tab.
            for (var i = 0; i < _tabs.Count; i++)
            {
                _tabs[i].IsChecked = i == _index;
            }

            Note($"“{_workbook.SheetNames[index]}” cannot be shown: {(ex is OutOfMemoryException ? "The sheet is too large." : ex.Message)}");
        }
    }

    private void Note(string text)
    {
        _note.Text = text;
        _note.Visibility = Ui.Visible(text.Length > 0);
    }

    private void Show(int index, Sheet sheet)
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }

        if (!_views.TryGetValue(index, out var view))
        {
            _views.Add(index, view = new SheetView(sheet));
            _root.Children.Add(view);
        }

        foreach (var (key, other) in _views)
        {
            other.Visibility = Ui.Visible(key == index);
        }

        (_index, _sheet) = (index, sheet);
        Note(sheet.IsCut ? "This table is longer than the preview." : string.Empty);
        for (var i = 0; i < _tabs.Count; i++)
        {
            _tabs[i].IsChecked = i == index;
        }

        OnChanged();
    }
}
