using Windows.Win32;
using Windows.Win32.UI.Accessibility;

namespace PreviewClone.QuickLook.Shell;

/// <summary>Tells when another window comes to the front. Create and dispose it on a thread with a message loop, which also gets the event.</summary>
public sealed class ForegroundWatcher : IDisposable
{
    private readonly WINEVENTPROC _procedure; // kept alive while Windows can call it
    private readonly UnhookWinEventSafeHandle _hook;

    /// <summary>Initializes a new instance of the <see cref="ForegroundWatcher"/> class.</summary>
    /// <param name="changed">Gets the new window and its process.</param>
    public ForegroundWatcher(Action<nint, uint> changed)
    {
        ArgumentNullException.ThrowIfNull(changed);
        _procedure = (_, _, window, _, _, _, _) =>
        {
            if (!window.IsNull)
            {
                changed(window, GetProcessId(window));
            }
        };
        _hook = PInvoke.SetWinEventHook(PInvoke.EVENT_SYSTEM_FOREGROUND, PInvoke.EVENT_SYSTEM_FOREGROUND, null, _procedure, 0, 0, PInvoke.WINEVENT_OUTOFCONTEXT);
    }

    /// <inheritdoc />
    public void Dispose() => _hook.Dispose();

    private static unsafe uint GetProcessId(global::Windows.Win32.Foundation.HWND window)
    {
        uint processId;
        _ = PInvoke.GetWindowThreadProcessId(window, &processId);
        return processId;
    }
}
