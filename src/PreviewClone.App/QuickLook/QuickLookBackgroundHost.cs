using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using PreviewClone.App.Canvas;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Interop;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.QuickLook;
using PreviewClone.Core.Session;
using PreviewClone.QuickLook.Host;
using PreviewClone.QuickLook.Input;
using PreviewClone.QuickLook.Shell;
using PreviewClone.Vision;

namespace PreviewClone.App.QuickLook;

/// <summary>What the Quick Look window asks of its host.</summary>
internal interface IQuickLookOwner
{
    /// <summary>The window shows something else, or an editing mode began or ended.</summary>
    /// <param name="state">The new state.</param>
    void OnStateChanged(QuickLookState state);

    /// <summary>Selects another file in Explorer; the window then follows the selection.</summary>
    /// <param name="steps">How many files forward; negative for back.</param>
    void MoveInExplorer(int steps);

    /// <summary>Opens the documents in a full window.</summary>
    /// <param name="group">The documents.</param>
    /// <param name="view">What was visible.</param>
    /// <param name="isMarkedUp">Whether the user was marking the document up.</param>
    void Promote(DocumentGroup group, CanvasView? view, bool isMarkedUp);

    /// <summary>Returns whether a full window has a file open.</summary>
    /// <param name="path">The file.</param>
    /// <returns><see langword="true"/> if so.</returns>
    bool IsOpenInPreview(string path);

    /// <summary>Opens a file in a full window, or shows the window that has it open.</summary>
    /// <param name="path">The file.</param>
    void OpenInPreview(string path);
}

/// <summary>
/// Quick Look in the background: an invisible message window, the keyboard hook, and one Quick Look window that is prepared before
/// it is needed. It keeps the App alive after its last window was closed, without a taskbar button or a tray icon.
/// </summary>
internal sealed class QuickLookBackgroundHost : IQuickLookOwner, IDisposable
{
    private const uint TriggerMessage = MessageWindow.FirstMessage + 1;
    private const string WindowClass = "PreviewClone.QuickLookHost";
    private static readonly TimeSpan s_readLimit = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan s_idle = TimeSpan.FromSeconds(3);
    private readonly IServiceProvider _services;
    private readonly IPreferencesStore _preferences;
    private readonly WindowManager _windows;
    private readonly ILogger<QuickLookBackgroundHost> _logger;
    private readonly ConcurrentQueue<Action> _pressed = [];
    private MessageWindow? _message;
    private QuickLookInputHookService? _hook;
    private TypingGuard? _typing;
    private ExplorerSelectionReader? _explorer;
    private ForegroundInspector? _inspector;
    private ForegroundWatcher? _foreground;
    private QuickLookPeekWindow? _window;
    private DispatcherQueueTimer? _idleTimer;
    private ForegroundTarget _target;
    private volatile QuickLookState _state = new(QuickLookPresentation.Closed);
    private HashSet<string> _excluded = [];
    private bool _isAllowed;
    private bool _isFixedSelection;
    private bool _isStopping;

