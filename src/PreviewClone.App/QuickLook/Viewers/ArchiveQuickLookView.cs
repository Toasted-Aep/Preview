using System.Collections.ObjectModel;
using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;
using PreviewClone.QuickLook.Shell;
using Windows.System;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>An archive with its folders and files. Nothing is unpacked.</summary>
internal sealed class ArchiveQuickLookView : QuickLookViewer
{
    private const string RowTemplate = """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation">
          <Grid ColumnSpacing="8" Height="30">
            <Grid.ColumnDefinitions>
              <ColumnDefinition Width="Auto"/><ColumnDefinition Width="Auto"/><ColumnDefinition Width="*"/><ColumnDefinition Width="90"/><ColumnDefinition Width="130"/>
            </Grid.ColumnDefinitions>
            <FontIcon FontFamily="Segoe Fluent Icons" FontSize="10" Width="16"/>
            <FontIcon FontFamily="Segoe Fluent Icons" FontSize="15" Grid.Column="1"/>
            <TextBlock Grid.Column="2" VerticalAlignment="Center" TextTrimming="CharacterEllipsis"/>
            <TextBlock Grid.Column="3" VerticalAlignment="Center" FontSize="12" Opacity="0.65" TextAlignment="Right"/>
            <TextBlock Grid.Column="4" VerticalAlignment="Center" FontSize="12" Opacity="0.65" TextAlignment="Right"/>
          </Grid>
        </DataTemplate>
        """;

