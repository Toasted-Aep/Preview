using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;

namespace PreviewClone.App.Services;

/// <summary>
/// The App's logo, light and dark. A window has two icons: Windows shows the small one in the title bar and the big one in the
/// taskbar and Alt+Tab, so each can match what it lies on. The executable has only one, the light logo (<c>ApplicationIcon</c>).
/// The files are made by tools/PreviewClone.LogoGen.
/// </summary>
internal static class AppIcon
{
    private const int SmallWidth = 49; // SM_CXSMICON
    private const int BigWidth = 11; // SM_CXICON
    private static readonly string s_folder = Path.Combine(AppContext.BaseDirectory, "Assets");
    private static readonly Dictionary<(bool IsDark, int Size), nint> s_icons = [];

    /// <summary>Gives a window its icons. Call on the UI thread, again after a theme or the scale of the screen has changed.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="isTitleBarDark">Whether the title bar is dark.</param>
    /// <param name="isTaskbarDark">Whether the taskbar is dark.</param>
    /// <param name="logger">Gets a warning when a file is missing; the window keeps the icon it has.</param>
    public static void Apply(nint hwnd, bool isTitleBarDark, bool isTaskbarDark, ILogger logger)
    {
        var dpi = NativeMethods.GetDpiForWindow(hwnd);
        Set(NativeMethods.IconSmall, isTitleBarDark, NativeMethods.GetSystemMetricsForDpi(SmallWidth, dpi));
        Set(NativeMethods.IconBig, isTaskbarDark, NativeMethods.GetSystemMetricsForDpi(BigWidth, dpi));

        void Set(nint kind, bool isDark, int size)
        {
            // Windows of one size share an icon, and it is never destroyed: the taskbar may still draw it.
            if (!s_icons.TryGetValue((isDark, size), out var icon))
            {
                var file = Path.Combine(s_folder, isDark ? "AppIconDark.ico" : "AppIcon.ico");
                icon = NativeMethods.LoadImage(0, file, NativeMethods.ImageIcon, size, size, NativeMethods.LoadFromFile);
                if (icon == 0)
                {
                    logger.LogWarning("The window icon {File} could not be loaded (error {Error}).", file, Marshal.GetLastPInvokeError());
                    return;
                }

                s_icons.Add((isDark, size), icon);
            }

            _ = NativeMethods.SendMessage(hwnd, NativeMethods.WmSetIcon, kind, icon);
        }
    }

    /// <summary>Creates an element that shows the logo for its theme, and changes with it.</summary>
    /// <param name="size">The width and height in DIP.</param>
    /// <returns>The element.</returns>
    public static Image CreateLogo(int size)
    {
        var image = new Image { Width = size, Height = size };
        image.FollowTheme(() => image.Source = new BitmapImage
        {
            DecodePixelType = DecodePixelType.Logical,
            DecodePixelWidth = size,
            UriSource = new Uri(Path.Combine(s_folder, ThemeResources.IsDark(image) && !ThemeResources.IsHighContrast ? "AppLogoDark.png" : "AppLogo.png")),
        });
        return image;
    }
}