    /// <summary>Initializes a new instance of the <see cref="QuickLookBackgroundHost"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="preferences">The preferences.</param>
    /// <param name="windows">The full windows.</param>
    /// <param name="logger">The logger.</param>
    public QuickLookBackgroundHost(IServiceProvider services, IPreferencesStore preferences, WindowManager windows, ILogger<QuickLookBackgroundHost> logger)
    {
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _preferences = preferences ?? throw new ArgumentNullException(nameof(preferences));
        _windows = windows ?? throw new ArgumentNullException(nameof(windows));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>Raised when Quick Look was switched off.</summary>
    public event EventHandler? Stopped;

    /// <summary>Gets a value indicating whether Quick Look waits for its keys, and keeps the App alive.</summary>
    public bool IsRunning => _message is not null;

    /// <summary>Lets Quick Look run whenever the preferences say so. Without this call it never does.</summary>
    public void Allow()
    {
        _isAllowed = true;
        _preferences.Changed += OnPreferencesChanged;
        Apply(_preferences.Current);
    }

    /// <inheritdoc />
    public void OnStateChanged(QuickLookState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var isClosed = state.Presentation == QuickLookPresentation.Closed;
        _state = state with { Target = isClosed ? default : _target };
        if (isClosed)
        {
            _explorer?.Watch(null);
            _foreground?.Dispose();
            _foreground = null;
            StartIdleTimer();
        }

        if (!state.IsEditing && IsRunning && !_preferences.Current.QuickLookEnabled)
        {
            UiThread.Post(() => Apply(_preferences.Current)); // it was switched off while the user was still drawing
        }
    }

    /// <summary>Asks before unfinished changes in Quick Look are lost, and closes it.</summary>
    /// <returns><see langword="false"/> when the user wants to go on editing.</returns>
    public Task<bool> RequestCloseAsync() => _window?.RequestCloseAsync() ?? Task.FromResult(true);

    /// <inheritdoc />
    public void MoveInExplorer(int steps) => UiThread.Run(async () =>
    {
        if (_explorer is { } explorer && _target.Kind != TargetKind.None)
        {
            await explorer.MoveAsync(_target, steps); // the change of the selection does the rest
        }
    });

    /// <inheritdoc />
    public void Promote(DocumentGroup group, CanvasView? view, bool isMarkedUp) => _windows.Adopt(group, view).ViewModel.IsMarkupToolbarOpen |= isMarkedUp;

    /// <inheritdoc />
    public bool IsOpenInPreview(string path) => _windows.FindWindow(path) is not null;

    /// <inheritdoc />
    public void OpenInPreview(string path) => UiThread.Run(() => _windows.OpenActivationAsync([path]));

    /// <summary>Runs a command of an automated check.</summary>
    /// <param name="command">The command: <c>open|full &lt;files&gt;</c>, <c>explorer|explorerfull</c>, <c>key &lt;name&gt;</c>, <c>state</c>, …</param>
    /// <returns>The state after it, as JSON.</returns>
    public Task<string> RunCommandAsync(string command)
    {
        var result = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        UiThread.Post(() => UiThread.Run(async () =>
        {
            try
            {
                result.SetResult(await RunOnUiThreadAsync(command));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                result.SetResult(ex.ToString());
            }
        }));
        return result.Task;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _isAllowed = false;
        _preferences.Changed -= OnPreferencesChanged;
        Stop();
    }

    private void OnPreferencesChanged(object? sender, PreviewPreferences e) => UiThread.Post(() => Apply(e));

    private void Apply(PreviewPreferences preferences)
    {
        _excluded = preferences.QuickLookExcludedPrograms.Select(p => Path.GetFileNameWithoutExtension(p)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (_isAllowed && preferences.QuickLookEnabled && !IsRunning)
        {
            Start();
        }
        else if (preferences.QuickLookEnabled && _hook is { IsRunning: false } hook)
        {
            hook.Start(); // on again before the window was closed
        }
        else if (!preferences.QuickLookEnabled && IsRunning)
        {
            _hook?.Stop(); // the keys belong to Explorer again at once
            UiThread.Run(StopAsync);
        }
    }

    /// <summary>Ends Quick Look as soon as nothing gets lost.</summary>
    private async Task StopAsync()
    {
        if (_isStopping)
        {
            return;
        }

        _isStopping = true;
        try
        {
            if (!await RequestCloseAsync())
            {
                return; // the user goes on drawing; it ends with the drawing
            }
        }
        finally
        {
            _isStopping = false;
        }

        if (!_preferences.Current.QuickLookEnabled && IsRunning)
        {
            Stop();
            Stopped?.Invoke(this, EventArgs.Empty);
        }
    }

    private void Start()
    {
        _message = new MessageWindow(WindowClass, _ => UiThread.Guard(OnPressed));
        _inspector = new ForegroundInspector(name => _excluded.Contains(Path.GetFileNameWithoutExtension(name)));
        _typing = new TypingGuard(_logger);
        _explorer = new ExplorerSelectionReader(_logger);
        _explorer.SelectionChanged += (_, _) => UiThread.Post(OnSelectionChanged);
        _hook = new QuickLookInputHookService(_inspector, _typing, () => _state, _logger);
        _hook.Triggered += OnTriggered;
        _hook.WindowKeyPressed += OnWindowKey;
        _windows.LastWindowClosed += OnLastWindowClosed;
        try
        {
            _hook.Start();
            _logger.LogInformation("Quick Look is ready{Restart}.", CrashRestart.Enable(App.Current.Options) ? "; Windows starts it again after a crash" : string.Empty);
        }
        catch (Win32Exception ex)
        {
            // Another program or a policy forbids it. The rest of the App works, and Quick Look stays off without staying in memory.
            _logger.LogError(ex, "Windows refused the keyboard hook; Quick Look is off.");
            Stop();
            return;
        }

        UiThread.Post(
            () =>
            {
                var folder = Path.Combine(AppContext.BaseDirectory, "QuickLook", "Rehearsal");
                Prepare(_windows.HasWindows
                    ? []
                    : [Path.Combine(AppContext.BaseDirectory, "Assets", "AppLogo.png"), Path.Combine(folder, "page.pdf"), Path.Combine(folder, "code.json"), Path.Combine(folder, "text.md")]);
            },
            DispatcherQueuePriority.Low);
    }

    private void Stop()
    {
        if (!IsRunning)
        {
            return;
        }

        if (_hook is { } hook)
        {
            hook.Triggered -= OnTriggered;
            hook.WindowKeyPressed -= OnWindowKey;
            hook.Dispose();
        }

        CrashRestart.Disable();
        _windows.LastWindowClosed -= OnLastWindowClosed;
        _hook = null;
        _window?.CloseForGood();
        _window = null;
        _foreground?.Dispose();
        _foreground = null;
        _explorer?.Dispose();
        _explorer = null;
        _typing?.Dispose();
        _typing = null;
        _idleTimer?.Stop();
        _message?.Dispose();
        _message = null;
        _state = new QuickLookState(QuickLookPresentation.Closed);
        _logger.LogInformation("Quick Look has ended.");
    }

    /// <summary>Makes the window before it is needed, so that the first key press does not have to wait for it.</summary>
    private void Prepare(IReadOnlyList<string> rehearsal)
    {
        if (IsRunning && _window is null)
        {
            _window = new QuickLookPeekWindow(_services, this);
            _window.Prepare(rehearsal); // reports when it is done; then the memory is given back
        }
    }

    /// <summary>On the thread of the hook: only takes a note and wakes the window up.</summary>
    private void OnTriggered(object? sender, QuickLookTrigger trigger)
    {
        _state = new QuickLookState(trigger.Presentation) { Target = trigger.Presentation == QuickLookPresentation.Closed ? default : trigger.Target }; // the next key already belongs to it
        var pressedAt = Stopwatch.GetTimestamp();
        Enqueue(() => UiThread.Run(() => HandleAsync(trigger, pressedAt, null)));
    }

    private void OnWindowKey(object? sender, QuickLookWindowKey key)
        => Enqueue(() => _window?.HandleExplorerKey((Windows.System.VirtualKey)key.VirtualKey, (Windows.System.VirtualKeyModifiers)(int)key.Modifiers));

    private void Enqueue(Action action)
    {
        _pressed.Enqueue(action);
        _message?.Post(TriggerMessage);
    }

    private void OnPressed()
    {
        while (_pressed.TryDequeue(out var action))
        {
            action();
        }
    }

    private void OnLastWindowClosed(object? sender, EventArgs e) => StartIdleTimer();

    private async Task HandleAsync(QuickLookTrigger trigger, long pressedAt, QuickLookSelection? selection)
    {
        if (trigger.Presentation == QuickLookPresentation.Closed)
        {
            if (_window is { } closing)
            {
                closing.RequestHide();
                closing.ReportState(); // it stays when the user began to edit just before
            }
            else
            {
                OnStateChanged(new QuickLookState(QuickLookPresentation.Closed));
            }

            return;
        }

        var open = _window is { IsOpen: true } ? _window : null;
        if (open is not null && selection is null && (trigger.Target.Kind == TargetKind.None || trigger.Target.IsSameList(_target)))
        {
            open.SetPresentation(trigger.Presentation);
            open.ReportState();
            return;
        }

        _isFixedSelection = selection is not null;
        if (selection is null && _explorer is { } explorer)
        {
            using var limit = new CancellationTokenSource(s_readLimit);
            try
            {
                selection = await explorer.ReadAsync(trigger.Target, limit.Token);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("The selected files could not be read in time.");
            }
        }

        if (selection is null || _state.Presentation == QuickLookPresentation.Closed || !IsRunning)
        {
            // Nothing is selected, or the key was pressed again.
            if (open is { IsOpen: true })
            {
                open.ReportState();
            }
            else
            {
                _state = new QuickLookState(QuickLookPresentation.Closed);
            }

            return;
        }

        Prepare([]);
        _idleTimer?.Stop();
        _target = trigger.Target;
        _explorer?.Watch(trigger.Target.Kind == TargetKind.None ? null : trigger.Target);
        if (open is { IsOpen: true })
        {
            // The key was pressed in another window with files: the same Quick Look window goes on with those.
            open.Follow(selection);
            open.SetPresentation(trigger.Presentation);
            open.ReportState();
            return;
        }

        _foreground ??= new ForegroundWatcher((window, process) => UiThread.Guard(() => OnForegroundChanged(window, process)));
        _window!.Open(selection, trigger.Presentation, trigger.Target.Window, pressedAt);
    }

    /// <summary>The user selected something else in Explorer.</summary>
    private void OnSelectionChanged() => UiThread.Run(async () =>
    {
        if (_window is not { IsOpen: true } || _state.IsEditing || _isFixedSelection || _explorer is not { } explorer)
        {
            return;
        }

        using var limit = new CancellationTokenSource(s_readLimit);
        var selection = await explorer.ReadAsync(_target, limit.Token);
        if (selection is not null && _window is { IsOpen: true } window && !_state.IsEditing)
        {
            window.Follow(selection);
        }
    });

    /// <summary>Quick Look floats above Explorer, but not above the other programs the user goes to.</summary>
    private void OnForegroundChanged(nint window, uint process)
    {
        if (_window is not { IsOpen: true } quickLook)
        {
            return;
        }

        if (_target.Kind == TargetKind.None || NativeMethods.GetAncestor(window, NativeMethods.RootOwner) == quickLook.Hwnd)
        {
            quickLook.EndSharing();
            quickLook.SetFloating(true, 0);
            return;
        }

        var target = _inspector?.Inspect(window) ?? default;
        if (target.IsSameList(_target))
        {
            quickLook.EndSharing();
            quickLook.SetFloating(true, 0);
        }
        else if (_preferences.Current.QuickLookClosesOutside && !_state.IsEditing && !quickLook.IsSharing)
        {
            quickLook.RequestHide();
        }
        else if (target.Kind is TargetKind.Explorer or TargetKind.Desktop)
        {
            quickLook.SetFloating(true, 0);
            if (!_state.IsEditing && !_isFixedSelection)
            {
                // The user went to another window with files: from now on Quick Look follows that one.
                _target = target;
                _explorer?.Watch(target);
                quickLook.ReportState();
                OnSelectionChanged();
            }
        }
        else if (process != _target.ProcessId || _target.Kind == TargetKind.FileDialog)
        {
            quickLook.SetFloating(false, window); // not for the taskbar and other parts of Explorer
        }
    }

    private void StartIdleTimer()
    {
        if (_idleTimer is null)
        {
            _idleTimer = UiThread.Queue.CreateTimer();
            _idleTimer.IsRepeating = false;
            _idleTimer.Interval = s_idle;
            _idleTimer.Tick += (_, _) => UiThread.Guard(ReleaseMemory);
        }

        _idleTimer.Start();
    }

    /// <summary>Nothing is visible: gives back what the next look at a file makes again anyway.</summary>
    private void ReleaseMemory()
    {
        if (_window is { IsOpen: true } || _windows.Windows.Count > 0)
        {
            return;
        }

        _window?.ReleaseContent();
        (_services.GetService<IVisionService>() as VisionService)?.ReleaseMemory();
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        NativeMethods.SetProcessWorkingSetSizeEx(-1, -1, -1, 0);
    }

    private async Task<string> RunOnUiThreadAsync(string command)
    {
        var separator = command.IndexOf(' ', StringComparison.Ordinal);
        var name = separator < 0 ? command : command[..separator];
        var value = separator < 0 ? string.Empty : command[(separator + 1)..];
        switch (name)
        {
            case "open" or "full":
                _state = new QuickLookState(name == "full" ? QuickLookPresentation.FullScreen : QuickLookPresentation.Windowed); // as the hook does
                await HandleAsync(new QuickLookTrigger(name == "full" ? QuickLookPresentation.FullScreen : QuickLookPresentation.Windowed, default), Stopwatch.GetTimestamp(), QuickLookSelection.Create(value.Split('|')));
                break;
            case "follow" when _state.IsEditing:
                break;
            case "follow":
                _window?.Follow(QuickLookSelection.Create(value.Split('|')) ?? throw new ArgumentException("No files.")); // as if they had been selected in Explorer
                break;
            case "explorer" or "explorerfull":
                // As if the key had been pressed in the Explorer window with this handle: "<handle>;<process>".
                var parts = value.Split(';');
                var target = new ForegroundTarget(nint.Parse(parts[0], CultureInfo.InvariantCulture), parts[0] == "0" ? TargetKind.Desktop : TargetKind.Explorer, true, uint.Parse(parts[1], CultureInfo.InvariantCulture));
                OnTriggered(this, new QuickLookTrigger(name == "explorerfull" ? QuickLookPresentation.FullScreen : QuickLookPresentation.Windowed, target));
                break;
            case "settings":
                _windows.ShowSettings().ShowQuickLook();
                break;
            case "mute":
                Viewers.MediaViewer.Mute();
                break;
            case "close":
                _window?.Hide();
                break;
            case "quit":
                UiThread.Post(() => _ = App.Current.QuitAsync());
                break;
            case "state":
                break;
            case "collect":
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                break;
            default:
                if (_window is null || !await _window.RunCommandAsync(name, value))
                {
                    return "unknown command";
                }

                break;
        }

        return JsonSerializer.Serialize(new Dictionary<string, object?>(_window?.Describe() ?? [])
        {
            ["running"] = IsRunning,
            ["hook"] = _hook?.IsRunning == true,
            ["presentation"] = _state.Presentation.ToString(),
            ["editing"] = _state.IsEditing,
            ["windows"] = _windows.Windows.Count,
            ["process"] = Environment.ProcessId,
            ["managedMB"] = GC.GetTotalMemory(false) / 1_000_000,
            ["managedCommittedMB"] = GC.GetGCMemoryInfo().TotalCommittedBytes / 1_000_000,
        });
    }
}
