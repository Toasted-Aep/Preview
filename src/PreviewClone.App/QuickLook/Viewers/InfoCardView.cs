using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;
using PreviewClone.QuickLook.Shell;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// Folders and files nobody can show: the icon at the left; name, kind, size and date at the right. The size of a folder is counted
/// while the card is visible, and no longer.
/// </summary>
internal sealed class InfoCardView : QuickLookViewer
{
    private const int IconSize = 256;
    private readonly Grid _root = new() { Padding = new Thickness(36, 12, 40, 36), ColumnSpacing = 32 };
    private readonly Image _icon = new() { Width = 192, Height = 192, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _size = Line(13);
    private readonly CancellationTokenSource _stop = new();

    /// <summary>Initializes a new instance of the <see cref="InfoCardView"/> class.</summary>
    /// <param name="path">The file or folder.</param>
    /// <param name="note">A line that says why there is no preview, or <see langword="null"/>.</param>
    public InfoCardView(string path, string? note = null)
    {
        var isFolder = Directory.Exists(path);
        FileSystemInfo info = isFolder ? new DirectoryInfo(path) : new FileInfo(path);
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _root.ColumnDefinitions.Add(new ColumnDefinition());
        _root.Children.Add(_icon);
        var name = Line(22);
        name.Text = info.Name.Length > 0 ? info.Name : path;
        name.FontWeight = FontWeights.SemiBold;
        name.TextWrapping = TextWrapping.Wrap;
        name.MaxLines = 4;
        var kind = Line(13);
        kind.Text = info.Exists ? ShellFileInfo.GetKind(path) : "This file no longer exists.";
        kind.WithBrush("SecondaryTextBrush");
        _size.Text = !info.Exists ? string.Empty : info is FileInfo file ? FormatSize(file.Length) : "Counting…";
        var date = Line(13);
        date.Text = info.Exists ? string.Create(CultureInfo.CurrentCulture, $"Last modified {info.LastWriteTime:f}") : string.Empty;
        date.WithBrush("SecondaryTextBrush");
        var text = new StackPanel { Spacing = 6, VerticalAlignment = VerticalAlignment.Center, Children = { name, kind, _size, date } };
        if (note is not null)
        {
            var line = Line(13);
            line.Text = note;
            line.TextWrapping = TextWrapping.Wrap;
            line.Margin = new Thickness(0, 10, 0, 0);
            text.Children.Add(line.WithBrush("SecondaryTextBrush"));
        }

        Grid.SetColumn(text, 1);
        _root.Children.Add(text);
        UiThread.Run(() => LoadIconAsync(path));
        if (isFolder)
        {
            UiThread.Run(() => CountAsync(path));
        }
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override SizeD NaturalSize => new(640, 280);

    /// <inheritdoc />
    public override string Detail => "Info " + _size.Text;

    /// <summary>Formats a size: "1.2 MB (1,234,567 bytes)".</summary>
    /// <param name="bytes">The size.</param>
    /// <returns>The text.</returns>
    public static string FormatSize(long bytes)
    {
        if (bytes < 1024)
        {
            return bytes == 1 ? "1 byte" : string.Create(CultureInfo.CurrentCulture, $"{bytes} bytes");
        }

        string[] units = ["KB", "MB", "GB", "TB", "PB"];
        double value = bytes;
        var unit = -1;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.CurrentCulture, $"{value.ToString(value < 10 ? "0.##" : value < 100 ? "0.#" : "0", CultureInfo.CurrentCulture)} {units[unit]} ({bytes:N0} bytes)");
    }

    /// <summary>Turns a picture of Windows into one for the screen.</summary>
    /// <param name="picture">The picture.</param>
    /// <returns>The bitmap.</returns>
    public static WriteableBitmap ToBitmap(ShellPicture picture)
    {
        ArgumentNullException.ThrowIfNull(picture);
        var bitmap = new WriteableBitmap(picture.Width, picture.Height);
        using (var stream = bitmap.PixelBuffer.AsStream())
        {
            stream.Write(picture.Pixels);
        }

        bitmap.Invalidate();
        return bitmap;
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing) => _stop.Cancel();

    private static TextBlock Line(double size) => new() { FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, IsTextSelectionEnabled = false };

    private async Task LoadIconAsync(string path)
    {
        var ct = _stop.Token;
        if (await Task.Run(() => ShellFileInfo.GetPicture(path, IconSize, iconOnly: true), ct) is { } picture && !ct.IsCancellationRequested)
        {
            _icon.Source = ToBitmap(picture);
        }
    }

    private async Task CountAsync(string path)
    {
        var size = await FolderScanner.ScanAsync(path, new Progress<FolderSize>(Show), _stop.Token);
        Show(size);

        void Show(FolderSize value)
        {
            if (!_stop.IsCancellationRequested)
            {
                var items = value.Files + value.Folders;
                _size.Text = string.Create(CultureInfo.CurrentCulture, $"{FormatSize(value.Bytes)}, {items:N0} {(items == 1 ? "item" : "items")}{(value.IsComplete ? value.Skipped > 0 ? $", {value.Skipped:N0} folders could not be read" : string.Empty : "…")}");
                OnChanged();
            }
        }
    }
}
