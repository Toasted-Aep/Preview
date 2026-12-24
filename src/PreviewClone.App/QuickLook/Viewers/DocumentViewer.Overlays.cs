using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Media;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>What floats over a document: the page number, the Live badge with the clip of a photo, and Play for a 3D animation.</summary>
internal sealed partial class DocumentViewer
{
    private readonly PagePill _pages = new();
    private readonly FontIcon _playIcon = QuickLookPeekWindow.Glyph("\uE768", 14);
    private GlassCapsule _dark = null!;
    private ToggleButton _darkButton = null!;
    private GlassCapsule _play = null!;
    private Button _playButton = null!;
    private GlassCapsule _live = null!;
    private MediaPlayerElement? _screen;
    private MediaPlayer? _player;
    private MotionClip? _clip;
    private CancellationTokenSource? _finding;
    private Scene3DDocumentView? _scene;
    private string _path = string.Empty;
    private bool _isMarkedUp;
    private bool _isFullScreen;

    /// <inheritdoc />
    public override IReadOnlyList<FrameworkElement> TitleBarControls => _shell.IsPdf ? [_dark] : [];

    private string OverlayDetail
        => (_pages.Visibility == Visibility.Visible ? $" pill “{_pages.Text}”" : string.Empty)
            + (_shell.IsDarkAppearance ? " dark" : string.Empty)
            + (_clip is null ? string.Empty : _player is null ? " live" : " live playing")
            + (_scene is null ? string.Empty : $" 3D {(_scene.Clock?.IsPlaying == true ? "playing" : "paused")} at {_scene.TimeCode:0.#}{(_play.Visibility == Visibility.Visible ? " button" : string.Empty)}");

    /// <inheritdoc />
    public override void OnPresentationChanged(bool isFullScreen)
    {
        _isFullScreen = isFullScreen;
        _pages.Margin = _play.Margin = new Thickness(0, 0, 0, isFullScreen ? 100 : 18);
        PlaceMotion();
    }

    /// <inheritdoc />
    public override bool TogglePlay()
    {
        if (_scene is { HasAnimation: true } scene)
        {
            scene.TogglePlay();
            return true;
        }

        if (_clip is not null)
        {
            UiThread.Run(() => PlayMotionAsync(isMuted: false));
            return true;
        }

        return false;
    }

    /// <summary>The pointer is over the document, or left it.</summary>
    /// <param name="isOver">Whether it is over it.</param>
    internal void ShowControls(bool isOver) => _play.Visibility = Ui.Visible(isOver && !_isMarkedUp && _scene is { HasAnimation: true });

