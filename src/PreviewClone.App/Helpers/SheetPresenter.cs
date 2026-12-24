using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;

namespace PreviewClone.App.Helpers;

/// <summary>
/// Presents a <see cref="ContentDialog"/> as a macOS-style sheet (VISUAL-SPEC §8): it slides down from under the toolbar
/// row at the top centre of the window, with a 12 DIP corner radius and 20 DIP padding. Sheets of one window are queued
/// because WinUI allows a single open <see cref="ContentDialog"/> per XAML root.
/// </summary>
internal static class SheetPresenter
{
    /// <summary>The distance of the sheet from the top of the window (below the 52 DIP toolbar row).</summary>
    public const double TopOffset = 56;

    private static readonly ConditionalWeakTable<XamlRoot, SemaphoreSlim> Gates = new();

    /// <summary>Shows <paramref name="dialog"/> as a sheet on <paramref name="root"/>.</summary>
    /// <param name="dialog">The dialog.</param>
    /// <param name="root">The XAML root of the owning window.</param>
    /// <returns>The dialog result.</returns>
    public static async Task<ContentDialogResult> ShowSheetAsync(this ContentDialog dialog, XamlRoot root)
    {
        ArgumentNullException.ThrowIfNull(dialog);
        return await ShowSheetAsync(root, () => dialog) ?? ContentDialogResult.None;
    }

    /// <summary>
    /// Shows a sheet that is created when its turn comes: what it would ask can be out of date after the sheets before it.
    /// </summary>
    /// <param name="root">The XAML root of the owning window.</param>
    /// <param name="create">Creates the dialog, or returns <see langword="null"/> when it is not needed any more.</param>
    /// <returns>The dialog result, or <see langword="null"/> when nothing was shown.</returns>
    public static async Task<ContentDialogResult?> ShowSheetAsync(XamlRoot root, Func<ContentDialog?> create)
    {
        ArgumentNullException.ThrowIfNull(root);
        ArgumentNullException.ThrowIfNull(create);
        var gate = Gates.GetValue(root, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync();
        try
        {
            if (create() is not { } dialog)
            {
                return null;
            }

            dialog.XamlRoot = root;
            dialog.CornerRadius = new CornerRadius(12);
            dialog.Padding = new Thickness(20);
            if (dialog.DefaultButton == ContentDialogButton.None && !string.IsNullOrEmpty(dialog.PrimaryButtonText as string))
            {
                dialog.DefaultButton = ContentDialogButton.Primary;
            }

            // A dialog lies outside the window's root element, so it does not take over the theme set there.
            var content = root.Content as FrameworkElement;
            void OnThemeChanged(FrameworkElement sender, object args) => dialog.RequestedTheme = sender.ActualTheme;
            if (content is not null)
            {
                dialog.RequestedTheme = content.ActualTheme;
                content.ActualThemeChanged += OnThemeChanged;
            }

            dialog.Opened += OnOpened;
            try
            {
                return await dialog.ShowAsync();
            }
            finally
            {
                dialog.Opened -= OnOpened;
                if (content is not null)
                {
                    content.ActualThemeChanged -= OnThemeChanged;
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static void OnOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        if (Place(sender))
        {
            return;
        }

        // Opened can come before the first layout pass has applied the dialog's template: place the sheet as soon as it exists.
        void OnLayoutUpdated(object? layoutSender, object layoutArgs)
        {
            if (Place(sender))
            {
                Stop();
            }
        }

        void OnClosed(ContentDialog dialog, ContentDialogClosedEventArgs closedArgs) => Stop();

        void Stop()
        {
            sender.LayoutUpdated -= OnLayoutUpdated;
            sender.Closed -= OnClosed;
        }

        sender.LayoutUpdated += OnLayoutUpdated;
        sender.Closed += OnClosed;
        sender.InvalidateMeasure();
    }

    /// <summary>Moves the sheet under the toolbar row and slides it in.</summary>
    /// <returns><see langword="false"/> while the dialog has no template yet.</returns>
    private static bool Place(ContentDialog dialog)
    {
        if (VisualTreeSearch.FindDescendant<FrameworkElement>(dialog, "BackgroundElement") is not { } sheet)
        {
            return false;
        }

        sheet.VerticalAlignment = VerticalAlignment.Top;
        sheet.Margin = new Thickness(0, TopOffset, 0, 0);
        var translate = new TranslateTransform { Y = -24 };
        sheet.RenderTransform = translate;
        var slide = new DoubleAnimation
        {
            From = -24,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(150)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(slide, translate);
        Storyboard.SetTargetProperty(slide, "Y");
        var storyboard = new Storyboard();
        storyboard.Children.Add(slide);
        storyboard.Begin();
        return true;
    }
}

/// <summary>Visual-tree search helpers.</summary>
internal static class VisualTreeSearch
{
    /// <summary>Finds the first descendant of type <typeparamref name="T"/> (optionally with the given name).</summary>
    /// <typeparam name="T">The element type.</typeparam>
    /// <param name="root">The root.</param>
    /// <param name="name">The x:Name to match, or <see langword="null"/>.</param>
    /// <returns>The element, or <see langword="null"/>.</returns>
    public static T? FindDescendant<T>(DependencyObject root, string? name = null)
        where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match && (name is null || (child is FrameworkElement fe && fe.Name == name)))
            {
                return match;
            }

            if (FindDescendant<T>(child, name) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
