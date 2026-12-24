using System.Runtime.InteropServices;

namespace PreviewClone.App.Interop;

/// <summary>The few Win32 calls the shell needs (source-generated marshalling).</summary>
internal static partial class NativeMethods
{
    /// <summary><c>WM_SETICON</c>.</summary>
    public const uint WmSetIcon = 0x0080;

    /// <summary><c>ICON_SMALL</c>: the title bar.</summary>
    public const nint IconSmall = 0;

    /// <summary><c>ICON_BIG</c>: the taskbar and Alt+Tab.</summary>
    public const nint IconBig = 1;

    /// <summary><c>IMAGE_ICON</c>.</summary>
    public const uint ImageIcon = 1;

    /// <summary><c>LR_LOADFROMFILE</c>.</summary>
    public const uint LoadFromFile = 0x0010;

    /// <summary><c>REG_NOTIFY_CHANGE_LAST_SET</c>.</summary>
    public const uint NotifyLastSet = 0x0000_0004;

    /// <summary><c>REG_NOTIFY_THREAD_AGNOSTIC</c>: the request outlives the thread that made it.</summary>
    public const uint NotifyThreadAgnostic = 0x1000_0000;

    /// <summary>Sends a message to a window.</summary>
    [LibraryImport("user32.dll", EntryPoint = "SendMessageW")]
    public static partial nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    /// <summary>Loads an icon in one size.</summary>
    [LibraryImport("user32.dll", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);

    /// <summary>Gets the name of the package the process belongs to, or an error when it has none.</summary>
    [LibraryImport("kernel32.dll")]
    public static partial int GetCurrentPackageFullName(ref int length, nint name);

    /// <summary>Gets a system size for a DPI.</summary>
    [LibraryImport("user32.dll")]
    public static partial int GetSystemMetricsForDpi(int index, uint dpi);

    /// <summary>Signals an event at the next change of a registry key.</summary>
    [LibraryImport("advapi32.dll")]
    public static partial int RegNotifyChangeKeyValue(Microsoft.Win32.SafeHandles.SafeRegistryHandle key, [MarshalAs(UnmanagedType.Bool)] bool subtree, uint filter, Microsoft.Win32.SafeHandles.SafeWaitHandle signal, [MarshalAs(UnmanagedType.Bool)] bool asynchronous);

    /// <summary>DWMWA_WINDOW_CORNER_PREFERENCE.</summary>
    public const int DwmwaWindowCornerPreference = 33;

    /// <summary>DWMWCP_ROUNDSMALL: the tighter uniform corner radius.</summary>
    public const int DwmwcpRoundSmall = 3;

    /// <summary>MB_ICONERROR | MB_OK.</summary>
    public const uint MbIconErrorOk = 0x00000010;

    [LibraryImport("dwmapi.dll")]
    public static partial int DwmSetWindowAttribute(nint hwnd, int attribute, ref int value, int size);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBox(nint hwnd, string text, string caption, uint type);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hwnd);

    /// <summary><c>GA_ROOTOWNER</c>: the window itself, or the one a dialog belongs to.</summary>
    public const uint RootOwner = 3;

    /// <summary>Returns the parent or owner of a window.</summary>
    [LibraryImport("user32.dll")]
    public static partial nint GetAncestor(nint hwnd, uint flags);

