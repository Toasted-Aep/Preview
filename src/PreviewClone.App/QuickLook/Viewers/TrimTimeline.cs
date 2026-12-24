using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PreviewClone.App.Helpers;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Media;
using Windows.System;
using Windows.UI;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>The pictures of a video, or the loudness of a sound file, between two yellow handles.</summary>
internal sealed partial class TrimTimeline : UserControl, IDisposable
{
    /// <summary>The height.</summary>
    public const double StripHeight = 48;

    private const double HandleWidth = 14;
    private static readonly Color s_yellow = Color.FromArgb(255, 0xFF, 0xCC, 0x00);
    private readonly string _path;
    private readonly bool _hasVideo;
    private readonly double _aspect;
    private readonly Grid _root = new() { Height = StripHeight };
    private readonly Grid _content = new() { Margin = new Thickness(HandleWidth, 3, HandleWidth, 3), Background = new SolidColorBrush(Color.FromArgb(255, 0x24, 0x24, 0x26)) };
    private readonly Border _before = Shade(HorizontalAlignment.Left);
    private readonly Border _after = Shade(HorizontalAlignment.Right);
    private readonly Border _frame = new() { BorderBrush = new SolidColorBrush(s_yellow), BorderThickness = new Thickness(0, 3, 0, 3), HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
    private readonly Border _playhead = new() { Width = 3, Background = new SolidColorBrush(Microsoft.UI.Colors.White), CornerRadius = new CornerRadius(1.5), HorizontalAlignment = HorizontalAlignment.Left, IsHitTestVisible = false };
    private readonly Handle _start;
    private readonly Handle _end;
    private readonly CancellationTokenSource _stop = new();
    private CanvasControl? _wave;
    private float[] _peaks = [];
    private TrimRange _range;
    private bool _isSeeking;

    /// <summary>Initializes a new instance of the <see cref="TrimTimeline"/> class.</summary>
    /// <param name="path">The file.</param>
    /// <param name="info">What is known about it.</param>
    public TrimTimeline(string path, MediaInfo info)
    {
        _path = path;
        _hasVideo = info.HasVideo;
        _aspect = info.HasVideo && info.Height > 0 ? Math.Clamp((double)info.Width / info.Height, 0.3, 4) : 1;
        _range = new TrimRange(info.Duration);
        _start = new Handle(isStart: true, delta => Drag(true, delta), steps => Step(true, steps));
        _end = new Handle(isStart: false, delta => Drag(false, delta), steps => Step(false, steps));
        foreach (var child in (UIElement[])[_content, _before, _after, _frame, _playhead, _start, _end])
        {
            _root.Children.Add(child);
        }

        Content = _root;
        _content.PointerPressed += (_, e) => UiThread.Guard(() =>
        {
            _isSeeking = _content.CapturePointer(e.Pointer);
            Seek(e);
        });
        _content.PointerMoved += (_, e) => UiThread.Guard(() =>
        {
            if (_isSeeking)
            {
                Seek(e);
            }
        });
        _content.PointerReleased += (_, _) => _isSeeking = false;
        _content.PointerCaptureLost += (_, _) => _isSeeking = false;
        SizeChanged += (_, _) => UiThread.Guard(Place);
        Loaded += (_, _) => UiThread.Run(() => _loading = LoadAsync());
    }

    /// <summary>Raised when a handle moved; the argument is the moment to show.</summary>
    public event EventHandler<TimeSpan>? RangeChanged;

    /// <summary>Raised when the user clicked a moment.</summary>
    public event EventHandler<TimeSpan>? Sought;

    /// <summary>Gets or sets the part between the handles.</summary>
    public TrimRange Range
    {
        get => _range;
        set
        {
            _range = value;
            Place();
        }
    }

    /// <summary>Gets how many pictures there are, or how many parts of the sound are read.</summary>
    public int PictureCount => _hasVideo ? _content.Children.OfType<Image>().Count(i => i.Source is not null) : _peaks.Count(p => p > 0);

    private double Usable => Math.Max(1, ActualWidth - (2 * HandleWidth));

    /// <summary>Shows where the player is.</summary>
    /// <param name="position">The moment.</param>
    public void SetPosition(TimeSpan position) => _playhead.Margin = new Thickness(HandleWidth + (Usable * Math.Clamp(position / _range.Duration, 0, 1)) - 1.5, 1, 0, 1);

    /// <summary>Stops reading pictures from the file.</summary>
    /// <returns>A task completing when nothing is read any more.</returns>
    public async Task StopAsync()
    {
        await _stop.CancelAsync();
        try
        {
            await _loading;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Stopped, or the file has no pictures.
        }
    }

    private Task _loading = Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose()
    {
        _stop.Cancel();
        _wave?.RemoveFromVisualTree();
        _wave = null;
        GC.SuppressFinalize(this);
    }

    private static Border Shade(HorizontalAlignment side) => new() { HorizontalAlignment = side, Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)), IsHitTestVisible = false, Margin = new Thickness(side == HorizontalAlignment.Left ? HandleWidth : 0, 3, side == HorizontalAlignment.Right ? HandleWidth : 0, 3) };

    private void Seek(PointerRoutedEventArgs e)
        => Sought?.Invoke(this, _range.Duration * Math.Clamp(e.GetCurrentPoint(_content).Position.X / Usable, 0, 1));

    private void Drag(bool isStart, double delta)
        => Change(isStart, (isStart ? _range.Start : _range.End) + (_range.Duration * (delta / Usable)));

    private void Step(bool isStart, int steps) => Change(isStart, (isStart ? _range.Start : _range.End) + TimeSpan.FromMilliseconds(100 * steps));

    private void Change(bool isStart, TimeSpan time)
    {
        Range = isStart ? _range.WithStart(time) : _range.WithEnd(time);
        RangeChanged?.Invoke(this, isStart ? _range.Start : _range.End);
    }

    private void Place()
    {
        if (ActualWidth <= 0)
        {
            return;
        }

        var left = Usable * (_range.Start / _range.Duration);
        var right = Usable * (_range.End / _range.Duration);
        _start.Margin = new Thickness(left, 0, 0, 0);
        _end.Margin = new Thickness(HandleWidth + right, 0, 0, 0);
        _frame.Margin = new Thickness(left + HandleWidth, 0, 0, 0);
        _frame.Width = Math.Max(0, right - left);
        _before.Width = left;
        _after.Width = Math.Max(0, Usable - right);
        _start.SetTime(_range.Start);
        _end.SetTime(_range.End);
    }

    private async Task LoadAsync()
    {
        if (_hasVideo)
        {
            await LoadPicturesAsync(_stop.Token);
            return;
        }

        _wave = new CanvasControl();
        _wave.Draw += DrawWave;
        _content.Children.Add(_wave);
        _peaks = await WaveformReader.ReadAsync(_path, 400, partial => DispatcherQueue.TryEnqueue(() =>
        {
            if (!_stop.IsCancellationRequested)
            {
                _peaks = partial;
                _wave?.Invalidate();
            }
        }), _stop.Token);
        _wave?.Invalidate();
    }

    private void DrawWave(CanvasControl sender, CanvasDrawEventArgs args)
    {
        const float Step = 3;
        var middle = (float)sender.ActualHeight / 2;
        var width = (float)sender.ActualWidth;
        for (var x = 0f; x < width && _peaks.Length > 0; x += Step)
        {
            var from = (int)(x / width * _peaks.Length);
            var to = Math.Clamp((int)((x + Step) / width * _peaks.Length), from + 1, _peaks.Length);
            var peak = 0f;
            for (var i = from; i < to; i++)
            {
                peak = Math.Max(peak, _peaks[i]);
            }

            var half = Math.Max(1, peak * (middle - 3));
            args.DrawingSession.FillRoundedRectangle(x, middle - half, 2, half * 2, 1, 1, Color.FromArgb(255, 0x64, 0xB5, 0xFF));
        }
    }

    private async Task LoadPicturesAsync(CancellationToken ct)
    {
        const double Height = StripHeight - 6;
        var width = Height * _aspect;
        var count = Math.Clamp((int)Math.Ceiling(Usable / width), 1, 60);
        for (var i = 0; i < count; i++)
        {
            _content.ColumnDefinitions.Add(new ColumnDefinition());
            var image = new Image { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(image, i);
            _content.Children.Add(image);
        }

        var images = _content.Children.OfType<Image>().ToArray();
        try
        {
            await FilmstripReader.ReadAsync(_path, count, (int)Math.Ceiling(Height * (XamlRoot?.RasterizationScale ?? 1)), (i, picture) => DispatcherQueue.TryEnqueue(() => UiThread.Guard(() =>
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                var bitmap = new WriteableBitmap(picture.Width, picture.Height);
                using (var pixels = bitmap.PixelBuffer.AsStream())
                {
                    pixels.Write(picture.Pixels);
                }

                images[i].Source = bitmap;
            })), ct);
        }
        catch (InvalidDataException)
        {
            // The handles work without pictures, too.
        }
    }

    /// <summary>One of the two yellow handles; it moves with the mouse and with the arrow keys.</summary>
    private sealed partial class Handle : UserControl
    {
        private readonly bool _isStart;
        private double? _grip;

        public Handle(bool isStart, Action<double> drag, Action<int> step)
        {
            _isStart = isStart;
            Width = HandleWidth;
            HorizontalAlignment = HorizontalAlignment.Left;
            IsTabStop = true;
            UseSystemFocusVisuals = true;
            ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast);
            Content = new Border
            {
                Background = new SolidColorBrush(s_yellow),
                CornerRadius = isStart ? new CornerRadius(7, 0, 0, 7) : new CornerRadius(0, 7, 7, 0),
                Child = QuickLookPeekWindow.Glyph(isStart ? "\uE76B" : "\uE76C", 9),
            };
            ((FontIcon)((Border)Content).Child).Foreground = new SolidColorBrush(Microsoft.UI.Colors.Black);
            PointerPressed += (_, e) =>
            {
                if (CapturePointer(e.Pointer))
                {
                    _grip = e.GetCurrentPoint(this).Position.X;
                    Focus(FocusState.Pointer);
                    e.Handled = true;
                }
            };
            PointerMoved += (_, e) =>
            {
                if (_grip is { } grip)
                {
                    drag(e.GetCurrentPoint(this).Position.X - grip);
                }
            };
            PointerReleased += (_, _) => _grip = null;
            PointerCaptureLost += (_, _) => _grip = null;
            KeyDown += (_, e) =>
            {
                if (e.Key is VirtualKey.Left or VirtualKey.Right)
                {
                    step(e.Key == VirtualKey.Left ? -1 : 1);
                    e.Handled = true;
                }
            };
        }

        public void SetTime(TimeSpan time) => AutomationProperties.SetName(this, (_isStart ? "Start of the clip, " : "End of the clip, ") + MediaTrimController.FormatExact(time));
    }
}
