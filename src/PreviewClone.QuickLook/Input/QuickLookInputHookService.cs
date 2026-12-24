using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.QuickLook;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PreviewClone.QuickLook.Input;

/// <summary>A key asks Quick Look to change.</summary>
/// <param name="Presentation">What Quick Look is to show.</param>
/// <param name="Target">The window the key was pressed in.</param>
public sealed record QuickLookTrigger(QuickLookPresentation Presentation, ForegroundTarget Target);

/// <summary>A key for the open Quick Look window was pressed in Explorer, which keeps the keyboard.</summary>
/// <param name="VirtualKey">The key.</param>
/// <param name="Modifiers">The modifiers.</param>
public readonly record struct QuickLookWindowKey(uint VirtualKey, QuickLookModifiers Modifiers);

/// <summary>What Quick Look looks like now. The hook asks for it on its own thread.</summary>
/// <param name="Presentation">What it shows.</param>
/// <param name="IsEditing">Whether Markup or Trim is active.</param>
/// <param name="CameFromWindow">Whether full screen was entered from the floating window.</param>
/// <param name="HasSeveral">Whether several files are selected.</param>
/// <param name="IsFolder">Whether a folder is shown.</param>
public sealed record QuickLookState(QuickLookPresentation Presentation, bool IsEditing = false, bool CameFromWindow = false, bool HasSeveral = false, bool IsFolder = false)
{
    /// <summary>Gets the list of files Quick Look belongs to, or the default when it belongs to none.</summary>
    public ForegroundTarget Target { get; init; }
}

/// <summary>
/// Watches the keyboard for Space, Ctrl+Y, Alt+Space and Ctrl+Alt+Y in Explorer, on the desktop and in file dialogs. Every other key
/// passes at once. Nothing about the keys is kept but the time of the last character and which of these few are held down, and
/// nothing is logged.
/// </summary>
/// <remarks>
/// Windows removes a hook without a word when it takes too long, so the questions to other programs have a time limit, the hook has a
/// thread of its own, and it is set again every few minutes.
/// </remarks>
public sealed class QuickLookInputHookService : IDisposable
{
    /// <summary>The longest time UI Automation gets for its answer.</summary>
    public static readonly TimeSpan GuardLimit = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Windows repeats a held key after at most a second. When nothing came for longer, it was released where the hook cannot see
    /// it, for example behind the lock screen.
    /// </summary>
    private static readonly TimeSpan s_longestRepeat = TimeSpan.FromMilliseconds(1200);

    private const uint RenewEveryMilliseconds = 5 * 60 * 1000;
    private const nuint OwnInput = 0x51_4C_4F_4F; // marks what this class sends itself
    private readonly IForegroundInspector _foreground;
    private readonly ITypingGuard _typing;
    private readonly Func<QuickLookState> _getState;
    private readonly Action _sendMenuMask;
    private readonly ILogger _logger;
    private readonly Dictionary<uint, HeldKey> _held = [];
    private readonly Lock _gate = new();
    private Thread? _thread;
    private uint _threadId;
    private TimeSpan? _lastTyped;

    /// <summary>Initializes a new instance of the <see cref="QuickLookInputHookService"/> class. It does nothing until <see cref="Start"/>.</summary>
    /// <param name="foreground">Looks at the window in front.</param>
    /// <param name="typing">Tells whether a text field has the focus.</param>
    /// <param name="getState">Returns what Quick Look shows. Called on the thread of the hook.</param>
    /// <param name="logger">The logger.</param>
    public QuickLookInputHookService(IForegroundInspector foreground, ITypingGuard typing, Func<QuickLookState> getState, ILogger logger)
        : this(foreground, typing, getState, logger, SendMenuMask)
    {
    }

