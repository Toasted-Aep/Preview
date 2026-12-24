using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.Core.QuickLook;

namespace PreviewClone.App.QuickLook;

/// <summary>The controls that float at the bottom in full screen.</summary>
internal sealed partial class FullScreenSlideshowHud : Grid
{
    private readonly GlassCapsule _capsule;
    private readonly Button _previous;
    private readonly Button _play;
    private readonly Button _next;
    private readonly Button _index;
    private readonly Button _size;
    private readonly Button _open;
    private readonly FontIcon _playIcon = QuickLookPeekWindow.Glyph("\uE768");
    private readonly FontIcon _sizeIcon = QuickLookPeekWindow.Glyph("\uE9A6");
    private readonly TextBlock _openText = new() { FontSize = 13, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 12, 0) };

    /// <summary>Initializes a new instance of the <see cref="FullScreenSlideshowHud"/> class.</summary>
    public FullScreenSlideshowHud()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 0, 36);
        _previous = QuickLookPeekWindow.IconButton(QuickLookPeekWindow.Glyph("\uE76B"), "Previous", () => Previous?.Invoke());
        _play = QuickLookPeekWindow.IconButton(_playIcon, "Play Slideshow", () => TogglePlay?.Invoke());
        _next = QuickLookPeekWindow.IconButton(QuickLookPeekWindow.Glyph("\uE76C"), "Next", () => Next?.Invoke());
        _index = QuickLookPeekWindow.IconButton(QuickLookPeekWindow.Glyph("\uE80A"), "Index Sheet (Ctrl+Enter)", () => ToggleIndexSheet?.Invoke());
        _size = QuickLookPeekWindow.IconButton(_sizeIcon, "Actual Size", () => ToggleActualSize?.Invoke());
        _open = QuickLookPeekWindow.IconButton(_openText, "Open", () => OpenFile?.Invoke());
        _open.Width = double.NaN;
        _capsule = QuickLookPeekWindow.Capsule(
            _previous,
            _play,
            _next,
            _index,
            _size,
            _open,
            QuickLookPeekWindow.IconButton(QuickLookPeekWindow.Glyph("\uE73F"), "Exit Full Screen (Esc)", () => ExitFullScreen?.Invoke()),
            QuickLookPeekWindow.IconButton(QuickLookPeekWindow.Glyph("\uE711", 13), "Close (Space)", () => Close?.Invoke()));
        _capsule.Height = 48;
        _capsule.CornerRadius = new CornerRadius(24);
        _capsule.Padding = new Thickness(10, 0, 10, 0);
        foreach (var button in ((StackPanel)_capsule.Children[1]).Children.OfType<Button>())
        {
            button.VerticalAlignment = VerticalAlignment.Center;
        }

        Children.Add(_capsule);
    }

    /// <summary>Gets or sets what Previous does.</summary>
    public Action? Previous { get; set; }

    /// <summary>Gets or sets what Next does.</summary>
    public Action? Next { get; set; }

    /// <summary>Gets or sets what Play / Pause does.</summary>
    public Action? TogglePlay { get; set; }

    /// <summary>Gets or sets what Index Sheet does.</summary>
    public Action? ToggleIndexSheet { get; set; }

    /// <summary>Gets or sets what Actual Size / Fit to Screen does.</summary>
    public Action? ToggleActualSize { get; set; }

    /// <summary>Gets or sets what the Open button does.</summary>
    public Action? OpenFile { get; set; }

    /// <summary>Gets or sets what Exit Full Screen does.</summary>
    public Action? ExitFullScreen { get; set; }

    /// <summary>Gets or sets what Close does.</summary>
    public Action? Close { get; set; }

    /// <summary>Gets a value indicating whether the controls are visible.</summary>
    public bool IsShown => Visibility == Visibility.Visible;

    /// <summary>Gets the glass of the controls.</summary>
    public GlassCapsule Capsule => _capsule;

    /// <summary>Shows or hides the controls.</summary>
    /// <param name="isShown">Whether they are visible.</param>
    public void Show(bool isShown)
    {
        if (isShown != IsShown)
        {
            Visibility = Ui.Visible(isShown);
            _capsule.Visibility = Ui.Visible(isShown); // the glass follows the capsule itself
        }
    }

    /// <summary>Changes the text of the Open button.</summary>
    /// <param name="text">The text.</param>
    public void SetOpenText(string text)
    {
        _openText.Text = text;
        AutomationProperties.SetName(_open, text);
    }

    /// <summary>Shows only the controls that mean something for the file.</summary>
    /// <param name="selection">The files.</param>
    /// <param name="isPlaying">Whether the slide show runs.</param>
    /// <param name="hasIndexSheet">Whether the index sheet covers the file.</param>
    /// <param name="viewer">The viewer.</param>
    public void Update(QuickLookSelection? selection, bool isPlaying, bool hasIndexSheet, QuickLookViewer? viewer)
    {
        // With one file, Previous and Next go through its folder, as the arrow keys do.
        var hasSeveral = selection is { HasSeveral: true };
        _play.Visibility = _index.Visibility = Ui.Visible(hasSeveral);
        _previous.IsEnabled = !hasIndexSheet && (!hasSeveral || selection is { CanGoBack: true });
        _next.IsEnabled = !hasIndexSheet && (!hasSeveral || selection is { CanGoForward: true });
        _playIcon.Glyph = isPlaying ? "\uE769" : "\uE768";
        QuickLookPeekWindow.Name(_play, isPlaying ? "Pause Slideshow" : "Play Slideshow");
        _size.Visibility = Ui.Visible(viewer is { CanZoom: true });
        var isActual = viewer is { IsActualSize: true };
        _sizeIcon.Glyph = isActual ? "\uE9A6" : "\uE71E";
        QuickLookPeekWindow.Name(_size, isActual ? "Fit to Screen" : "Actual Size");
    }
}
