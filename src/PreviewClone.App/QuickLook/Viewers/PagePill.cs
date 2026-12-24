using System.Globalization;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>"Page 2 of 14", floating at the bottom. It disappears a while after the last scrolling.</summary>
internal sealed partial class PagePill : Grid
{
    private static readonly TimeSpan s_time = TimeSpan.FromSeconds(2.5);
    private readonly TextBlock _text = new() { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly GlassCapsule _capsule;
    private readonly DispatcherQueueTimer _timer;

    /// <summary>Initializes a new instance of the <see cref="PagePill"/> class.</summary>
    public PagePill()
    {
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Bottom;
        Margin = new Thickness(0, 0, 0, 18);
        IsHitTestVisible = false;
        _capsule = new GlassCapsule { Height = 30, CornerRadius = new CornerRadius(15), Padding = new Thickness(14, 0, 14, 0), Children = { _text } };
        Children.Add(_capsule);
        Visibility = Visibility.Collapsed;
        _timer = UiThread.CreateTimer(this, s_time, isRepeating: false, static pill => pill.SetVisible(false));
        Unloaded += (_, _) => _timer.Stop();
    }

    /// <summary>Gets the text.</summary>
    public string Text => _text.Text;

    /// <summary>Gets the glass.</summary>
    public GlassCapsule Capsule => _capsule;

    /// <summary>Shows a page number. A document with one page has none.</summary>
    /// <param name="name">Page or Slide.</param>
    /// <param name="number">The number, from 1.</param>
    /// <param name="count">How many there are.</param>
    /// <param name="hasMore">Whether there are more that are not counted yet.</param>
    public void Show(string name, int number, int count, bool hasMore = false)
    {
        _text.Text = string.Create(CultureInfo.CurrentCulture, $"{name} {number} of {count}{(hasMore ? "+" : string.Empty)}");
        SetVisible(count > 1);
        _timer.Stop();
        if (count > 1)
        {
            _timer.Start();
        }
    }

    /// <summary>Hides it.</summary>
    public void Hide()
    {
        _timer.Stop();
        SetVisible(false);
    }

    private void SetVisible(bool isVisible)
    {
        Visibility = Ui.Visible(isVisible);
        _capsule.Visibility = Ui.Visible(isVisible);
    }
}
