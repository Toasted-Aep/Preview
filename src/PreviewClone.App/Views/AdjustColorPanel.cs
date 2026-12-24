using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Imaging;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using Windows.Foundation;
using XamlCanvas = Microsoft.UI.Xaml.Controls.Canvas;

namespace PreviewClone.App.Views;

/// <summary>
/// The floating, non-modal Adjust Color panel (Tools › Adjust Color…, Ctrl+Alt+C; M2-DESIGN §5): a live histogram with
/// Black / Midtone / White level handles, Auto Levels, a gray-point eyedropper and the Exposure … Sharpness sliders.
/// Previews run in the canvas tile shader (<see cref="ImageDocState.Adjustments"/> is updated live); every drag commits
/// one undoable <see cref="PropertyChangeCommand{T}"/>. The panel follows the active image and is disabled for PDFs.
/// </summary>
internal sealed partial class AdjustColorPanel : Grid
{
    private const double HistogramWidth = 248;
    private const double HistogramHeight = 92;
    private const int HistogramSampleSide = 384;
    private static readonly TimeSpan HistogramDebounce = TimeSpan.FromMilliseconds(120);

    private readonly EngineServices _engines;
    private readonly ILogger _logger;
    private readonly Func<CanvasHost?> _canvas;
    private readonly TranslateTransform _drag = new();
    private readonly StackPanel _body = new() { Spacing = 6 };
    private readonly TextBlock _disabledNote = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 0, 4) };
    private readonly XamlCanvas _histogram = new() { Width = HistogramWidth, Height = HistogramHeight };
    private readonly XamlCanvas _levelTrack = new() { Width = HistogramWidth, Height = 14 };
    private readonly Polygon _black = LevelThumb();
    private readonly Polygon _mid = LevelThumb();
    private readonly Polygon _white = LevelThumb();
    private readonly TextBlock _hdrNote = new() { FontSize = 11, Visibility = Visibility.Collapsed };
    private readonly ToggleButton _eyedropper = new() { Content = "Gray Point", MinWidth = 96 };
    private readonly Dictionary<string, (Slider Slider, TextBlock Value)> _sliders = [];
    private readonly DispatcherQueueTimer _histogramTimer;
    private PreviewDocument? _document;
    private ImageDocState? _image;
    private GpuAdjustmentStack? _dragStart;
    private bool _syncing;
    private int _histogramGeneration;
    private (ImageFrameBuffer Frame, ImageFrameBuffer Small, ImageHistogram? Source)? _sample;

    /// <summary>Initializes a new instance of the <see cref="AdjustColorPanel"/> class.</summary>
    /// <param name="engines">The engine services (Adjust Color processor).</param>
    /// <param name="canvas">Returns the window's canvas (eyedropper).</param>
    /// <param name="logger">The logger.</param>
    public AdjustColorPanel(EngineServices engines, Func<CanvasHost?> canvas, ILogger logger)
    {
        _engines = engines ?? throw new ArgumentNullException(nameof(engines));
        _canvas = canvas ?? throw new ArgumentNullException(nameof(canvas));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _histogramTimer = UiThread.CreateTimer(this, HistogramDebounce, isRepeating: false, static panel => _ = panel.UpdateHistogramAsync());

        Width = 280;
        HorizontalAlignment = HorizontalAlignment.Right;
        VerticalAlignment = VerticalAlignment.Top;
        RenderTransform = _drag;
        CornerRadius = new CornerRadius(10);
        BorderThickness = new Thickness(1);
        Padding = new Thickness(14, 8, 14, 14);
        this.FollowTheme(() =>
        {
            Background = ThemeResources.Brush(this, "AcrylicInAppFillColorDefaultBrush") ?? ThemeResources.Brush(this, "SolidBackgroundFillColorBaseBrush");
            BorderBrush = ThemeResources.Brush(this, "CapsuleSolidStrokeBrush") ?? ThemeResources.Brush(this, "CardStrokeColorDefaultBrush");
        });
        Shadow = new ThemeShadow();
        Translation = new System.Numerics.Vector3(0, 0, 32);
        AutomationPropertiesName("Adjust Color");

        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Children.Add(BuildHeader());
        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(_disabledNote);
        content.Children.Add(_body);
        SetRow(content, 1);
        Children.Add(content);
        BuildBody();
        SetDocument(null);
    }

    /// <summary>Raised when the user closes the panel.</summary>
    public event EventHandler? CloseRequested;

    /// <summary>Follows the active document (only images can be adjusted).</summary>
    /// <param name="document">The document, or <see langword="null"/>.</param>
    public void SetDocument(PreviewDocument? document)
    {
        // A drag that is still going on belongs to the picture it started on: what it shows is recorded there, not on the next one.
        if (_document is { IsDisposed: false })
        {
            EndDrag();
        }

        _dragStart = null;
        if (_image is not null)
        {
            _image.PropertyChanged -= OnImageChanged;
            _image.Frames.CollectionChanged -= OnFramesChanged;
        }

        if (_document is not null)
        {
            _document.ViewState.PropertyChanged -= OnViewStateChanged;
        }

        CancelEyedropper();
        _document = document;
        _image = document?.Payload as ImageDocState;
        _sample = null;
        if (_image is not null)
        {
            _image.PropertyChanged += OnImageChanged;
            _image.Frames.CollectionChanged += OnFramesChanged;
            document!.ViewState.PropertyChanged += OnViewStateChanged;
        }

        var enabled = _image is not null && document is { IsReadOnly: false } && _engines.ImageAdjustmentProcessor is not null;
        _body.Opacity = enabled ? 1 : 0.4;
        _body.IsHitTestVisible = enabled;
        _disabledNote.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
        _disabledNote.Text = _engines.ImageAdjustmentProcessor is null
            ? "The Adjust Color processor is not installed in this build."
            : document is null ? "Open an image to adjust its colours."
            : document.Kind == DocumentKind.Pdf ? "Adjust Color works with images. PDF documents can’t be adjusted."
            : "This image is read-only.";
        SyncFromState();
        ScheduleHistogram();
    }

    /// <summary>Stops the eyedropper and detaches from the document (panel closing).</summary>
    public void Detach() => SetDocument(null);

    private static Polygon LevelThumb() => new()
    {
        Points = [new Point(0, 0), new Point(6, 11), new Point(-6, 11)],
        StrokeThickness = 1,
    };

    private void AutomationPropertiesName(string name) => Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(this, name);

    private GpuAdjustmentStack Current => _image?.Adjustments ?? GpuAdjustmentStack.Identity;

    private UIElement BuildHeader()
    {
        var header = new Grid { Height = 32, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent), ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.TranslateY };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.Children.Add(new TextBlock { Text = "Adjust Color", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, VerticalAlignment = VerticalAlignment.Center });
        var close = new Button
        {
            Content = new FontIcon { Glyph = "", FontSize = 10 },
            Width = 28,
            Height = 28,
            Padding = new Thickness(0),
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
            BorderThickness = new Thickness(0),
        };
        ToolTipService.SetToolTip(close, "Close (Ctrl+Alt+C)");
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, "Close Adjust Color");
        close.Click += (_, _) => CloseRequested?.Invoke(this, EventArgs.Empty);
        Grid.SetColumn(close, 1);
        header.Children.Add(close);

        // Drag the panel by its title row.
        header.ManipulationDelta += (_, e) =>
        {
            _drag.X += e.Delta.Translation.X;
            _drag.Y += e.Delta.Translation.Y;
        };
        return header;
    }

    private void BuildBody()
    {
        var histogramFrame = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0x26, 0, 0, 0)),
            Child = _histogram,
            Width = HistogramWidth,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        _body.Children.Add(histogramFrame);

        _black.Fill = new SolidColorBrush(Microsoft.UI.Colors.Black);
        _black.Stroke = new SolidColorBrush(Microsoft.UI.Colors.White);
        _mid.Fill = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(255, 0x80, 0x80, 0x80));
        _mid.Stroke = new SolidColorBrush(Microsoft.UI.Colors.White);
        _white.Fill = new SolidColorBrush(Microsoft.UI.Colors.White);
        _white.Stroke = new SolidColorBrush(Microsoft.UI.Colors.Black);
        foreach (var (thumb, name) in new[] { (_black, "Black level"), (_mid, "Midtone level"), (_white, "White level") })
        {
            ToolTipService.SetToolTip(thumb, name);
            thumb.PointerPressed += OnLevelPressed;
            thumb.PointerMoved += OnLevelMoved;
            thumb.PointerReleased += OnLevelReleased;
            thumb.PointerCaptureLost += OnLevelReleased;
            _levelTrack.Children.Add(thumb);
        }

        _levelTrack.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        _body.Children.Add(_levelTrack);
        _body.Children.Add(_hdrNote);

        var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 2, 0, 4) };
        var auto = new Button { Content = "Auto Levels", MinWidth = 96 };
        auto.Click += (_, _) => UiThread.Guard(() => _ = AutoLevelsAsync());
        ToolTipService.SetToolTip(_eyedropper, "Click a neutral gray in the image to correct the white balance");
        _eyedropper.Click += (_, _) => UiThread.Guard(ToggleEyedropper);
        tools.Children.Add(auto);
        tools.Children.Add(_eyedropper);
        _body.Children.Add(tools);

        AddSlider("Exposure", -4, 4, 0.05, (s, v) => s with { Exposure = v }, "+0.00;-0.00;0.00");
        AddSlider("Contrast", -1, 1, 0.01, (s, v) => s with { Contrast = v });
        AddSlider("Highlights", -1, 1, 0.01, (s, v) => s with { Highlights = v });
        AddSlider("Shadows", -1, 1, 0.01, (s, v) => s with { Shadows = v });
        AddSlider("Saturation", -1, 1, 0.01, (s, v) => s with { Saturation = v });
        AddSlider("Temperature", -1, 1, 0.01, (s, v) => s with { Temperature = v });
        AddSlider("Tint", -1, 1, 0.01, (s, v) => s with { Tint = v });
        AddSlider("Sepia", 0, 1, 0.01, (s, v) => s with { Sepia = v });
        AddSlider("Sharpness", 0, 1, 0.01, (s, v) => s with { Sharpness = v });

        var reset = new Button { Content = "Reset All", HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        reset.Click += (_, _) => UiThread.Guard(() => Commit(Current, GpuAdjustmentStack.Identity, mergeKey: null));
        _body.Children.Add(reset);
    }

    private void AddSlider(string name, double min, double max, double step, Func<GpuAdjustmentStack, float, GpuAdjustmentStack> set, string format = "+0.00;-0.00;0.00")
    {
        var row = new Grid { ColumnSpacing = 8 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(84) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
        var label = new TextBlock { Text = name, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        var slider = new Slider { Minimum = min, Maximum = max, StepFrequency = step, SmallChange = step, LargeChange = step * 10, Value = 0, VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(slider, name);
        var value = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right }.WithBrush("SecondaryTextBrush");
        Grid.SetColumn(slider, 1);
        Grid.SetColumn(value, 2);
        row.Children.Add(label);
        row.Children.Add(slider);
        row.Children.Add(value);
        _body.Children.Add(row);
        _sliders[name] = (slider, value);

        // A pointer drag previews live and commits one merged command on release; keyboard steps merge by slider.
        slider.AddHandler(PointerPressedEvent, new PointerEventHandler((_, _) => _dragStart ??= Current), true);
        slider.AddHandler(PointerReleasedEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        slider.AddHandler(PointerCaptureLostEvent, new PointerEventHandler((_, _) => EndDrag()), true);
        slider.DoubleTapped += (_, _) => UiThread.Guard(() => Commit(Current, set(Current, 0), mergeKey: null));
        slider.ValueChanged += (_, e) => UiThread.Guard(() =>
        {
            value.Text = e.NewValue.ToString(format, System.Globalization.CultureInfo.CurrentCulture);
            if (_syncing || _image is null)
            {
                return;
            }

            var next = set(Current, (float)e.NewValue);
            if (_dragStart is not null)
            {
                Preview(next);
            }
            else
            {
                Commit(Current, next, mergeKey: "AdjustColor." + name);
            }
        });
        value.Text = 0.0.ToString(format, System.Globalization.CultureInfo.CurrentCulture);
    }

    private void EndDrag()
    {
        if (_dragStart is { } start)
        {
            _dragStart = null;
            Commit(start, Current, mergeKey: null);
        }
    }

    /// <summary>Shows <paramref name="stack"/> live (tile shader) without recording an undo step.</summary>
    private void Preview(GpuAdjustmentStack stack)
    {
        if (_image is not null && !Equals(_image.Adjustments, stack))
        {
            _image.Adjustments = stack;
        }
    }

    /// <summary>Records one undoable Adjust Color step from <paramref name="before"/> to <paramref name="after"/>.</summary>
    private void Commit(GpuAdjustmentStack before, GpuAdjustmentStack after, object? mergeKey)
    {
        if (_document is not { } doc || _image is not { } image)
        {
            return;
        }

        Preview(after);
        if (Equals(before, after))
        {
            return;
        }

        var command = new PropertyChangeCommand<GpuAdjustmentStack>("Adjust Color", CommandCategory.Color, s => image.Adjustments = s, before, after, mergeKey);
        _ = ExecuteAsync(doc, command);
    }

    private async Task ExecuteAsync(PreviewDocument doc, IDocumentCommand command)
    {
        try
        {
            await doc.UndoStack.ExecuteAsync(command).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Recording the Adjust Color step failed.");
        }
    }

    private void OnImageChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(ImageDocState.Adjustments):
                UiThread.Post(() =>
                {
                    SyncFromState();
                    ScheduleHistogram();
                });
                break;
            case nameof(ImageDocState.Frames):
            case nameof(ImageDocState.PixelWidth):
            case nameof(ImageDocState.PixelHeight):
                UiThread.Post(() =>
                {
                    _sample = null;
                    ScheduleHistogram();
                });
                break;
        }
    }

    private void OnFramesChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => UiThread.Post(() =>
    {
        _sample = null;
        ScheduleHistogram();
    });

    private void OnViewStateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DocumentViewState.ActiveIndex))
        {
            UiThread.Post(() =>
            {
                _sample = null;
                ScheduleHistogram();
            });
        }
    }

    private void SyncFromState()
    {
        var s = Current;
        _syncing = true;
        try
        {
            Set("Exposure", s.Exposure);
            Set("Contrast", s.Contrast);
            Set("Highlights", s.Highlights);
            Set("Shadows", s.Shadows);
            Set("Saturation", s.Saturation);
            Set("Temperature", s.Temperature);
            Set("Tint", s.Tint);
            Set("Sepia", s.Sepia);
            Set("Sharpness", s.Sharpness);
        }
        finally
        {
            _syncing = false;
        }

        PlaceLevelThumbs(s);
    }

    private void Set(string name, float value)
    {
        if (_sliders.TryGetValue(name, out var entry) && Math.Abs(entry.Slider.Value - value) > 1e-6)
        {
            entry.Slider.Value = value;
        }
    }

    // ------------------------------------------------------------------ levels handles

    private static double MidPosition(GpuAdjustmentStack s)
        => s.LevelsBlack + ((s.LevelsWhite - s.LevelsBlack) * Math.Pow(0.5, Math.Clamp(s.LevelsGamma, 0.01f, 100f)));

    private void PlaceLevelThumbs(GpuAdjustmentStack s)
    {
        XamlCanvas.SetLeft(_black, s.LevelsBlack * HistogramWidth);
        XamlCanvas.SetLeft(_white, s.LevelsWhite * HistogramWidth);
        XamlCanvas.SetLeft(_mid, MidPosition(s) * HistogramWidth);
    }

    private void OnLevelPressed(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement thumb && _image is not null)
        {
            _dragStart = Current;
            thumb.CapturePointer(e.Pointer);
            e.Handled = true;
        }
    }

    private void OnLevelMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_dragStart is null || sender is not UIElement thumb || thumb.PointerCaptures?.Count is not > 0)
        {
            return;
        }

        UiThread.Guard(() =>
        {
            var v = (float)Math.Clamp(e.GetCurrentPoint(_levelTrack).Position.X / HistogramWidth, 0, 1);
            var s = Current;
            const float gap = 1f / 255f;
            if (ReferenceEquals(sender, _black))
            {
                s = s with { LevelsBlack = Math.Min(v, s.LevelsWhite - (2 * gap)) };
            }
            else if (ReferenceEquals(sender, _white))
            {
                s = s with { LevelsWhite = Math.Max(v, s.LevelsBlack + (2 * gap)) };
            }
            else
            {
                // Midtone: the handle marks the input level mapped to 50 % gray, t = 0.5^gamma.
                var t = Math.Clamp((v - s.LevelsBlack) / Math.Max(gap, s.LevelsWhite - s.LevelsBlack), 0.02, 0.98);
                s = s with { LevelsGamma = (float)Math.Clamp(Math.Log(t) / Math.Log(0.5), 0.1, 10) };
            }

            Preview(s);
            PlaceLevelThumbs(s);
        });
        e.Handled = true;
    }

    private void OnLevelReleased(object sender, PointerRoutedEventArgs e)
    {
        if (sender is UIElement thumb)
        {
            thumb.ReleasePointerCaptures();
        }

        UiThread.Guard(EndDrag);
    }

    // ------------------------------------------------------------------ histogram, Auto Levels, eyedropper

    private ImageFrameBuffer? ActiveFrame()
    {
        if (_image is not { Frames.Count: > 0 } image)
        {
            return null;
        }

        return image.Frames[Math.Clamp(_document?.ViewState.ActiveIndex ?? 0, 0, image.Frames.Count - 1)];
    }

    private void ScheduleHistogram()
    {
        _histogramTimer.Stop();
        if (_image is null)
        {
            _histogram.Children.Clear();
            _hdrNote.Visibility = Visibility.Collapsed;
            return;
        }

        _histogramTimer.Start();
    }

    private async Task<(ImageFrameBuffer Small, ImageHistogram Source)?> EnsureSampleAsync(IImageAdjustmentProcessor processor)
    {
        if (ActiveFrame() is not { } frame)
        {
            return null;
        }

        if (_sample is { } cached && ReferenceEquals(cached.Frame, frame) && cached.Source is { } histogram)
        {
            return (cached.Small, histogram);
        }

        var small = await Task.Run(() => PixelSampler.Downsample(frame, HistogramSampleSide)).ConfigureAwait(true);
        var source = await processor.ComputeHistogramAsync(small).ConfigureAwait(true);
        if (ReferenceEquals(ActiveFrame(), frame))
        {
            _sample = (frame, small, source);
        }

        return (small, source);
    }

    private async Task UpdateHistogramAsync()
    {
        if (_engines.ImageAdjustmentProcessor is not { } processor || _image is null)
        {
            return;
        }

        var generation = ++_histogramGeneration;
        try
        {
            if (await EnsureSampleAsync(processor).ConfigureAwait(true) is not { } sample)
            {
                return;
            }

            var stack = Current;
            var histogram = sample.Source;
            if (!stack.IsIdentity)
            {
                // The live histogram shows the adjusted image (the levels handles stay at their parameter values).
                var adjusted = await processor.ApplyAsync(sample.Small, stack, null, 1.0).ConfigureAwait(true);
                histogram = await processor.ComputeHistogramAsync(adjusted).ConfigureAwait(true);
            }

            if (generation == _histogramGeneration)
            {
                DrawHistogram(histogram);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Computing the Adjust Color histogram failed.");
        }
    }

    private void DrawHistogram(ImageHistogram histogram)
    {
        _histogram.Children.Clear();
        var peak = 1L;
        for (var i = 1; i < ImageHistogram.BinCount - 1; i++)
        {
            // The luminance outline shares the scale, otherwise it clips flat along the top for smooth gradients.
            peak = Math.Max(peak, Math.Max(Math.Max(histogram.Red[i], histogram.Luminance[i]), Math.Max(histogram.Green[i], histogram.Blue[i])));
        }

        var scale = Math.Sqrt(peak);
        _histogram.Children.Add(Channel(histogram.Red, scale, Microsoft.UI.ColorHelper.FromArgb(0x8C, 0xFF, 0x45, 0x3A)));
        _histogram.Children.Add(Channel(histogram.Green, scale, Microsoft.UI.ColorHelper.FromArgb(0x8C, 0x30, 0xD1, 0x58)));
        _histogram.Children.Add(Channel(histogram.Blue, scale, Microsoft.UI.ColorHelper.FromArgb(0x8C, 0x0A, 0x84, 0xFF)));
        var luminance = Channel(histogram.Luminance, scale, Microsoft.UI.Colors.Transparent);
        luminance.Stroke = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xB0, 0xFF, 0xFF, 0xFF));
        luminance.StrokeThickness = 1;
        _histogram.Children.Add(luminance);

        var above = histogram.PixelCount > 0 ? (double)histogram.LuminanceAboveOne / histogram.PixelCount : 0;
        _hdrNote.Visibility = above > 0 ? Visibility.Visible : Visibility.Collapsed;
        _hdrNote.Text = $"HDR: {above:P1} of pixels are brighter than SDR white";
    }

    private static Polygon Channel(IReadOnlyList<long> bins, double scale, Windows.UI.Color fill)
    {
        var points = new PointCollection { new Point(0, HistogramHeight) };
        for (var i = 0; i < bins.Count; i++)
        {
            var h = Math.Min(1, Math.Sqrt(bins[i]) / scale) * (HistogramHeight - 2);
            points.Add(new Point(i * HistogramWidth / (bins.Count - 1), HistogramHeight - h));
        }

        points.Add(new Point(HistogramWidth, HistogramHeight));
        return new Polygon { Points = points, Fill = new SolidColorBrush(fill), IsHitTestVisible = false };
    }

    private async Task AutoLevelsAsync()
    {
        if (_engines.ImageAdjustmentProcessor is not { } processor || _image is not { } image || ActiveFrame() is not { } frame)
        {
            return;
        }

        try
        {
            // The suggestion fits only the picture it was computed from.
            if (await EnsureSampleAsync(processor).ConfigureAwait(true) is { } sample && ReferenceEquals(image, _image) && ReferenceEquals(frame, ActiveFrame()))
            {
                // Levels is the first point operation, so its suggestion comes from the source histogram.
                var suggestion = processor.AutoLevels(sample.Source);
                Commit(Current, suggestion.ApplyTo(Current), mergeKey: null);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Auto Levels failed.");
        }
    }

    private void ToggleEyedropper()
    {
        if (_eyedropper.IsChecked != true || _canvas() is not { } canvas || _image is null)
        {
            CancelEyedropper();
            return;
        }

        canvas.SetPickHandler(point =>
        {
            if (ActiveFrame() is not { } frame || point.X < 0 || point.Y < 0 || point.X >= frame.Width || point.Y >= frame.Height)
            {
                return false;
            }

            ApplyGrayPoint(frame, point);
            _eyedropper.IsChecked = false;
            return true;
        });
    }

    private void CancelEyedropper()
    {
        _eyedropper.IsChecked = false;
        _canvas()?.SetPickHandler(null);
    }

    /// <summary>White balance from a 5 × 5 sample: the colour entering the white-balance stage is made neutral.</summary>
    private void ApplyGrayPoint(ImageFrameBuffer frame, PointD point)
    {
        var s = Current;
        var sample = PixelSampler.AverageLinear(frame, (int)point.X, (int)point.Y, 2);
        var beforeWhiteBalance = AdjustmentMath.ApplyExposure(AdjustmentMath.ApplyLevels(sample, s.LevelsBlack, s.LevelsGamma, s.LevelsWhite), s.Exposure);
        var (temperature, tint) = AdjustmentMath.GrayPointToWhiteBalance(beforeWhiteBalance);
        _logger.LogInformation("Gray point at ({X:0}, {Y:0}): temperature {Temperature:0.00}, tint {Tint:0.00}.", point.X, point.Y, temperature, tint);
        Commit(s, s with { Temperature = temperature, Tint = tint }, mergeKey: null);
    }
}
