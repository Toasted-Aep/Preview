using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.Interop;
using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Session;

namespace PreviewClone.App.Hdr;

/// <summary>
/// The foreground HDR gate of one window (M2-DESIGN §5). It subclasses the HWND for activation, move and display
/// messages, queries <see cref="IHdrDisplayService"/> with the window rectangle after moves and display changes, and
/// feeds Core's <see cref="HdrHeadroomController"/>: HDR content gets the display's headroom only while the app is in
/// the foreground and this window is active; otherwise it ramps back to SDR over 200 ms. The controller is ticked from
/// <see cref="CompositionTarget.Rendering"/> only while it ramps. Gate transitions are logged for integration telemetry.
/// </summary>
internal sealed class HdrWindowGate : IDisposable
{
    private static readonly TimeSpan MoveQueryDelay = TimeSpan.FromMilliseconds(150);

    // Auxiliary panels (the Inspector) never take the key-window role from a document window, like macOS panels that
    // become key while their document window stays main; and a document window that becomes key revokes it elsewhere.
    private static readonly HashSet<nint> Panels = [];
    private static readonly List<HdrWindowGate> Gates = [];
    private static readonly Lock RegistryLock = new();

    private readonly nint _hwnd;
    private readonly IHdrDisplayService? _displays;
    private readonly HdrStatusBoard _board;
    private readonly ILogger _logger;
    private readonly Action<HdrPresentationState> _apply;
    private readonly HdrHeadroomController _controller = new();
    private readonly DispatcherQueue _dispatcher;
    private readonly DispatcherQueueTimer _queryTimer;
    private WindowSubclass? _subclass;
    private HdrDisplayInfo _display = HdrDisplayInfo.Sdr;
    private ImageDocState? _image;
    private double _contentPeak = 1;
    private bool _allowed = true;
    private bool _foreground;
    private bool _key;
    private bool _isFloating;
    private bool _ticking;
    private long _rampStarted;
    private double _loggedTarget = double.NaN;
    private (bool Foreground, bool Key, bool Allowed, double ContentPeak)? _loggedInputs;
    private bool _disposed;

    /// <summary>Initializes the gate (call <see cref="Start"/> on the UI thread once the window exists).</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="displays">The display query service (<see langword="null"/>: SDR only).</param>
    /// <param name="board">The process-wide status board.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="apply">Receives every presentation state (the canvas forwards it to the renderer).</param>
    public HdrWindowGate(nint hwnd, IHdrDisplayService? displays, HdrStatusBoard board, ILogger logger, Action<HdrPresentationState> apply)
    {
        _hwnd = hwnd;
        _displays = displays;
        _board = board ?? throw new ArgumentNullException(nameof(board));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _apply = apply ?? throw new ArgumentNullException(nameof(apply));
        _dispatcher = DispatcherQueue.GetForCurrentThread();
        _queryTimer = UiThread.CreateTimer(this, TimeSpan.Zero, isRepeating: false, static gate =>
        {
            gate.QueryDisplay();
            gate.Update();
        });
    }

    /// <summary>Gets the latest display information.</summary>
    public HdrDisplayInfo Display => _display;

    /// <summary>
    /// Registers an auxiliary panel window (the Inspector): activating it keeps the document window's key status, so
    /// HDR content stays HDR while the user reads the panel.
    /// </summary>
    /// <param name="hwnd">The panel window.</param>
    public static void RegisterPanel(nint hwnd)
    {
        lock (RegistryLock)
        {
            Panels.Add(hwnd);
        }
    }

    /// <summary>Removes a panel registered with <see cref="RegisterPanel"/>.</summary>
    /// <param name="hwnd">The panel window.</param>
    public static void UnregisterPanel(nint hwnd)
    {
        lock (RegistryLock)
        {
            Panels.Remove(hwnd);
        }
    }

    private static bool IsPanel(nint hwnd)
    {
        lock (RegistryLock)
        {
            return hwnd != 0 && Panels.Contains(hwnd);
        }
    }