    private void BuildOverlays()
    {
        _darkButton = new ToggleButton { Style = (Style)Application.Current.Resources["CapsuleToggleButtonStyle"], Content = QuickLookPeekWindow.Glyph("\uE793") };
        QuickLookPeekWindow.Name(_darkButton, "Dark Appearance");
        _darkButton.Click += (_, _) => UiThread.Guard(() =>
        {
            _shell.ToggleDarkAppearance();
            _darkButton.IsChecked = _shell.IsDarkAppearance;
        });
        _dark = QuickLookPeekWindow.Capsule(_darkButton);

        _playButton = QuickLookPeekWindow.IconButton(_playIcon, "Play Animation", () => TogglePlay());
        _playButton.VerticalAlignment = VerticalAlignment.Center;
        _playButton.HorizontalAlignment = HorizontalAlignment.Center;
        _play = new GlassCapsule { Width = 48, Height = 48, CornerRadius = new CornerRadius(24), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed, Children = { _playButton } };

        var live = QuickLookPeekWindow.IconButton(
            new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                Margin = new Thickness(10, 0, 11, 0),
                Children = { LiveGlyph(), new TextBlock { Text = "Live", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center } },
            },
            "Live: play the clip",
            () => UiThread.Run(() => PlayMotionAsync(isMuted: false)));
        AutomationProperties.SetName(live, "Live");
        live.Width = double.NaN;
        _live = new GlassCapsule { Height = 28, CornerRadius = new CornerRadius(14), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(14), Visibility = Visibility.Collapsed, Children = { live } };
        _root.Children.Add(_pages);
        _root.Children.Add(_play);
        _root.Children.Add(_live);
        _root.PointerEntered += (_, _) => ShowControls(true);
        _root.PointerMoved += (_, _) => ShowControls(true);
        _root.PointerExited += (_, _) => ShowControls(false);
        _root.SizeChanged += (_, _) => PlaceMotion();
        Canvas.ZoomChanged += (_, _) => PlaceMotion();
        Canvas.ScrollOffsetChanged += (_, _) => PlaceMotion();
    }

    /// <summary>Two rings around a dot, in the colour of the text.</summary>
    private static Viewbox LiveGlyph()
    {
        const string Rings = "F0 M0,8 A8,8 0 1 1 16,8 A8,8 0 1 1 0,8 Z M1.3,8 A6.7,6.7 0 1 1 14.7,8 A6.7,6.7 0 1 1 1.3,8 Z M3.2,8 A4.8,4.8 0 1 1 12.8,8 A4.8,4.8 0 1 1 3.2,8 Z M4.5,8 A3.5,3.5 0 1 1 11.5,8 A3.5,3.5 0 1 1 4.5,8 Z M6.2,8 A1.8,1.8 0 1 1 9.8,8 A1.8,1.8 0 1 1 6.2,8 Z";
        return new Viewbox { Width = 14, Height = 14, VerticalAlignment = VerticalAlignment.Center, Child = new PathIcon { Width = 16, Height = 16, Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), Rings) } };
    }

    private void ShowPageNumber()
    {
        if (_shell.ActiveDocument?.Payload is PdfDocState { PageCount: > 1 } pdf && !_isMarkedUp)
        {
            _pages.Show("Page", Canvas.CurrentPageIndex + 1, pdf.PageCount);
        }
    }

    /// <summary>The document is visible: shows its page number, plays its clip or its animation.</summary>
    private void OpenOverlays()
    {
        _isMarkedUp = false;
        Presenter.IsInputEnabled = false;
        _darkButton.IsChecked = _shell.IsDarkAppearance;
        ShowPageNumber();
        if (_shell.Scene3DView is { } scene && !ReferenceEquals(scene, _scene))
        {
            _scene = scene;
            scene.PropertyChanged += OnSceneChanged;
            UpdatePlayButton();
        }

        if (_shell.ActiveDocument?.Kind == DocumentKind.Image && _clip is null && _finding is null)
        {
            _finding = new CancellationTokenSource();
            UiThread.Run(() => FindMotionAsync(_path, _finding.Token));
        }
        else
        {
            UpdateBadge();
        }
    }

    private void CloseOverlays()
    {
        _copying?.Cancel();
        _finding?.Cancel();
        _finding = null;
        StopMotion();
        _clip = null;
        UpdateBadge();
        _pages.Hide();
        ShowControls(false);
        if (_scene is { } scene)
        {
            _scene = null;
            scene.PropertyChanged -= OnSceneChanged;
        }
    }

    // ---------------------------------------------------------------- 3D

    private void OnSceneChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => UiThread.Guard(UpdatePlayButton);

    private void UpdatePlayButton()
    {
        var isPlaying = _scene?.Clock?.IsPlaying == true;
        var glyph = isPlaying ? "\uE769" : "\uE768";
        if (_playIcon.Glyph != glyph)
        {
            _playIcon.Glyph = glyph;
            QuickLookPeekWindow.Name(_playButton, isPlaying ? "Pause Animation" : "Play Animation");
        }
    }

    // ---------------------------------------------------------------- Live Photos

    private async Task FindMotionAsync(string path, CancellationToken ct)
    {
        var clip = await Task.Run(() => MotionPhotoReader.Find(path), ct);
        if (clip is not null && !ct.IsCancellationRequested && !_isMarkedUp)
        {
            _clip = clip;
            UpdateBadge();
            await PlayMotionAsync(isMuted: true); // by itself without a sound; the badge plays it with its sound
        }
    }

    private void UpdateBadge() => _live.Visibility = Ui.Visible(_clip is not null && !_isMarkedUp);

    private async Task PlayMotionAsync(bool isMuted)
    {
        if (_clip is not { } clip || _isMarkedUp)
        {
            return;
        }

        StopMotion();
        var stream = new MemoryStream(await clip.ReadAsync(_finding?.Token ?? default));
        if (!ReferenceEquals(clip, _clip) || _isMarkedUp)
        {
            return;
        }

        _screen ??= CreateScreen();
        var player = _player = new MediaPlayer { AutoPlay = true, IsMuted = isMuted || MediaViewer.IsMuted };
        player.CommandManager.IsEnabled = false;
        player.MediaOpened += (_, _) => _root.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(player, _player))
            {
                PlaceMotion();
                _screen.Opacity = 1;
                _live.IsCanvasCovered = true;
            }
        });
        player.MediaEnded += (_, _) => End();
        player.MediaFailed += (_, e) =>
        {
            _logger.LogWarning("The clip of the photo cannot be played: {Error} {Message}.", e.Error, e.ErrorMessage);
            End();
        };
        player.Source = MediaSource.CreateFromStream(stream.AsRandomAccessStream(), "video/mp4");
        _screen.SetMediaPlayer(player);

        void End() => _root.DispatcherQueue.TryEnqueue(() =>
        {
            if (ReferenceEquals(player, _player))
            {
                StopMotion();
            }
        });
    }

    private MediaPlayerElement CreateScreen()
    {
        var screen = new MediaPlayerElement
        {
            AreTransportControlsEnabled = false,
            Stretch = Stretch.UniformToFill, // the clip is often cut a little less than the photo
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Opacity = 0,
            OpacityTransition = new ScalarTransition { Duration = TimeSpan.FromMilliseconds(180) },
        };
        _root.Children.Insert(1, screen); // above the canvas, below what floats
        return screen;
    }

    private void StopMotion()
    {
        if (_player is { } player)
        {
            _player = null;
            _screen!.Opacity = 0;
            _live.IsCanvasCovered = false;
            MediaViewer.End(player, _screen);
        }
    }

    /// <summary>The clip covers the picture exactly, also when the user zooms.</summary>
    private void PlaceMotion()
    {
        if (_screen is { } screen && _player is not null && Canvas.GetPictureBounds() is { } bounds)
        {
            screen.Margin = new Thickness(bounds.X, bounds.Y, 0, 0);
            screen.Width = bounds.Width;
            screen.Height = bounds.Height;
        }

        _live.Margin = new Thickness(14, 0, 0, _isFullScreen ? 24 : 14);
    }
}
