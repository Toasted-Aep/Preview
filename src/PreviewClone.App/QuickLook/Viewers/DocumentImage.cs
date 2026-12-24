using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PreviewClone.App.Helpers;
using PreviewClone.QuickLook.Content;
using Windows.Graphics.Imaging;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// A picture inside a document. Only the ones near the visible part are kept in memory, and not larger than they are shown: a report
/// with a hundred photos would otherwise need gigabytes.
/// </summary>
internal sealed class DocumentImage
{
    private const double Near = 2500;
    private const double Far = 6000;
    private const long MostPixels = 400_000_000;
    private readonly Image _element = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Left };
    private readonly FlowImage _image;
    private readonly double _width;
    private bool _isWanted;
    private bool _isRefused;

    private DocumentImage(FlowImage image, double width)
    {
        _image = image;
        _width = width;
        AutomationProperties.SetName(_element, image.Description);
        if (image.Width > 0)
        {
            var factor = Math.Min(1, width / image.Width);
            _element.Width = image.Width * factor;
            if (image.Height > 0)
            {
                _element.Height = image.Height * factor;
                _element.Stretch = Stretch.Fill;
            }
        }
        else
        {
            _element.MaxWidth = width;
        }

        _element.EffectiveViewportChanged += OnViewportChanged;
    }

    /// <summary>Makes a picture. It loads by itself; a file that cannot be read leaves its place empty.</summary>
    /// <param name="image">The picture.</param>
    /// <param name="width">The widest it can be.</param>
    /// <returns>The element.</returns>
    public static FrameworkElement Create(FlowImage image, double width) => new DocumentImage(image, width)._element;

    private void OnViewportChanged(FrameworkElement sender, EffectiveViewportChangedEventArgs args)
    {
        var distance = Math.Max(args.BringIntoViewDistanceX, args.BringIntoViewDistanceY);
        if (!_isWanted && distance < Near && !_isRefused)
        {
            _isWanted = true;
            UiThread.Run(LoadAsync);
        }
        else if (_isWanted && distance > Far && _element.Source is not null)
        {
            _isWanted = false;
            _element.Height = _element.ActualHeight; // what follows stays where it is
            _element.Source = null;
        }
    }

    private async Task LoadAsync()
    {
        try
        {
            var source = await DecodeAsync();
            if (_isWanted)
            {
                _element.Source = source;
            }
        }
        catch (Exception)
        {
            // Old drawing formats (WMF, EMF) have no decoder, and a picture can ask for more memory than there is.
            _isRefused = true;
        }
    }

    private async Task<ImageSource?> DecodeAsync()
    {
        var data = _image.Data ?? await File.ReadAllBytesAsync(_image.Path!);
        using var stream = new MemoryStream(data).AsRandomAccessStream();
        if (Path.GetExtension(_image.Path)?.Equals(".svg", StringComparison.OrdinalIgnoreCase) == true)
        {
            var drawing = new SvgImageSource();
            await drawing.SetSourceAsync(stream);
            return drawing;
        }

        var decoder = await BitmapDecoder.CreateAsync(stream);
        if ((long)decoder.PixelWidth * decoder.PixelHeight > MostPixels)
        {
            _isRefused = true;
            return null;
        }

        // Without a size of its own a picture shows one pixel of the file per DIP.
        if (_image.Width <= 0)
        {
            _element.Width = Math.Min(_width, decoder.OrientedPixelWidth);
        }

        // Twice the size keeps it sharp on every screen and in a document that is enlarged a little.
        var bitmap = new BitmapImage();
        var largest = (int)Math.Clamp(Math.Ceiling(_element.Width * 2), 1, 8192);
        if (decoder.OrientedPixelWidth > largest)
        {
            bitmap.DecodePixelWidth = largest;
        }

        stream.Seek(0);
        await bitmap.SetSourceAsync(stream);
        return bitmap;
    }
}
