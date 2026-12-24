using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using DispatcherQueuePriority = Microsoft.UI.Dispatching.DispatcherQueuePriority;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Videos, and sound files as a card with the album art. Both play at once.</summary>
internal sealed class MediaViewer : QuickLookViewer
{
    private static readonly TimeSpan s_hideAfter = TimeSpan.FromSeconds(2.5);
    private static double s_volume = 1;
    private static bool s_isMuted;
    private readonly IServiceProvider _services;
    private readonly Grid _root = new();
    private readonly Grid _bottom = new() { VerticalAlignment = VerticalAlignment.Bottom };
    private readonly MediaTransportBar _bar;
    private readonly MediaPlayerElement? _screen;
    private readonly DispatcherQueueTimer _timer;
    private readonly double _scale;
    private readonly Viewbox? _card;
    private MediaPlayer? _player;
    private MediaTrimController? _trim;
    private DateTimeOffset _activity = DateTimeOffset.UtcNow;
    private bool _isPointerOnBar;
    private bool _isFullScreen;
    private int? _rotation;
    private bool _isRotating;
    private bool _isDisposed;
    private bool _isShown;
    private bool _isPlayingWhenShown;
    private bool _isAskedToPlay;
    private bool _isInView;
    private string? _error;

    private MediaViewer(IServiceProvider services, string path, MediaInfo info, int? rotation, double scale)
    {
        _services = services;
        Path = path;
        Info = info;
        _rotation = rotation;
        _scale = scale;
        _bar = new MediaTransportBar(hasSkip: info.HasVideo)
        {
            PlayPressed = () => TogglePlay(),
            Skipped = by => Seek(Position + by),
            Sought = Seek,
            VolumeChanged = (volume, isMuted) =>
            {
                (s_volume, s_isMuted) = (volume, isMuted);
                ApplyVolume();
            },
        };
        _bottom.Children.Add(_bar);
        if (info.HasVideo)
        {
            _root.Background = new SolidColorBrush(Microsoft.UI.Colors.Black);
            _screen = new MediaPlayerElement { AreTransportControlsEnabled = false, Stretch = Stretch.Uniform };
            AutomationProperties.SetName(_screen, "Video");
            _root.Children.Add(_screen);
            _root.PointerMoved += (_, _) => ShowBar();
            _root.PointerPressed += (_, _) => ShowBar();
            _bottom.PointerEntered += (_, _) => _isPointerOnBar = true;
            _bottom.PointerExited += (_, _) => _isPointerOnBar = false;
        }
        else
        {
            _card = CreateCard();
            _root.Children.Add(_card);
        }

        _root.Children.Add(_bottom);
        Place();
        _timer = UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(50), isRepeating: true, static viewer => viewer.Tick());
        OpenPlayer(TimeSpan.Zero, isPlaying: true);
        _timer.Start();
    }

    /// <summary>Gets the file.</summary>
    public string Path { get; }

    /// <summary>Gets what is known about it.</summary>
    public MediaInfo Info { get; private set; }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override bool KeepsShape => Info.HasVideo;

    /// <inheritdoc />
    public override SizeD NaturalSize
    {
        get
        {
            if (!Info.HasVideo)
            {
                return new SizeD(620, 272);
            }

            // Small videos need room for their controls.
            var (width, height) = (Info.Width / _scale, Info.Height / _scale);
            var factor = Math.Max(1, 480 / Math.Max(1, width));
            return new SizeD(width * factor, height * factor);
        }
    }

    /// <inheritdoc />
    public override string Detail => $"{(Info.HasVideo ? "Video" : "Sound")} {Info.Width}x{Info.Height} {(IsPlaying ? "playing" : "paused")} {_bar.Times}{(_bottom.Visibility == Visibility.Visible ? string.Empty : " bar hidden")}{(s_isMuted ? " muted" : string.Empty)}{(_trim is null ? string.Empty : " " + _trim.Detail)}{(_error is null ? string.Empty : " error " + _error)}";

    /// <summary>Gets a value indicating whether the file can be cut.</summary>
    public bool CanTrim => _error is null && Info.Duration > TimeSpan.FromSeconds(0.2);

    /// <summary>Gets a value indicating whether the picture can be turned in the file.</summary>
    public bool CanRotate => _rotation is not null;

    /// <summary>Gets the cutting that is going on.</summary>
    public MediaTrimController? Trim => _trim;

    /// <summary>Gets a value indicating whether it plays.</summary>
    public bool IsPlaying => _player?.PlaybackSession.PlaybackState is { } state
        && (state is MediaPlaybackState.Playing or MediaPlaybackState.Buffering || (state == MediaPlaybackState.Opening && _isAskedToPlay)); // a paused video opens, too

    /// <summary>Gets where the player is.</summary>
    public TimeSpan Position => _player?.PlaybackSession.Position ?? TimeSpan.Zero;

    private TimeSpan Duration => _player?.PlaybackSession.NaturalDuration is { Ticks: > 0 } duration ? duration : Info.Duration;

    /// <summary>Opens a file.</summary>
    /// <param name="services">The services of the App.</param>
    /// <param name="path">The file.</param>
    /// <param name="scale">The scale of the screen.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer; it plays.</returns>
    public static async Task<MediaViewer> OpenAsync(IServiceProvider services, string path, double scale, CancellationToken ct)
    {
        var info = await MediaInfo.ReadAsync(path, ct);
        var rotation = info.HasVideo ? await Task.Run(() => ReadRotation(path), ct) : null;
        ct.ThrowIfCancellationRequested();
        return new MediaViewer(services, path, info, rotation, scale);
    }

    /// <summary>Gets a value indicating whether the user switched the sound off.</summary>
    public static bool IsMuted => s_isMuted;

    /// <summary>Switches the sound off for automated checks.</summary>
    public static void Mute() => s_isMuted = true;

    /// <summary>Plays.</summary>
    public void Play()
    {
        if (_player is { } player)
        {
            if (_trim is null && Duration - player.PlaybackSession.Position < TimeSpan.FromMilliseconds(80))
            {
                player.PlaybackSession.Position = TimeSpan.Zero; // it is at the end
            }

            _isAskedToPlay = true;
            player.Play();
        }
    }

    /// <summary>Pauses.</summary>
    public void Pause()
    {
        _isAskedToPlay = false;
        _player?.Pause();
    }

    /// <summary>Goes to a moment.</summary>
    /// <param name="time">The moment.</param>
    public void Seek(TimeSpan time)
    {
        if (_player is { } player)
        {
            player.PlaybackSession.Position = TimeSpan.FromTicks(Math.Clamp(time.Ticks, 0, Math.Max(0, Duration.Ticks)));
        }
    }

    /// <inheritdoc />
    public override bool TogglePlay()
    {
        if (_trim is not null)
        {
            _trim.TogglePlay();
        }
        else if (IsPlaying)
        {
            Pause();
        }
        else
        {
            Play();
        }

        return true;
    }

    /// <inheritdoc />
    public override void OnShown()
    {
        _isInView = true;
        if (!_isShown)
        {
            _isShown = true;
            _root.DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, () => UiThread.Guard(() =>
            {
                Connect(_isInView && _isPlayingWhenShown);
                _isPlayingWhenShown &= !_isInView;
            }));
        }
        else if (_isPlayingWhenShown)
        {
            _isPlayingWhenShown = false;
            Play();
        }
    }

    /// <inheritdoc />
    public override void OnHidden()
    {
        _isInView = false;
        _isPlayingWhenShown |= IsPlaying; // it goes on when the index sheet closes
        Pause();
    }

    /// <inheritdoc />
    public override void OnPresentationChanged(bool isFullScreen)
    {
        _isFullScreen = isFullScreen;
        Place();
    }

    /// <summary>Shows the handles instead of the controls.</summary>
    /// <returns>The cutting.</returns>
    public MediaTrimController BeginTrim()
    {
        Pause();
        _trim = new MediaTrimController(this, _services.GetRequiredService<IVersionStore>(), _services.GetRequiredService<ILogger<MediaTrimController>>());
        _bottom.Children.Clear();
        _bottom.Children.Add(_trim.Element);
        Place();
        ShowBar();
        return _trim;
    }

    /// <summary>Shows the controls again.</summary>
    public void EndTrim()
    {
        _trim?.Dispose();
        _trim = null;
        _bottom.Children.Clear();
        _bottom.Children.Add(_bar);
        Place();
        ShowBar();
    }

    /// <summary>Lets go of the file, so that it can be written.</summary>
    /// <returns>A task completing when it is free.</returns>
    public async Task ReleaseFileAsync()
    {
        ClosePlayer();
        if (_trim is { } trim)
        {
            await trim.ReleaseFileAsync();
        }

        for (var i = 0; i < 40; i++)
        {
            try
            {
                // The parts of Windows that show pictures of a video have no other way to be told that they are not needed any more.
                await Task.Run(() =>
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                });
                using var stream = new FileStream(Path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                return;
            }
            catch (IOException) when (i < 39)
            {
                await Task.Delay(50); // the player closes it a little later
            }
        }
    }

    /// <summary>Turns the video. Only a note in the file changes, so that nothing is lost and it takes no time.</summary>
    /// <param name="right">Whether to the right.</param>
    /// <returns>A task completing when it plays again.</returns>
    /// <exception cref="IOException">Another program uses the file.</exception>
    /// <exception cref="UnauthorizedAccessException">The user may not change the file.</exception>
    public async Task RotateAsync(bool right)
    {
        if (_rotation is not { } before || _isRotating)
        {
            return;
        }

        var (position, isPlaying) = (Position, IsPlaying);
        var after = (before + (right ? 90 : 270)) % 360;
        _isRotating = true;
        try
        {
            await ReleaseFileAsync();
            if (await Task.Run(() => Mp4File.SetRotation(Path, after)))
            {
                _rotation = after;
                Info = Info with { Width = Info.Height, Height = Info.Width, Rotation = after };
            }
        }
        finally
        {
            _isRotating = false;
            if (!_isDisposed)
            {
                OpenPlayer(position, isPlaying);
                OnChanged();
            }
        }
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _isDisposed = true;
        _timer.Stop();
        _trim?.Dispose();
        ClosePlayer();
    }

    private static int? ReadRotation(string path)
    {
        try
        {
            return global::System.IO.Path.GetExtension(path).ToUpperInvariant() is ".MP4" or ".MOV" or ".M4V" or ".3GP" or ".3G2" && !File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly) ? Mp4File.GetRotation(path) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return null;
        }
    }

    private void OpenPlayer(TimeSpan position, bool isPlaying)
    {
        var player = new MediaPlayer { AutoPlay = false, AudioCategory = MediaPlayerAudioCategory.Media };

        // A look at a file must not push the music of the user out of the controls of Windows.
        player.CommandManager.IsEnabled = false;
        player.MediaFailed += (_, e) => _root.DispatcherQueue.TryEnqueue(() => UiThread.Guard(() => OnFailed(e.Error.ToString())));
        player.Source = MediaSource.CreateFromUri(new Uri(Path));
        player.PlaybackSession.Position = position;
        _player = player;
        ApplyVolume();
        if (_isShown)
        {
            Connect(isPlaying);
        }
        else
        {
            _isPlayingWhenShown = isPlaying;
        }
    }

    /// <summary>Gives the picture its place. The first time this takes 60 ms, too long to do it before the window is visible.</summary>
    private void Connect(bool isPlaying)
    {
        if (_player is { } player)
        {
            _screen?.SetMediaPlayer(player);
            _isAskedToPlay = isPlaying;
            if (isPlaying)
            {
                player.Play();
            }
        }
    }

    /// <summary>
    /// Ends a player as a whole. Taking its file away first, while it plays, makes it set up its picture again while another thread
    /// still decodes into the one before; the graphics driver of the test PC crashed over that, and the App with it.
    /// </summary>
    /// <param name="player">The player.</param>
    /// <param name="screen">Where it shows its picture.</param>
    internal static void End(MediaPlayer player, MediaPlayerElement? screen)
    {
        var source = player.Source as MediaSource;
        player.Pause();
        screen?.SetMediaPlayer(null);
        player.Dispose();
        source?.Dispose();
    }

    private void ClosePlayer()
    {
        if (_player is { } player)
        {
            _player = null;
            End(player, _screen);
        }
    }

    private void OnFailed(string error)
    {
        _error = error;
        _root.Children.Add(new TextBlock { Text = "Windows cannot play this file. It may need another codec.", HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Foreground = Info.HasVideo ? new SolidColorBrush(Microsoft.UI.Colors.White) : null, TextWrapping = TextWrapping.Wrap });
        OnChanged();
    }

    private void ApplyVolume()
    {
        if (_player is { } player)
        {
            player.Volume = s_volume;
            player.IsMuted = s_isMuted;
        }

        _bar.UpdateVolume(s_volume, s_isMuted);
    }

    private void Tick()
    {
        var isPlaying = IsPlaying;
        if (_trim is { } trim)
        {
            trim.OnPosition(Position, isPlaying);
            return;
        }

        _bar.Update(Position, Duration, isPlaying);
        if (Info.HasVideo && isPlaying && !_isPointerOnBar && DateTimeOffset.UtcNow - _activity > s_hideAfter && !HasOpenPopup())
        {
            _bottom.Visibility = Visibility.Collapsed;
        }
        else if (!isPlaying)
        {
            _bottom.Visibility = Visibility.Visible;
        }
    }

    private bool HasOpenPopup() => _root.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Count > 0;

    private void ShowBar()
    {
        _activity = DateTimeOffset.UtcNow;
        _bottom.Visibility = Visibility.Visible;
    }

    private void Place()
    {
        // In full screen the other controls float below.
        _bottom.Margin = new Thickness(16, 0, 16, _isFullScreen ? 100 : 14);
        _bottom.MaxWidth = _trim is null ? 640 : 1100;
        if (_card is not null)
        {
            _card.Margin = new Thickness(32, 8, 32, _isFullScreen ? 160 : _trim is null ? 72 : 92);
            _card.MaxWidth = _isFullScreen ? 1000 : 760;
        }
    }

    private Viewbox CreateCard()
    {
        var art = new Border { Width = 160, Height = 160, CornerRadius = new CornerRadius(12), VerticalAlignment = VerticalAlignment.Center };
        if (Info.Cover is { } cover)
        {
            var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
            art.Background = brush;
            UiThread.Run(async () =>
            {
                var bitmap = new BitmapImage { DecodePixelWidth = 640 };
                using var data = new MemoryStream(cover);
                await bitmap.SetSourceAsync(data.AsRandomAccessStream());
                brush.ImageSource = bitmap;
            });
        }
        else
        {
            art.Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(0, 1),
                GradientStops = { new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0xFB, 0x5C, 0x74), Offset = 0 }, new GradientStop { Color = Windows.UI.Color.FromArgb(255, 0xE8, 0x23, 0x4A), Offset = 1 } },
            };
            var note = QuickLookPeekWindow.Glyph("\uEC4F", 72);
            note.Foreground = new SolidColorBrush(Microsoft.UI.Colors.White);
            art.Child = note;
        }

        AutomationProperties.SetName(art, "Album art");
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 4 };
        text.Children.Add(new TextBlock { Text = Info.Title.Length > 0 ? Info.Title : global::System.IO.Path.GetFileNameWithoutExtension(Path), FontSize = 21, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis });
        foreach (var line in (string[])[Info.Artist, Info.Album])
        {
            if (line.Length > 0)
            {
                text.Children.Add(new TextBlock { Text = line, FontSize = 15, TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis });
            }
        }

        text.Children.Add(new TextBlock { Text = MediaTransportBar.Format(Info.Duration), FontSize = 14 }.WithBrush("SecondaryTextBrush"));
        var card = new Grid { Width = 556, ColumnSpacing = 28, ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition() } };
        card.Children.Add(art);
        Grid.SetColumn(text, 1);
        card.Children.Add(text);
        return new Viewbox { StretchDirection = StretchDirection.Both, Child = card };
    }
}