    /// <summary>A document window became key: every other gate drops its key status.</summary>
    private static void RevokeKeyExcept(HdrWindowGate keyGate)
    {
        HdrWindowGate[] others;
        lock (RegistryLock)
        {
            others = [.. Gates.Where(g => !ReferenceEquals(g, keyGate))];
        }

        foreach (var gate in others)
        {
            gate._dispatcher.TryEnqueue(() => UiThread.Guard(() =>
            {
                if (!gate._disposed && gate._key)
                {
                    gate._key = false;
                    gate.Update();
                }
            }));
        }
    }

    /// <summary>Installs the subclass, reads the initial activation state and display, and applies the first state.</summary>
    public void Start()
    {
        try
        {
            _subclass = new WindowSubclass(_hwnd, OnMessage)
            {
                ObserverFailed = ex => _logger.LogWarning(ex, "The HDR gate failed to handle a window message."),
            };
        }
        catch (Exception ex) when (ex is Win32Exception or DllNotFoundException or EntryPointNotFoundException)
        {
            _logger.LogWarning(ex, "The HDR gate could not subclass the window; HDR follows Activated events only.");
        }

        lock (RegistryLock)
        {
            Gates.Add(this);
        }

        _foreground = NativeMethods.GetForegroundWindow() == _hwnd;
        _key = _foreground && !NativeMethods.IsIconic(_hwnd);
        QueryDisplay();
        Update();
    }

    /// <summary>Follows the active document: its HDR peak (float HDR or the gain map's capacity) drives the gate.</summary>
    /// <param name="document">The active document.</param>
    public void SetDocument(PreviewDocument? document)
    {
        if (_image is not null)
        {
            _image.PropertyChanged -= OnImageChanged;
        }

        _image = document?.Payload as ImageDocState;
        if (_image is not null)
        {
            _image.PropertyChanged += OnImageChanged;
        }

        RefreshContentPeak();
    }

    /// <summary>
    /// Says that the window floats above the one with the keyboard (Quick Look). It is what the user looks at, so it counts as the
    /// window in front.
    /// </summary>
    /// <param name="isFloating">Whether it floats.</param>
    public void SetFloating(bool isFloating)
    {
        if (_isFloating != isFloating)
        {
            _isFloating = isFloating;
            _logger.LogDebug("HDR gate: floating {State}.", isFloating);
            Update();
        }
    }

    /// <summary>Allows or disallows HDR presentation (View › HDR Display).</summary>
    /// <param name="allowed">Whether HDR is allowed.</param>
    public void SetAllowed(bool allowed)
    {
        if (_allowed != allowed)
        {
            _allowed = allowed;
            _logger.LogInformation("HDR gate: HDR Display {State}.", allowed ? "allowed" : "disallowed");
            Update();
        }
    }

    /// <summary>
    /// Applies WinUI <c>Window.Activated</c> in addition to the subclassed messages (both paths are idempotent). The event and
    /// <c>WM_ACTIVATE</c> cover ordinary focus changes; the foreground owner is read back from <c>GetForegroundWindow</c> on
    /// deactivation so focus moving to one of our panels keeps the key status while focus moving to another app clears it.
    /// </summary>
    /// <param name="active">Whether the window is active.</param>
    public void OnActivated(bool active)
    {
        if (_disposed)
        {
            return;
        }

        _logger.LogDebug("HDR gate: window {State}.", active ? "activated" : "deactivated");
        if (active)
        {
            _foreground = true;
            _key = !NativeMethods.IsIconic(_hwnd);
            RevokeKeyExcept(this);
        }
        else
        {
            ReconcileWithForeground();
        }

        Update();
    }

