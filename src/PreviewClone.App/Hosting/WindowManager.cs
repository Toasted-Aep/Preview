using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Session;

namespace PreviewClone.App.Hosting;

/// <summary>Creates shell windows and tracks one <see cref="WindowSession"/> per window.</summary>
internal sealed class WindowManager
{
    private readonly IServiceProvider _services;
    private readonly IPreferencesStore _preferences;
    private readonly ILogger<WindowManager> _logger;
    private readonly List<MainWindow> _windows = [];

    /// <summary>Initializes a new instance of the <see cref="WindowManager"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="preferences">The preferences store.</param>
    /// <param name="logger">The logger.</param>
    public WindowManager(IServiceProvider services, IPreferencesStore preferences, ILogger<WindowManager> logger)
    {
        _services = services;
        _preferences = preferences;
        _logger = logger;
    }

    /// <summary>Gets the open windows.</summary>
    public IReadOnlyList<MainWindow> Windows => _windows;

    /// <summary>Raised when the last window was closed, Settings included.</summary>
    public event EventHandler? LastWindowClosed;

    /// <summary>Gets the Settings window while it is open. There is one for all windows, and it can outlive them.</summary>
    public Views.SettingsWindow? Settings { get; private set; }

    /// <summary>Gets a value indicating whether the user sees anything of the App besides Quick Look.</summary>
    public bool HasWindows => _windows.Count > 0 || Settings is not null;

    /// <summary>Gets the sessions of the open windows.</summary>
    public IEnumerable<WindowSession> Sessions => _windows.Select(w => w.ViewModel.Session);

    /// <summary>Creates and activates a new empty window.</summary>
    /// <returns>The window.</returns>
    public MainWindow CreateWindow()
    {
        var window = new MainWindow(_services, new WindowSession());
        window.Closed += (_, _) =>
        {
            _windows.Remove(window);
            OnClosed();
        };
        _windows.Add(window);
        window.Activate();
        _logger.LogInformation("Opened window {WindowId}.", window.ViewModel.Session.WindowId);
        return window;
    }

    /// <summary>Shows Settings.</summary>
    /// <returns>The window.</returns>
    public Views.SettingsWindow ShowSettings()
    {
        if (Settings is null)
        {
            Settings = new Views.SettingsWindow(_preferences, _services.GetRequiredService<ILogger<Views.SettingsWindow>>(), _services.GetRequiredService<Services.ShellStateStore>(), _services.GetService<Ai.AiShell>());
            Settings.Closed += (_, _) =>
            {
                Settings = null;
                OnClosed();
            };
        }

        Settings.Activate();
        return Settings;
    }

    private void OnClosed()
    {
        if (!HasWindows)
        {
            LastWindowClosed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Opens the startup window(s): an empty welcome window without files; several files go into one grouped window when
    /// <see cref="PreviewPreferences.ImageOpenPolicy"/> is <see cref="OpenGroupingPolicy.GroupInOneWindow"/>, else one window each.
    /// </summary>
    /// <param name="files">The command-line files.</param>
    /// <returns>A task completing when the files were opened.</returns>
    /// <param name="switches">Screenshot-test switches applied to the first window.</param>
    public async Task OpenStartupAsync(IReadOnlyList<string> files, IReadOnlyDictionary<string, string>? switches = null)
    {
        ArgumentNullException.ThrowIfNull(files);
        if (files.Count == 0)
        {
            CreateWindow().ApplyStartupSwitches(switches);
            return;
        }

        if (files.Count == 1 || _preferences.Current.ImageOpenPolicy == OpenGroupingPolicy.GroupInOneWindow)
        {
            var window = CreateWindow();
            await window.OpenFilesAsync(files, groupImages: true);
            window.ApplyStartupSwitches(switches);
            return;
        }

        foreach (var file in files)
        {
            var window = CreateWindow();
            await window.OpenFilesAsync([file], groupImages: false);
        }
    }

    /// <summary>Finds the window that has a file open.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The window, or <see langword="null"/>.</returns>
    public MainWindow? FindWindow(string path) => _windows.FirstOrDefault(w => w.ViewModel.Session.AllDocuments.Any(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase)));

    /// <summary>Opens the files of a further start of the App. Files that are open already come to the front.</summary>
    /// <param name="files">The files; without any, the App itself was started.</param>
    /// <returns>A task completing when the files were opened.</returns>
    public async Task OpenActivationAsync(IReadOnlyList<string> files)
    {
        ArgumentNullException.ThrowIfNull(files);
        var remaining = new List<string>();
        foreach (var file in files)
        {
            if (FindWindow(file) is { } owner)
            {
                BringToFront(owner);
                await owner.OpenFilesAsync([file], groupImages: false); // selects its tab
            }
            else
            {
                remaining.Add(file);
            }
        }

        if (files.Count == 0 && _windows.Count > 0)
        {
            BringToFront(_windows[^1]);
        }
        else if (remaining.Count > 0 && _windows.FirstOrDefault(w => !w.ViewModel.Session.AllDocuments.Any()) is { } empty)
        {
            BringToFront(empty); // the welcome window is there for this
            await empty.OpenFilesAsync(remaining, groupImages: _preferences.Current.ImageOpenPolicy == OpenGroupingPolicy.GroupInOneWindow);
        }
        else if (remaining.Count > 0 || files.Count == 0)
        {
            await OpenStartupAsync(remaining);
            BringToFront(_windows[^1]);
        }
    }

    /// <summary>Opens a window for documents that are open already, for example in Quick Look. Nothing is read again.</summary>
    /// <param name="group">The documents.</param>
    /// <param name="view">What was visible of the active one, or <see langword="null"/>.</param>
    /// <returns>The window.</returns>
    public MainWindow Adopt(PreviewClone.Core.Session.DocumentGroup group, Canvas.CanvasView? view)
    {
        var window = _windows.FirstOrDefault(w => !w.ViewModel.Session.AllDocuments.Any()) ?? CreateWindow();
        window.Adopt(group, view);
        BringToFront(window);
        return window;
    }

    /// <summary>Closes all windows, asking about unsaved changes.</summary>
    /// <returns><see langword="false"/> when the user wants to keep one of them.</returns>
    public async Task<bool> CloseAllAsync()
    {
        // While one window asks, the user can close another one, or open one more.
        var asked = new HashSet<MainWindow>();
        while (_windows.FirstOrDefault(asked.Add) is { } window)
        {
            BringToFront(window);
            if (!await window.RequestCloseAsync())
            {
                return false;
            }
        }

        return true;
    }

    private static void BringToFront(MainWindow window)
    {
        if (window.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized } presenter)
        {
            presenter.Restore();
        }

        window.Activate();
        Interop.NativeMethods.SetForegroundWindow(window.Hwnd);
    }
}
