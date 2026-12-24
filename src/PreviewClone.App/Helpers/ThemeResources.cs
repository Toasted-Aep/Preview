using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Annotations;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace PreviewClone.App.Helpers;

/// <summary>
/// Theme-aware resource lookup for code-behind. <c>Application.Resources[key]</c> resolves theme dictionaries with the
/// application theme, not the element's <see cref="FrameworkElement.ActualTheme"/>; this helper uses the element theme
/// (and the HighContrast dictionary when high contrast is on).
/// </summary>
internal static class ThemeResources
{
    private static readonly AccessibilitySettings Accessibility = new();

    /// <summary>Gets a value indicating whether a high-contrast theme is active.</summary>
    public static bool IsHighContrast
    {
        get
        {
            try
            {
                return Accessibility.HighContrast;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                return false;
            }
        }
    }

    /// <summary>Looks up <paramref name="key"/> for the theme of <paramref name="element"/>.</summary>
    /// <param name="element">The element whose theme applies, or <see langword="null"/> for the app theme.</param>
    /// <param name="key">The resource key.</param>
    /// <returns>The resource, or <see langword="null"/>.</returns>
    public static object? Lookup(FrameworkElement? element, string key)
    {
        var resources = Application.Current.Resources;
        var themeKey = IsHighContrast ? "HighContrast" : IsDark(element) ? "Dark" : "Light";
        if (resources.ThemeDictionaries.TryGetValue(themeKey, out var dictionary)
            && dictionary is ResourceDictionary themed
            && themed.TryGetValue(key, out var value))
        {
            return value;
        }

        if (themeKey == "Light" && resources.ThemeDictionaries.TryGetValue("Default", out var fallback)
            && fallback is ResourceDictionary defaults && defaults.TryGetValue(key, out var defaultValue))
        {
            return defaultValue;
        }

        return resources.TryGetValue(key, out var plain) ? plain : null;
    }

    /// <summary>Looks up a brush.</summary>
    /// <param name="element">The element whose theme applies.</param>
    /// <param name="key">The key.</param>
    /// <returns>The brush, or <see langword="null"/>.</returns>
    public static Brush? Brush(FrameworkElement? element, string key) => Lookup(element, key) switch
    {
        Brush b => b,
        Color c => new SolidColorBrush(c),
        _ => null,
    };

    /// <summary>Looks up a colour (or the colour of a solid brush).</summary>
    /// <param name="element">The element whose theme applies.</param>
    /// <param name="key">The key.</param>
    /// <param name="fallback">The colour when the key is missing.</param>
    /// <returns>The colour.</returns>
    public static Color Color(FrameworkElement? element, string key, Color fallback) => Lookup(element, key) switch
    {
        Color c => c,
        SolidColorBrush b => b.Color,
        _ => fallback,
    };

    /// <summary>
    /// Returns whether <paramref name="element"/> renders in the dark theme. An element that is not in a window yet does not know:
    /// it will have the theme of the App (Settings › General › Appearance), not that of Windows.
    /// </summary>
    /// <param name="element">The element, or <see langword="null"/> for the App.</param>
    /// <returns><see langword="true"/> for dark.</returns>
    public static bool IsDark(FrameworkElement? element)
        => element switch
        {
            { RequestedTheme: not ElementTheme.Default } => element.RequestedTheme == ElementTheme.Dark,
            { IsLoaded: true } => element.ActualTheme == ElementTheme.Dark,
            _ => App.Current.Services.GetRequiredService<AppearanceService>().IsDark,
        };

    /// <summary>
    /// Runs something that depends on the theme of an element: now, when the element comes into a window, and whenever the theme
    /// changes. Values set from code do not follow the theme by themselves.
    /// </summary>
    /// <param name="element">The element.</param>
    /// <param name="apply">Sets the values.</param>
    public static void FollowTheme(this FrameworkElement element, Action apply)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(apply);
        var isDark = IsDark(element);
        element.Loaded += (_, _) => Check();
        element.ActualThemeChanged += (_, _) => Check();
        apply();

        void Check()
        {
            if (isDark != IsDark(element))
            {
                isDark = !isDark;
                apply();
            }
        }
    }

    /// <summary>Gives a text a brush of the theme, now and whenever the theme changes.</summary>
    /// <param name="text">The text.</param>
    /// <param name="key">The key of the brush.</param>
    /// <returns><paramref name="text"/>.</returns>
    public static TextBlock WithBrush(this TextBlock text, string key)
    {
        text.FollowTheme(() => text.Foreground = Brush(text, key));
        return text;
    }

    /// <summary>Gives a line or area a brush of the theme, now and whenever the theme changes.</summary>
    /// <param name="border">The line or area.</param>
    /// <param name="key">The key of the brush.</param>
    /// <returns><paramref name="border"/>.</returns>
    public static Border WithBrush(this Border border, string key)
    {
        border.FollowTheme(() => border.Background = Brush(border, key));
        return border;
    }

    /// <summary>Converts a Core colour to a WinUI colour.</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The converted colour.</returns>
    public static Color ToColor(this ColorRgba color) => ColorHelper.FromArgb(color.A, color.R, color.G, color.B);

    /// <summary>Converts a WinUI colour to a Core colour.</summary>
    /// <param name="color">The colour.</param>
    /// <returns>The converted colour.</returns>
    public static ColorRgba ToColorRgba(this Color color) => new(color.R, color.G, color.B, color.A);
}