    /// <summary>
    /// Re-evaluates every gate against the current foreground window (called when one of our panels, such as the Inspector,
    /// is deactivated: the document window gets no event of its own when focus then leaves the app).
    /// </summary>
    public static void ReconcileAll()
    {
        HdrWindowGate[] gates;
        lock (RegistryLock)
        {
            gates = [.. Gates];
        }

        foreach (var gate in gates)
        {
            gate._dispatcher.TryEnqueue(() => UiThread.Guard(() =>
            {
                if (!gate._disposed)
                {
                    gate.ReconcileWithForeground();
                    gate.Update();
                }
            }));
        }
    }

    /// <summary>
    /// Sets the foreground flag from the owner of the foreground window (this process or another app) and drops the key status
    /// unless the foreground window is this window or one of our panels.
    /// </summary>
    private void ReconcileWithForeground()
    {
        var foregroundWindow = NativeMethods.GetForegroundWindow();
        _ = NativeMethods.GetWindowThreadProcessId(foregroundWindow, out var processId);
        _foreground = foregroundWindow != 0 && processId == (uint)Environment.ProcessId;
        if (foregroundWindow == _hwnd)
        {
            _key = !NativeMethods.IsIconic(_hwnd);
        }
        else if (!_foreground || !IsPanel(foregroundWindow) || NativeMethods.IsIconic(_hwnd))
        {
            _key = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        lock (RegistryLock)
        {
            Gates.Remove(this);
        }

        _queryTimer.Stop();
        StopTicking();
        if (_image is not null)
        {
            _image.PropertyChanged -= OnImageChanged;
            _image = null;
        }

        _subclass?.Dispose();
        _subclass = null;
    }

    private static int LowWord(nint value) => (int)((long)value & 0xFFFF);

    private static int HighWord(nint value) => (int)(((long)value >> 16) & 0xFFFF);

    private void OnMessage(uint message, nint wParam, nint lParam)
    {
        if (_disposed)
        {
            return;
        }

        if (_logger.IsEnabled(LogLevel.Debug) && message is WindowSubclass.WmActivate or WindowSubclass.WmActivateApp or WindowSubclass.WmNcActivate)
        {
            _logger.LogDebug("HDR gate: message 0x{Message:X4} wParam=0x{WParam:X} lParam=0x{LParam:X}.", message, (long)wParam, (long)lParam);
        }

        switch (message)
        {
            case WindowSubclass.WmActivate:
                // LOWORD = WA_INACTIVE (0) / WA_ACTIVE / WA_CLICKACTIVE; HIWORD != 0 when minimised; lParam = the window
                // on the other side of the switch. Handing activation to one of our panels keeps the key status.
                var active = LowWord(wParam) != 0 && HighWord(wParam) == 0;
                if (active)
                {
                    _key = true;
                    _foreground = true;
                    RevokeKeyExcept(this);
                }
                else if (!IsPanel(lParam) || NativeMethods.IsIconic(_hwnd))
                {
                    _key = false;
                }

                Update();
                break;
            case WindowSubclass.WmActivateApp:
                _foreground = wParam != 0;
                if (!_foreground)
                {
                    _key = false;
                }

                Update();
                break;
            case WindowSubclass.WmNcActivate:
                // A window that was already its thread's active window when it was created without the foreground (launched
                // from a background process) gets neither WM_ACTIVATE nor WM_ACTIVATEAPP when a click later brings it to the
                // foreground; only the caption repaint (WM_NCACTIVATE) tells. Re-read the foreground owner then.
                ReconcileWithForeground();
                Update();
                break;
            case WindowSubclass.WmMove:
            case WindowSubclass.WmWindowPosChanged:
                ScheduleQuery(MoveQueryDelay);
                break;
            case WindowSubclass.WmDisplayChange:
            case WindowSubclass.WmDpiChanged:
                ScheduleQuery(TimeSpan.FromMilliseconds(50));
                break;
        }
    }

    private void ScheduleQuery(TimeSpan delay)
    {
        _queryTimer.Stop();
        _queryTimer.Interval = delay;
        _queryTimer.Start();
    }

    private void QueryDisplay()
    {
        if (_displays is null || !NativeMethods.GetWindowRect(_hwnd, out var rect))
        {
            return;
        }

        try
        {
            var info = _displays.Query(new RectD(rect.Left, rect.Top, Math.Max(0, rect.Right - rect.Left), Math.Max(0, rect.Bottom - rect.Top)));
            if (!Equals(info, _display))
            {
                _display = info;
                _logger.LogInformation(
                    "HDR gate: display {Device} HDR={Hdr} SDR white {SdrWhite:0} nits, peak {Peak:0} nits, max headroom {Headroom:0.00}.",
                    string.IsNullOrEmpty(info.DeviceName) ? "(unknown)" : info.DeviceName,
                    info.IsHdrActive,
                    info.SdrWhiteNits,
                    info.MaxLuminanceNits,
                    info.MaxHeadroom);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Querying the HDR display failed; assuming SDR.");
            _display = HdrDisplayInfo.Sdr;
        }
    }

    private void OnImageChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ImageDocState.GainMap) or nameof(ImageDocState.PeakHeadroom) or nameof(ImageDocState.IsHdrContent))
        {
            UiThread.Post(RefreshContentPeak);
        }
    }

    private void RefreshContentPeak()
    {
        var peak = 1.0;
        if (_image is { } image)
        {
            if (image.GainMap is { } gainMap)
            {
                peak = Math.Max(peak, gainMap.Metadata.PeakHeadroom);
            }

            if (image.IsHdrContent)
            {
                peak = Math.Max(peak, image.PeakHeadroom);
            }
        }

        _contentPeak = double.IsFinite(peak) ? peak : 1.0;
        Update();
    }

    private void Update()
    {
        if (_disposed)
        {
            return;
        }

        _controller.SetWindowState(_foreground || _isFloating, _key || _isFloating);
        _controller.SetContentPeakHeadroom(_allowed ? _contentPeak : 1.0);
        _controller.SetDisplayMaxHeadroom(_display.MaxHeadroom);
        var target = _controller.Target;
        var inputs = (_foreground, _key, _allowed, _contentPeak);
        var targetChanged = !target.Equals(_loggedTarget);
        if (targetChanged || _loggedInputs != inputs)
        {
            // Every gate transition (activation, permission or target) is one telemetry line; integration checks read them.
            _logger.LogInformation(
                "HDR gate: foreground={Foreground} key={Key} allowed={Allowed} content peak {Peak:0.00} display max {Max:0.00} -> target {Target:0.00} (from {Current:0.00}).",
                _foreground,
                _key,
                _allowed,
                _contentPeak,
                _display.MaxHeadroom,
                target,
                _controller.Current);
            _loggedInputs = inputs;
            if (targetChanged)
            {
                _loggedTarget = target;
                _rampStarted = Environment.TickCount64;
            }
        }

        Push();
        if (_controller.IsRamping)
        {
            StartTicking();
        }
        else
        {
            Publish();
        }
    }

    private void Push() => _apply(_controller.ToPresentationState(_display));

    private void Publish() => _board.Publish(new HdrStatus(_display, _controller.Current, _controller.Target, _contentPeak, _allowed, _foreground, _key));

    private void StartTicking()
    {
        if (!_ticking)
        {
            _ticking = true;
            CompositionTarget.Rendering += OnRendering;
            Publish();
        }
    }

    private void StopTicking()
    {
        if (_ticking)
        {
            _ticking = false;
            CompositionTarget.Rendering -= OnRendering;
        }
    }

    private void OnRendering(object? sender, object e)
    {
        UiThread.Guard(() =>
        {
            _controller.Tick();
            Push();
            if (!_controller.IsRamping)
            {
                StopTicking();
                _logger.LogInformation("HDR gate: headroom settled at {Current:0.00} after {Elapsed} ms.", _controller.Current, Environment.TickCount64 - _rampStarted);
                Publish();
            }
        });
    }
}