    private readonly Grid _root = new() { Padding = new Thickness(20, 6, 12, 0), RowSpacing = 10 };
    private readonly ListView _list = new() { SelectionMode = ListViewSelectionMode.Single, IsItemClickEnabled = true, CanDragItems = false, Padding = new Thickness(0, 0, 0, 12) };
    private readonly ObservableCollection<Row> _rows = [];
    private readonly ArchiveContent _content;
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Initializes a new instance of the <see cref="ArchiveQuickLookView"/> class.</summary>
    /// <param name="path">The archive.</param>
    /// <param name="content">What is in it.</param>
    public ArchiveQuickLookView(string path, ArchiveContent content)
    {
        _content = content;
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition());
        var icon = new Image { Width = 56, Height = 56 };
        var title = new TextBlock { Text = Path.GetFileName(path), FontSize = 16, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
        var packed = new FileInfo(path).Length;
        var details = new TextBlock
        {
            FontSize = 12.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Text = string.Create(CultureInfo.CurrentCulture, $"{content.Files:N0}{(content.IsCut ? "+" : string.Empty)} {(content.Files == 1 ? "file" : "files")}  ·  {Short(content.Size)}, packed {Short(packed)}"),
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2, Children = { title, details.WithBrush("SecondaryTextBrush") } };
        _root.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Children = { icon, text } });
        AutomationProperties.SetName(_list, "Content of the archive");
        _list.ItemTemplate = (DataTemplate)XamlReader.Load(RowTemplate);
        _list.ItemContainerStyle = new Style(typeof(ListViewItem))
        {
            BasedOn = (Style)Application.Current.Resources["DefaultListViewItemStyle"],
            Setters = { new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch), new Setter(FrameworkElement.MinHeightProperty, 30d), new Setter(Control.PaddingProperty, new Thickness(8, 0, 12, 0)) },
        };
        _list.ItemsSource = _rows;
        _list.ContainerContentChanging += OnContainer;
        _list.ItemClick += (_, e) => UiThread.Guard(() => Toggle((Row)e.ClickedItem));
        _list.PreviewKeyDown += OnKey;
        Grid.SetRow(_list, 1);
        _root.Children.Add(_list);
        foreach (var entry in content.Entries)
        {
            _rows.Add(new Row(entry, 0));
        }

        if (content.Entries is [{ IsFolder: true }])
        {
            Toggle(_rows[0]); // one folder with everything in it says nothing by itself
        }

        UiThread.Run(async () =>
        {
            var ct = _stop.Token;
            if (await Task.Run(() => ShellFileInfo.GetPicture(path, 128, iconOnly: true), ct) is { } picture && !ct.IsCancellationRequested)
            {
                icon.Source = InfoCardView.ToBitmap(picture);
            }
        });
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override SizeD NaturalSize => new(720, Math.Clamp(110 + (_rows.Count * 32), 360, 640));

    /// <inheritdoc />
    public override bool WantsArrowKeys => _root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is ListViewItem;

    /// <inheritdoc />
    public override string Detail => $"Archive {_content.Files} files {_content.Size} bytes, rows {string.Join(", ", _rows.Take(12).Select(r => new string('>', r.Depth) + r.Entry.Name))}";

    /// <summary>Opens or closes a folder.</summary>
    /// <param name="name">Its name.</param>
    /// <returns>Whether there is one that is visible.</returns>
    public bool Toggle(string name)
    {
        var row = _rows.FirstOrDefault(r => r.Entry.Name == name);
        if (row is not null)
        {
            Toggle(row);
        }

        return row is not null;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing) => _stop.Cancel();

    private static string Short(long bytes) => InfoCardView.FormatSize(bytes).Split(" (")[0];

    private void Toggle(Row row)
    {
        if (row.Entry.Children.Count == 0)
        {
            return;
        }

        row.IsOpen = !row.IsOpen;
        var index = _rows.IndexOf(row) + 1;
        if (row.IsOpen)
        {
            foreach (var child in row.Entry.Children.Take(5000))
            {
                _rows.Insert(index++, new Row(child, row.Depth + 1));
            }
        }
        else
        {
            while (index < _rows.Count && _rows[index].Depth > row.Depth)
            {
                _rows.RemoveAt(index);
            }
        }

        if (_list.ContainerFromItem(row) is ListViewItem { ContentTemplateRoot: Grid grid } container)
        {
            Fill(container, grid, row);
        }
    }

    private void OnContainer(ListViewBase sender, ContainerContentChangingEventArgs e)
    {
        if (!e.InRecycleQueue && e.Item is Row row && e.ItemContainer.ContentTemplateRoot is Grid grid)
        {
            Fill(e.ItemContainer, grid, row);
        }

        e.Handled = true;
    }

    private static void Fill(ContentControl container, Grid grid, Row row)
    {
        var entry = row.Entry;
        grid.Padding = new Thickness(row.Depth * 20, 0, 0, 0);
        ((FontIcon)grid.Children[0]).Glyph = entry.Children.Count == 0 ? string.Empty : row.IsOpen ? "\uE70D" : "\uE76C";
        ((FontIcon)grid.Children[1]).Glyph = entry.IsFolder ? "\uE8B7" : entry.IsEncrypted ? "\uE72E" : "\uE8A5";
        ((TextBlock)grid.Children[2]).Text = entry.Name;
        ((TextBlock)grid.Children[3]).Text = entry.IsFolder ? string.Create(CultureInfo.CurrentCulture, $"{entry.Children.Count:N0} {(entry.Children.Count == 1 ? "item" : "items")}") : Short(entry.Size);
        ((TextBlock)grid.Children[4]).Text = entry.Modified?.LocalDateTime.ToString("g", CultureInfo.CurrentCulture) ?? string.Empty;
        AutomationProperties.SetName(container, entry.Name + (entry.IsFolder ? row.IsOpen ? ", folder, open" : ", folder" : string.Empty));
        AutomationProperties.SetLevel(container, row.Depth + 1);
    }

    private void OnKey(object sender, KeyRoutedEventArgs e)
    {
        // As in every tree: right opens a folder, left closes it.
        if (_list.SelectedItem is Row row && row.Entry.Children.Count > 0 && ((e.Key == VirtualKey.Right && !row.IsOpen) || (e.Key == VirtualKey.Left && row.IsOpen)))
        {
            Toggle(row);
            e.Handled = true;
        }
    }

    /// <summary>An entry that is visible.</summary>
    private sealed class Row(ArchiveEntry entry, int depth)
    {
        public ArchiveEntry Entry { get; } = entry;

        public int Depth { get; } = depth;

        public bool IsOpen { get; set; }
    }
}
