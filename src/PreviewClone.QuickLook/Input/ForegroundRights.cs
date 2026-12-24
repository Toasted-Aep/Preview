using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace PreviewClone.QuickLook.Input;

/// <summary>Brings a window of this program to the front after a key was pressed in another one.</summary>
public static unsafe class ForegroundRights
{
    /// <summary>Activates a window.</summary>
    /// <param name="window">The window.</param>
    /// <returns>Whether it has the keyboard now.</returns>
    public static bool Activate(nint window)
    {
        var own = (HWND)window;
        if (PInvoke.SetForegroundWindow(own) && PInvoke.GetForegroundWindow() == own)
        {
            return true;
        }

        // Windows lets only the program that got the last input change the window in front. The hook took that input, which does not
        // count. While the input queues are connected, this thread counts as the other one.
        uint processId;
        var other = PInvoke.GetWindowThreadProcessId(PInvoke.GetForegroundWindow(), &processId);
        var current = PInvoke.GetCurrentThreadId();
        if (other != 0 && other != current && PInvoke.AttachThreadInput(current, other, true))
        {
            try
            {
                PInvoke.SetForegroundWindow(own);
                PInvoke.BringWindowToTop(own);
            }
            finally
            {
                PInvoke.AttachThreadInput(current, other, false);
            }
        }

        if (PInvoke.GetForegroundWindow() == own)
        {
            return true;
        }

        // An input that does nothing makes this program the last one with an input.
        Span<INPUT> nothing = [new INPUT { type = INPUT_TYPE.INPUT_MOUSE }];
        PInvoke.SendInput(nothing, sizeof(INPUT));
        return PInvoke.SetForegroundWindow(own);
    }
}
