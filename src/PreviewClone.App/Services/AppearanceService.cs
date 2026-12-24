using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.Win32;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.Core.Abstractions.Preferences;

namespace PreviewClone.App.Services;

/// <summary>
/// Makes the windows light or dark (Settings › General › Appearance, or like Windows) and gives them the matching logo. The
/// theme is set on the root element of each window, which can change at any time; the theme of the application cannot.
/// </summary>
/// <remarks>
/// Windows has two modes, which the user can choose separately: the one for apps, and the one of the taskbar. The taskbar icon
/// follows the second.
/// </remarks>
internal sealed class AppearanceService : IDisposable
{
    private const string PersonalizeKey = @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize";

    private readonly IPreferencesStore _preferences;
    private readonly ILogger<AppearanceService> _logger;
    private readonly List<AttachedWindow> _windows = [];
    private readonly RegistryKey? _key;
    private readonly AutoResetEvent _keyChanged = new(false);
    private RegisteredWaitHandle? _wait;

    /// <summary>Initializes a new instance of the <see cref="AppearanceService"/> class.</summary>
    /// <param name="preferences">The preferences.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="modeKey">The key below HKEY_CURRENT_USER with the modes of Windows; another one in tests.</param>
    public AppearanceService(IPreferencesStore preferences, ILogger<AppearanceService> logger, string? modeKey = null)
    {
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _preferences.Changed += OnPreferencesChanged;
        try
        {
            _key = Registry.CurrentUser.OpenSubKey(modeKey ?? PersonalizeKey);
            Watch();
            _wait = ThreadPool.RegisterWaitForSingleObject(_keyChanged, (_, _) => OnModeChanged(), null, Timeout.Infinite, executeOnlyOnce: false);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            _logger.LogInformation(ex, "The mode of the taskbar cannot be read; its icon is the light logo.");
        }
    }

    /// <summary>Gets a value indicating whether the App is dark.</summary>
    public bool IsDark => Theme switch
    {
        ElementTheme.Dark => true,
        ElementTheme.Light => false,
        _ when _windows.Count > 0 => _windows[0].Root.ActualTheme == ElementTheme.Dark,
        _ => Application.Current.RequestedTheme == ApplicationTheme.Dark,
    };

    private ElementTheme Theme => App.ForcedTheme ?? _preferences.Current.Appearance switch
    {
        AppAppearance.Light => ElementTheme.Light,
        AppAppearance.Dark => ElementTheme.Dark,
        _ => ElementTheme.Default,
    };

    // Without the value, Windows 11 is light.
    private bool IsTaskbarDark => _key?.GetValue("SystemUsesLightTheme") is 0;

    /// <summary>Gives a window its theme, title bar and icons, now and whenever they change, until it closes.</summary>
    /// <param name="window">The window.</param>
    /// <param name="root">Its root element.</param>
    public void Attach(Window window, FrameworkElement root)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(root);
        var attached = new AttachedWindow(window, root, WinRT.Interop.WindowNative.GetWindowHandle(window));
        root.RequestedTheme = Theme;
        root.ActualThemeChanged += (_, _) => Update(attached);
        root.Loaded += (_, _) =>
        {
            root.XamlRoot.Changed += (_, _) => Update(attached); // another scale needs another size
            Update(attached);
        };
        window.Closed += (_, _) => _windows.Remove(attached);
        _windows.Add(attached);
        Update(attached);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _preferences.Changed -= OnPreferencesChanged;
        _wait?.Unregister(null);
        _wait = null;
        _key?.Dispose();
        _keyChanged.Dispose();
    }

    private void Update(AttachedWindow attached)
    {
        var isDark = attached.Root.ActualTheme == ElementTheme.Dark;
        var state = (IsDark: isDark, IsTaskbarDark, Dpi: NativeMethods.GetDpiForWindow(attached.Hwnd));
        if (attached.State == state || !_windows.Contains(attached))
        {
            return;
        }

        attached.State = state;
        AppIcon.Apply(attached.Hwnd, isDark, state.IsTaskbarDark, _logger);
        attached.Window.AppWindow.TitleBar.PreferredTheme = isDark ? TitleBarTheme.Dark : TitleBarTheme.Light;
        _logger.LogDebug("Appearance of “{Window}”: app {App}, taskbar {Taskbar}, {Dpi} dpi.", attached.Window.Title, isDark ? "dark" : "light", state.IsTaskbarDark ? "dark" : "light", state.Dpi);
    }

    private void OnPreferencesChanged(object? sender, PreviewPreferences e) => UiThread.Post(() =>
    {
        foreach (var attached in _windows.ToArray())
        {
            if (attached.Root.RequestedTheme != Theme)
            {
                attached.Root.RequestedTheme = Theme;
            }
        }
    });

    private void OnModeChanged()
    {
        Watch();
        UiThread.Post(() =>
        {
            foreach (var attached in _windows.ToArray())
            {
                Update(attached);
            }
        });
    }

    /// <summary>Asks Windows to signal the next change of the key; each signal ends the request.</summary>
    private void Watch()
    {
        if (_key is null)
        {
            return;
        }

        try
        {
            var error = NativeMethods.RegNotifyChangeKeyValue(_key.Handle, false, NativeMethods.NotifyLastSet | NativeMethods.NotifyThreadAgnostic, _keyChanged.SafeWaitHandle, true);
            if (error != 0)
            {
                _logger.LogInformation("Changes of the taskbar's mode are not signalled (error {Error}).", error);
            }
        }
        catch (ObjectDisposedException)
        {
            // The App is closing.
        }
    }

    private sealed class AttachedWindow(Window window, FrameworkElement root, nint hwnd)
    {
        public Window Window { get; } = window;

        public FrameworkElement Root { get; } = root;

        public nint Hwnd { get; } = hwnd;

        /// <summary>Gets or sets what the window shows now.</summary>
        public (bool IsDark, bool IsTaskbarDark, uint Dpi)? State { get; set; }
    }
}
