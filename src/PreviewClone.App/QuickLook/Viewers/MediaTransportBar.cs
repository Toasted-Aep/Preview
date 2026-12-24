using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>The controls of a video or a sound file: back, play, forward, the timeline, both times, and the volume.</summary>
internal sealed partial class MediaTransportBar : Grid
{
    private readonly FontIcon _playIcon = QuickLookPeekWindow.Glyph("\uE769", 16);
    private readonly Button _play;
    private readonly Slider _timeline = new() { Minimum = 0, Maximum = 1000, StepFrequency = 1, SmallChange = 10, LargeChange = 50, VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false };
    private readonly TextBlock _elapsed = Time(TextAlignment.Right);
    private readonly TextBlock _remaining = Time(TextAlignment.Left);
    private readonly FontIcon _volumeIcon = QuickLookPeekWindow.Glyph("\uE995", 15);
    private readonly Slider _volume = new() { Orientation = Orientation.Vertical, Minimum = 0, Maximum = 100, Height = 110, HorizontalAlignment = HorizontalAlignment.Center };
    private bool _isUpdating;
    private TimeSpan _duration;

    /// <summary>Initializes a new instance of the <see cref="MediaTransportBar"/> class.</summary>
    /// <param name="hasSkip">Whether there are buttons for 15 seconds back and forward.</param>
    public MediaTransportBar(bool hasSkip)
    {
        AutomationProperties.SetName(_timeline, "Position");
        AutomationProperties.SetName(_volume, "Volume");
        _play = QuickLookPeekWindow.IconButton(_playIcon, "Pause", () => PlayPressed?.Invoke());
        var back = QuickLookPeekWindow.IconButton(Skip(isBack: true), "Back 15 Seconds", () => Skipped?.Invoke(TimeSpan.FromSeconds(-15)));
        var forward = QuickLookPeekWindow.IconButton(Skip(isBack: false), "Forward 15 Seconds", () => Skipped?.Invoke(TimeSpan.FromSeconds(15)));
        back.Visibility = forward.Visibility = Ui.Visible(hasSkip);
        var sound = QuickLookPeekWindow.IconButton(_volumeIcon, "Volume", () => { });
        var mute = new ToggleButton { Content = QuickLookPeekWindow.Glyph("\uE74F", 14), HorizontalAlignment = HorizontalAlignment.Center };
        QuickLookPeekWindow.Name(mute, "Mute");
        mute.Click += (_, _) => UiThread.Guard(() => VolumeChanged?.Invoke(_volume.Value / 100, mute.IsChecked == true));
        _volume.ValueChanged += (_, _) => UiThread.Guard(() =>
        {
            if (!_isUpdating)
            {
                mute.IsChecked = false;
                VolumeChanged?.Invoke(_volume.Value / 100, false);
            }
        });
        var popover = new Flyout { Placement = FlyoutPlacementMode.Top, Content = new StackPanel { Spacing = 8, Children = { _volume, mute } } };
        popover.Opening += (_, _) => mute.IsChecked = _isMuted;
        sound.Flyout = popover;

        _timeline.ValueChanged += (_, e) => UiThread.Guard(() =>
        {
            if (!_isUpdating && _duration > TimeSpan.Zero)
            {
                Sought?.Invoke(TimeSpan.FromTicks((long)(_duration.Ticks * e.NewValue / _timeline.Maximum)));
            }
        });

        var content = new Grid { ColumnSpacing = 8 };
        FrameworkElement[] columns = [new StackPanel { Orientation = Orientation.Horizontal, Children = { back, _play, forward } }, _elapsed, _timeline, _remaining, sound];
        for (var i = 0; i < columns.Length; i++)
        {
            content.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });
            Grid.SetColumn(columns[i], i);
            content.Children.Add(columns[i]);
            columns[i].VerticalAlignment = VerticalAlignment.Center;
        }

        Children.Add(new GlassCapsule { Height = 44, CornerRadius = new CornerRadius(22), Padding = new Thickness(8, 0, 8, 0), Children = { content } });
    }

    /// <summary>Gets or sets what the Play button does.</summary>
    public Action? PlayPressed { get; set; }

    /// <summary>Gets or sets what the buttons for 15 seconds do.</summary>
    public Action<TimeSpan>? Skipped { get; set; }

    /// <summary>Gets or sets what the timeline does.</summary>
    public Action<TimeSpan>? Sought { get; set; }

    /// <summary>Gets or sets what the volume does: from 0 to 1, and whether the sound is off.</summary>
    public Action<double, bool>? VolumeChanged { get; set; }

    /// <summary>Gets what the times say, for automated checks.</summary>
    public string Times => _elapsed.Text + " " + _remaining.Text;

    private bool _isMuted;

    /// <summary>Returns a time as it is shown: 0:05, 12:34 or 1:02:03.</summary>
    /// <param name="time">The time.</param>
    /// <returns>The text.</returns>
    public static string Format(TimeSpan time)
        => time.TotalHours >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}") : string.Create(CultureInfo.InvariantCulture, $"{time.Minutes}:{time.Seconds:00}");

    /// <summary>Shows the state of the player.</summary>
    /// <param name="position">Where it is.</param>
    /// <param name="duration">The length.</param>
    /// <param name="isPlaying">Whether it plays.</param>
    public void Update(TimeSpan position, TimeSpan duration, bool isPlaying)
    {
        _isUpdating = true;
        _duration = duration;
        position = position > duration ? duration : position;
        _timeline.Value = duration > TimeSpan.Zero ? position / duration * _timeline.Maximum : 0;
        _isUpdating = false;
        _elapsed.Text = Format(position);
        _remaining.Text = "−" + Format(TimeSpan.FromSeconds(Math.Max(0, Math.Round(duration.TotalSeconds) - Math.Floor(position.TotalSeconds)))); // both together are the length
        var glyph = isPlaying ? "\uE769" : "\uE768";
        if (_playIcon.Glyph != glyph || AutomationProperties.GetName(_play) != (isPlaying ? "Pause" : "Play"))
        {
            _playIcon.Glyph = glyph;
            QuickLookPeekWindow.Name(_play, isPlaying ? "Pause" : "Play");
        }
    }

    /// <summary>Shows the volume.</summary>
    /// <param name="volume">From 0 to 1.</param>
    /// <param name="isMuted">Whether the sound is off.</param>
    public void UpdateVolume(double volume, bool isMuted)
    {
        _isUpdating = true;
        _volume.Value = volume * 100;
        _isUpdating = false;
        _isMuted = isMuted;
        _volumeIcon.Glyph = isMuted ? "\uE74F" : volume switch { <= 0.01 => "\uE992", < 0.34 => "\uE993", < 0.67 => "\uE994", _ => "\uE995" };
    }

    private static TextBlock Time(TextAlignment alignment) => new() { FontSize = 12, MinWidth = 40, TextAlignment = alignment, FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Segoe UI Variable Text, Segoe UI") };

    /// <summary>An arrow around the number 15.</summary>
    private static Grid Skip(bool isBack)
    {
        // Most of a circle, open at the top, with a point where it begins.
        const string Arrow = "F0 M10,2.2 L10,0 L5.6,3.2 L10,6.4 L10,4 A6.8,6.8 0 1 1 3.2,10.8 L1.4,10.8 A8.6,8.6 0 1 0 10,2.2 Z";
        var arrow = new PathIcon { Width = 20, Height = 20, Data = (Microsoft.UI.Xaml.Media.Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Microsoft.UI.Xaml.Media.Geometry), Arrow) };
        arrow.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        arrow.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = isBack ? 1 : -1 };
        return new Grid
        {
            Width = 20,
            Height = 20,
            Children =
            {
                arrow,
                new TextBlock { Text = "15", FontSize = 7.5, FontWeight = Microsoft.UI.Text.FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1.6, 0, 0) },
            },
        };
    }
}
