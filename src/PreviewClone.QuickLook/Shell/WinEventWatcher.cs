using PreviewClone.QuickLook.Input;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PreviewClone.QuickLook.Shell;

/// <summary>
/// Tells when the focus or the selection in one program changes, through the accessibility events of Windows. They come to a thread
/// of its own with a message loop, and only while a window is watched.
/// </summary>
/// <param name="changed">Called on that thread; must return at once.</param>
internal sealed class WinEventWatcher(Action changed) : IDisposable
{
    private readonly Lock _gate = new();
    private Thread? _thread;
    private uint _threadId;
    private uint _processId;

    /// <summary>Watches a window, instead of the one before.</summary>
    /// <param name="target">The window, or <see langword="null"/> to stop.</param>
    public void Watch(ForegroundTarget? target)
    {
        lock (_gate)
        {
            var processId = target?.ProcessId ?? 0;
            if (processId == _processId)
            {
                return;
            }

            if (_thread is { } old)
            {
                PInvoke.PostThreadMessage(_threadId, PInvoke.WM_QUIT, default, default);
                old.Join(TimeSpan.FromSeconds(2));
                _thread = null;
            }

            _processId = processId;
            if (processId != 0)
            {
                using var ready = new ManualResetEventSlim();
                _thread = new Thread(() => Run(processId, ready)) { Name = "Quick Look selection", IsBackground = true };
                _thread.Start();
                ready.Wait();
            }
        }
    }

    /// <inheritdoc />
    public void Dispose() => Watch(null);

    private void Run(uint processId, ManualResetEventSlim ready)
    {
        WINEVENTPROC procedure = (_, _, _, _, _, _, _) => changed();
        _threadId = PInvoke.GetCurrentThreadId();
        PInvoke.PeekMessage(out _, default, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_NOREMOVE);
        using (PInvoke.SetWinEventHook(PInvoke.EVENT_OBJECT_FOCUS, PInvoke.EVENT_OBJECT_SELECTIONWITHIN, null, procedure, processId, 0, PInvoke.WINEVENT_OUTOFCONTEXT | PInvoke.WINEVENT_SKIPOWNPROCESS))
        {
            ready.Set();
            while (PInvoke.GetMessage(out var message, default, 0, 0) > 0)
            {
                PInvoke.DispatchMessage(message);
            }
        }

        GC.KeepAlive(procedure);
    }
}