    internal QuickLookInputHookService(IForegroundInspector foreground, ITypingGuard typing, Func<QuickLookState> getState, ILogger logger, Action sendMenuMask)
    {
        _foreground = foreground ?? throw new ArgumentNullException(nameof(foreground));
        _typing = typing ?? throw new ArgumentNullException(nameof(typing));
        _getState = getState ?? throw new ArgumentNullException(nameof(getState));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _sendMenuMask = sendMenuMask;
    }

    /// <summary>Raised on the thread of the hook. Handlers must return at once.</summary>
    public event EventHandler<QuickLookTrigger>? Triggered;

    /// <summary>Raised on the thread of the hook for a key of the open window. Handlers must return at once.</summary>
    public event EventHandler<QuickLookWindowKey>? WindowKeyPressed;

    /// <summary>Gets a value indicating whether the hook is set.</summary>
    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _thread is not null;
            }
        }
    }

    /// <summary>Sets the hook.</summary>
    /// <exception cref="Win32Exception">Windows refused it.</exception>
    public void Start()
    {
        lock (_gate)
        {
            if (_thread is not null)
            {
                return;
            }

            var started = new TaskCompletionSource<int>();
            var thread = new Thread(() => Run(started)) { Name = "Quick Look keyboard", IsBackground = true, Priority = ThreadPriority.AboveNormal };
            thread.Start();
            var error = started.Task.GetAwaiter().GetResult();
            if (error != 0)
            {
                thread.Join();
                throw new Win32Exception(error);
            }

            _thread = thread;
        }
    }

    /// <summary>Removes the hook and waits until its thread has ended.</summary>
    public void Stop()
    {
        lock (_gate)
        {
            if (_thread is not { } thread)
            {
                return;
            }

            PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);
            if (!thread.Join(TimeSpan.FromSeconds(2)))
            {
                _logger.LogWarning("The keyboard hook did not end in time.");
            }

            _thread = null;
            _held.Clear();
            _lastTyped = null;
        }
    }

    /// <inheritdoc />
    public void Dispose() => Stop();

    /// <summary>Handles one key. This is all the hook does; tests call it directly.</summary>
    /// <param name="virtualKey">The key.</param>
    /// <param name="isDown">Whether it goes down.</param>
    /// <param name="modifiers">The modifiers that are down.</param>
    /// <param name="now">The time now.</param>
    /// <returns>Whether the key is kept from the other program.</returns>
    internal bool ProcessKey(uint virtualKey, bool isDown, QuickLookModifiers modifiers, TimeSpan now)
    {
        if (!isDown)
        {
            // The program did not see a taken key go down, so it must not see it go up either.
            return _held.Remove(virtualKey, out var released) && released.IsTaken;
        }

        if (_held.TryGetValue(virtualKey, out var held) && now - held.Last < s_longestRepeat)
        {
            // Held down: it goes on belonging to whom it went at first. Quick Look may have opened or closed in the meantime.
            _held[virtualKey] = held with { Last = now };
            if (held.IsTaken && IsZoomKey(virtualKey) && _getState() is { Presentation: not QuickLookPresentation.Closed, IsEditing: false })
            {
                WindowKeyPressed?.Invoke(this, new QuickLookWindowKey(virtualKey, modifiers));
            }

            return held.IsTaken;
        }

        var isTaken = Decide(virtualKey, modifiers, now);
        if (IsOwnKey(virtualKey))
        {
            _held[virtualKey] = new HeldKey(isTaken, now);
        }

        return isTaken;
    }

    private static bool IsZoomKey(uint key) => (VIRTUAL_KEY)key is VIRTUAL_KEY.VK_OEM_PLUS or VIRTUAL_KEY.VK_ADD or VIRTUAL_KEY.VK_OEM_MINUS or VIRTUAL_KEY.VK_SUBTRACT;

    /// <summary>Every key that can mean something to Quick Look. Of others nothing is remembered.</summary>
    private static bool IsOwnKey(uint key)
        => IsZoomKey(key) || (VIRTUAL_KEY)key is VIRTUAL_KEY.VK_SPACE or VIRTUAL_KEY.VK_Y or VIRTUAL_KEY.VK_ESCAPE or VIRTUAL_KEY.VK_RETURN or VIRTUAL_KEY.VK_O or VIRTUAL_KEY.VK_0 or VIRTUAL_KEY.VK_NUMPAD0;

    /// <summary>The keys of the open window that are not triggers. Enter opens a folder in Explorer itself.</summary>
    private static bool IsWindowKey(uint key, QuickLookModifiers modifiers, QuickLookState state) => ((VIRTUAL_KEY)key, modifiers) switch
    {
        (VIRTUAL_KEY.VK_RETURN, QuickLookModifiers.None) => !state.IsFolder,
        (VIRTUAL_KEY.VK_RETURN, QuickLookModifiers.Control) => state.HasSeveral,
        (VIRTUAL_KEY.VK_O or VIRTUAL_KEY.VK_0 or VIRTUAL_KEY.VK_NUMPAD0, QuickLookModifiers.Control) => true,
        (_, QuickLookModifiers.Control or (QuickLookModifiers.Control | QuickLookModifiers.Shift)) => IsZoomKey(key),
        _ => false,
    };

    private bool Decide(uint virtualKey, QuickLookModifiers modifiers, TimeSpan now)
    {
        var key = virtualKey switch
        {
            (uint)VIRTUAL_KEY.VK_SPACE => QuickLookKey.Space,
            (uint)VIRTUAL_KEY.VK_Y => QuickLookKey.Y,
            (uint)VIRTUAL_KEY.VK_ESCAPE => QuickLookKey.Escape,
            _ => QuickLookKey.Other,
        };
        var state = _getState();
        if (state is { Presentation: not QuickLookPresentation.Closed, IsEditing: false } && IsWindowKey(virtualKey, modifiers, state))
        {
            var list = _foreground.Inspect();
            if (!list.AcceptsTriggers || !list.IsSameList(state.Target) || _typing.GetFocused(GuardLimit) == FocusedElement.TextField)
            {
                return false;
            }

            WindowKeyPressed?.Invoke(this, new QuickLookWindowKey(virtualKey, modifiers));
            return true;
        }

        if (!QuickLookKeyPolicy.IsCandidate(key, modifiers, state.Presentation))
        {
            if (IsCharacter(virtualKey) && (modifiers & ~QuickLookModifiers.Shift) == QuickLookModifiers.None)
            {
                _lastTyped = now;
            }

            return false;
        }

        var target = _foreground.Inspect();
        if (!target.AcceptsTriggers)
        {
            return false;
        }

        // In another list of files the keys open what is selected there, and Escape is not for Quick Look.
        var isOwnList = state.Target.Kind == TargetKind.None || target.IsSameList(state.Target);
        var presentation = isOwnList ? state.Presentation : QuickLookPresentation.Closed;
        var next = QuickLookKeyPolicy.Decide(key, modifiers, new QuickLookKeyContext(presentation, state.IsEditing, now - _lastTyped, state.CameFromWindow));
        if (next is null)
        {
            _lastTyped = key == QuickLookKey.Space ? now : _lastTyped; // still the same name
            return false;
        }

        // Windows' own focus says it is the list of files. UI Automation has the last word, if it answers in time. Without a selected
        // file there is nothing to look at: then Space selects one in Explorer, and Alt+Space opens the menu of its window.
        if (key != QuickLookKey.Escape
            && (_typing.GetFocused(GuardLimit) is var focused && (focused == FocusedElement.TextField || (focused == FocusedElement.ListWithoutSelection && presentation == QuickLookPresentation.Closed))))
        {
            return false;
        }

        if (modifiers.HasFlag(QuickLookModifiers.Alt))
        {
            _sendMenuMask();
        }

        Triggered?.Invoke(this, new QuickLookTrigger(next.Value, target));
        return true;
    }

    /// <summary>Letters, digits and signs: what Explorer uses to find a file by its name.</summary>
    private static bool IsCharacter(uint key) => key is (>= 0x30 and <= 0x5A) or (>= 0x60 and <= 0x6F) or (>= 0xBA and <= 0xE2);

    /// <summary>
    /// After Alt+Space was taken, the program would see Alt alone go down and up, and open its menu. A key without a meaning in between
    /// prevents that.
    /// </summary>
    private static unsafe void SendMenuMask()
    {
        Span<INPUT> inputs = stackalloc INPUT[2];
        for (var i = 0; i < 2; i++)
        {
            inputs[i].type = INPUT_TYPE.INPUT_KEYBOARD;
            inputs[i].Anonymous.ki.wVk = (VIRTUAL_KEY)0xE8; // unassigned
            inputs[i].Anonymous.ki.dwFlags = i == 1 ? KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP : 0;
            inputs[i].Anonymous.ki.dwExtraInfo = OwnInput;
        }

        PInvoke.SendInput(inputs, sizeof(INPUT));
    }

    private static QuickLookModifiers GetModifiers()
    {
        var modifiers = QuickLookModifiers.None;
        Add(VIRTUAL_KEY.VK_CONTROL, QuickLookModifiers.Control);
        Add(VIRTUAL_KEY.VK_MENU, QuickLookModifiers.Alt);
        Add(VIRTUAL_KEY.VK_SHIFT, QuickLookModifiers.Shift);
        Add(VIRTUAL_KEY.VK_LWIN, QuickLookModifiers.Windows);
        Add(VIRTUAL_KEY.VK_RWIN, QuickLookModifiers.Windows);
        return modifiers;

        void Add(VIRTUAL_KEY key, QuickLookModifiers modifier) => modifiers |= PInvoke.GetAsyncKeyState((int)key) < 0 ? modifier : QuickLookModifiers.None;
    }

    private unsafe void Run(TaskCompletionSource<int> started)
    {
        HOOKPROC procedure = OnKey; // kept alive by this frame
        var module = PInvoke.GetModuleHandle((string?)null);
        var hook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, procedure, module, 0);
        if (hook.IsInvalid)
        {
            started.SetResult(Math.Max(1, Marshal.GetLastPInvokeError()));
            return;
        }

        _threadId = PInvoke.GetCurrentThreadId();
        PInvoke.PeekMessage(out _, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_NOREMOVE); // makes the queue Stop posts to
        PInvoke.SetTimer(default, 0, RenewEveryMilliseconds, null);
        started.SetResult(0);
        try
        {
            while (PInvoke.GetMessage(out var message, default, 0, 0) > 0)
            {
                if (message.message == PInvoke.WM_TIMER)
                {
                    var renewed = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, procedure, module, 0);
                    if (!renewed.IsInvalid)
                    {
                        hook.Dispose();
                        hook = renewed;
                    }
                }
            }
        }
        finally
        {
            hook.Dispose();
            GC.KeepAlive(procedure);
        }
    }

    private unsafe LRESULT OnKey(int code, WPARAM message, LPARAM data)
    {
        if (code >= 0)
        {
            var key = (KBDLLHOOKSTRUCT*)data.Value;
            try
            {
                var isDown = message.Value is PInvoke.WM_KEYDOWN or PInvoke.WM_SYSKEYDOWN;
                if (key->dwExtraInfo != OwnInput && ProcessKey(key->vkCode, isDown, isDown ? GetModifiers() : QuickLookModifiers.None, TimeSpan.FromMilliseconds(Environment.TickCount64)))
                {
                    return new LRESULT(1);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogError(ex, "The keyboard hook failed; the key passes.");
            }
        }

        return PInvoke.CallNextHookEx(default, code, message, data);
    }

    /// <summary>A key that is down.</summary>
    /// <param name="IsTaken">Whether it was kept from the other program.</param>
    /// <param name="Last">When it last came.</param>
    private readonly record struct HeldKey(bool IsTaken, TimeSpan Last);
}
