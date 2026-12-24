using System.ComponentModel;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PreviewClone.QuickLook.Host;

/// <summary>
/// A window that only receives messages (<c>HWND_MESSAGE</c>): it is never visible, has no taskbar button and is not in Alt+Tab.
/// It keeps its thread's message loop busy with something to wait for, and takes the triggers of the keyboard hook.
/// </summary>
public sealed unsafe class MessageWindow : IDisposable
{
    private readonly WNDPROC _procedure;
    private readonly Action<uint> _received;
    private HWND _window;

    /// <summary>Initializes a new instance of the <see cref="MessageWindow"/> class on the calling thread.</summary>
    /// <param name="className">The class name.</param>
    /// <param name="received">Gets every message from <see cref="FirstMessage"/> on. Must not throw.</param>
    /// <exception cref="Win32Exception">Windows refused the window.</exception>
    public MessageWindow(string className, Action<uint> received)
    {
        ArgumentException.ThrowIfNullOrEmpty(className);
        _received = received ?? throw new ArgumentNullException(nameof(received));
        _procedure = OnMessage;
        var module = PInvoke.GetModuleHandle((PCWSTR)null);
        fixed (char* name = className)
        {
            var type = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = _procedure,
                hInstance = module,
                lpszClassName = name,
            };
            _ = PInvoke.RegisterClassEx(in type); // fails when it exists: then the window below decides
            _window = PInvoke.CreateWindowEx(0, name, null, 0, 0, 0, 0, 0, HWND.HWND_MESSAGE, default, module, null);
        }

        if (_window.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        ClassName = className;
    }

    /// <summary>The first message that is reported.</summary>
    public const uint FirstMessage = 0x8000; // WM_APP

    /// <summary>Gets the class name.</summary>
    public string ClassName { get; }

    /// <summary>Sends a message, from any thread, and returns at once.</summary>
    /// <param name="message">The message.</param>
    /// <returns>Whether the window still exists.</returns>
    public bool Post(uint message) => !_window.IsNull && PInvoke.PostMessage(_window, message, default, default);

    /// <inheritdoc />
    public void Dispose()
    {
        if (!_window.IsNull)
        {
            PInvoke.DestroyWindow(_window);
            _window = default;
            fixed (char* name = ClassName)
            {
                PInvoke.UnregisterClass(name, PInvoke.GetModuleHandle((PCWSTR)null));
            }
        }
    }

    private LRESULT OnMessage(HWND window, uint message, WPARAM w, LPARAM l)
    {
        if (message >= FirstMessage && message < 0xC000)
        {
            _received(message);
            return default;
        }

        return PInvoke.DefWindowProc(window, message, w, l);
    }
}
