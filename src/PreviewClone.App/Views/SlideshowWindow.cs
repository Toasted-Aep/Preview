using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Hosting;
using PreviewClone.App.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using Windows.System;

namespace PreviewClone.App.Views;

/// <summary>Full-screen slideshow (F5): one slide per PDF page / image, arrow-key navigation, Esc to exit.</summary>
internal sealed partial class SlideshowWindow : Window
{
    private readonly EngineServices _engines;
    private readonly List<(PreviewDocument Document, int Page)> _slides = [];
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _caption = new() { Foreground = new SolidColorBrush(Microsoft.UI.Colors.Gray), FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, 0, 16) };
    private readonly Grid _root = new() { Background = new SolidColorBrush(Microsoft.UI.Colors.Black) };
    private CancellationTokenSource? _cts;
    private int _index;

    /// <summary>Initializes a new instance of the <see cref="SlideshowWindow"/> class.</summary>
    /// <param name="engines">The engine services.</param>
    /// <param name="documents">The documents to show.</param>
    /// <param name="startDocument">The index of the starting document.</param>
    /// <param name="startPage">The starting page of the starting document.</param>
    public SlideshowWindow(EngineServices engines, IReadOnlyList<PreviewDocument> documents, int startDocument, int startPage)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        ArgumentNullException.ThrowIfNull(documents);
        for (var d = 0; d < documents.Count; d++)
        {
            var doc = documents[d];
            var pages = doc.Payload is PdfDocState pdf ? pdf.PageCount : 1;
            for (var p = 0; p < pages; p++)
            {
                if (d == startDocument && p == startPage)
                {
                    _index = _slides.Count;
                }

                _slides.Add((doc, p));
            }
        }

        Title = "Slideshow";
        _root.Children.Add(_image);
        _root.Children.Add(_caption);
        _root.IsTabStop = true;
        _root.KeyDown += OnKeyDown;
        _root.PointerReleased += (_, _) => Step(1);
        _root.Loaded += (_, _) =>
        {
            _root.Focus(FocusState.Programmatic);
            _ = ShowAsync();
        };
        _root.SizeChanged += (_, _) => _ = ShowAsync();
        Content = _root;
        App.Current.Services.GetRequiredService<Services.AppearanceService>().Attach(this, _root);
        AppWindow.SetPresenter(AppWindowPresenterKind.FullScreen);
        Closed += (_, _) => _cts?.Cancel();
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Right or VirtualKey.Down or VirtualKey.Space or VirtualKey.PageDown or VirtualKey.Enter:
                Step(1);
                break;
            case VirtualKey.Left or VirtualKey.Up or VirtualKey.PageUp or VirtualKey.Back:
                Step(-1);
                break;
            case VirtualKey.Home:
                _index = 0;
                _ = ShowAsync();
                break;
            case VirtualKey.End:
                _index = Math.Max(0, _slides.Count - 1);
                _ = ShowAsync();
                break;
            case VirtualKey.Escape:
                Close();
                break;
            default:
                return;
        }

        e.Handled = true;
    }

    private void Step(int delta)
    {
        var next = Math.Clamp(_index + delta, 0, Math.Max(0, _slides.Count - 1));
        if (next != _index)
        {
            _index = next;
            _ = ShowAsync();
        }
    }

    private async Task ShowAsync()
    {
        if (_slides.Count == 0 || _root.ActualWidth <= 0)
        {
            return;
        }

        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        var (doc, page) = _slides[_index];
        var scale = _root.XamlRoot?.RasterizationScale ?? 1.0;
        var maxW = _root.ActualWidth * scale;
        var maxH = _root.ActualHeight * scale;
        _caption.Text = $"{_index + 1} / {_slides.Count}";
        try
        {
            ImageFrameBuffer? buffer = null;
            if (doc.Payload is PdfDocState pdf && page < pdf.PageCount && _engines.GetPdfHandle(doc) is { } handle)
            {
                var size = pdf.GetEffectiveGeometry(pdf.PageOrder[page]).DisplaySizePoints;
                var ppp = Math.Min(maxW / Math.Max(1, size.Width), maxH / Math.Max(1, size.Height));
                buffer = await handle.RenderAsync(new PdfRenderRequest(page, ppp, null, PdfRenderRequest.DefaultDisplayFlags, PdfRenderPurpose.Display), ct);
            }
            else if (doc.Payload is ImageDocState { Frames.Count: > 0 } image)
            {
                var frame = image.Frames[Math.Clamp(doc.ViewState.ActiveIndex, 0, image.Frames.Count - 1)];
                var side = (int)Math.Max(maxW, maxH);
                buffer = Math.Max(frame.Width, frame.Height) > side ? await Task.Run(() => FrameBufferConversions.CreateThumbnail(frame, side), ct) : frame;
            }

            if (buffer is not null && !ct.IsCancellationRequested)
            {
                _image.Source = FrameBufferConversions.ToWriteableBitmap(buffer);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _caption.Text = $"{_index + 1} / {_slides.Count} — {ex.Message}";
        }
    }
}