    /// <summary>Returns the window rectangle in physical screen pixels.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="rect">Receives left, top, right, bottom.</param>
    /// <returns><see langword="true"/> on success.</returns>
    [LibraryImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetWindowRect(nint hwnd, out NativeRect rect);

    /// <summary>Returns the foreground window.</summary>
    /// <returns>The window handle, or 0.</returns>
    [LibraryImport("user32.dll")]
    public static partial nint GetForegroundWindow();

    /// <summary>Returns the identifier of the thread that created the window and, optionally, of its process.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="processId">Receives the process identifier.</param>
    /// <returns>The thread identifier, or 0 for an invalid window.</returns>
    [LibraryImport("user32.dll")]
    public static partial uint GetWindowThreadProcessId(nint hwnd, out uint processId);

    /// <summary>Returns whether the window is minimised.</summary>
    /// <param name="hwnd">The window.</param>
    /// <returns><see langword="true"/> when iconic.</returns>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool IsIconic(nint hwnd);

    /// <summary>GWL_EXSTYLE.</summary>
    public const int ExtendedStyle = -20;

    /// <summary>WS_EX_TOOLWINDOW: no taskbar button, not in Alt+Tab.</summary>
    public const nint ToolWindowStyle = 0x80;

    /// <summary>WS_EX_APPWINDOW: forces a taskbar button.</summary>
    public const nint AppWindowStyle = 0x40000;

    /// <summary>DWMWA_CLOAK.</summary>
    public const int DwmwaCloak = 13;

    /// <summary>HWND_TOPMOST.</summary>
    public const nint TopMost = -1;

    /// <summary>HWND_NOTOPMOST.</summary>
    public const nint NotTopMost = -2;

    /// <summary>SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE.</summary>
    public const uint OrderOnly = 0x0001 | 0x0002 | 0x0010;

    /// <summary>Returns whether a key is down now, whichever window has the keyboard.</summary>
    /// <param name="key">The virtual key.</param>
    /// <returns>The highest bit is set while it is down.</returns>
    [LibraryImport("user32.dll")]
    public static partial short GetAsyncKeyState(int key);

    /// <summary>Lets another process bring a window to the front.</summary>
    /// <param name="processId">The process.</param>
    /// <returns>Whether this process may hand the right on.</returns>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AllowSetForegroundWindow(uint processId);

    /// <summary>Brings a window to the front.</summary>
    /// <param name="hwnd">The window.</param>
    /// <returns>Whether it is there.</returns>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hwnd);

    /// <summary>Returns a value of a window.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="index">Which one.</param>
    /// <returns>The value.</returns>
    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static partial nint GetWindowLongPtr(nint hwnd, int index);

    /// <summary>Changes a value of a window.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="index">Which one.</param>
    /// <param name="value">The value.</param>
    /// <returns>The value before.</returns>
    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    public static partial nint SetWindowLongPtr(nint hwnd, int index, nint value);

    /// <summary>Changes the place, size or order of a window.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="after">The window above it, or a special value.</param>
    /// <param name="x">The left edge.</param>
    /// <param name="y">The top edge.</param>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="flags">What to leave alone.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowPos(nint hwnd, nint after, int x, int y, int width, int height, uint flags);

    /// <summary>Gives memory that is not in use back to Windows: with two times -1, everything that is not touched right after.</summary>
    /// <param name="process">The process; -1 for this one.</param>
    /// <param name="minimum">The least memory.</param>
    /// <param name="maximum">The most memory.</param>
    /// <param name="flags">Zero.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetProcessWorkingSetSizeEx(nint process, nint minimum, nint maximum, uint flags);

    /// <summary>Asks Windows to start this program again after a crash.</summary>
    /// <param name="commandLine">The arguments, without the name of the program.</param>
    /// <param name="flags">When not to do it.</param>
    /// <returns>An HRESULT.</returns>
    [LibraryImport("kernel32.dll", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int RegisterApplicationRestart(string commandLine, uint flags);

    /// <summary>Takes <see cref="RegisterApplicationRestart"/> back.</summary>
    /// <returns>An HRESULT.</returns>
    [LibraryImport("kernel32.dll")]
    public static partial int UnregisterApplicationRestart();

    /// <summary>Ends a process at once, without telling its libraries.</summary>
    /// <param name="process">The process; -1 for this one.</param>
    /// <param name="code">The exit code.</param>
    /// <returns>Whether it worked.</returns>
    [LibraryImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool TerminateProcess(nint process, uint code);

    /// <summary>A Win32 RECT.</summary>
    /// <param name="Left">The left edge.</param>
    /// <param name="Top">The top edge.</param>
    /// <param name="Right">The right edge.</param>
    /// <param name="Bottom">The bottom edge.</param>
    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct NativeRect(int Left, int Top, int Right, int Bottom);

    /// <summary>Requests the small rounded window corners (Windows 11). Failures are ignored (older builds).</summary>
    /// <param name="hwnd">The window handle.</param>
    public static void ApplySmallCorners(nint hwnd)
    {
        var preference = DwmwcpRoundSmall;
        _ = DwmSetWindowAttribute(hwnd, DwmwaWindowCornerPreference, ref preference, sizeof(int));
    }
}
