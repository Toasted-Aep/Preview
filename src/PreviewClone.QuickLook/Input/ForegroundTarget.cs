using System.Runtime.CompilerServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PreviewClone.QuickLook.Input;

/// <summary>What kind of window Quick Look can work with.</summary>
public enum TargetKind
{
    /// <summary>None: every key belongs to that window.</summary>
    None,

    /// <summary>A File Explorer window.</summary>
    Explorer,

    /// <summary>The desktop.</summary>
    Desktop,

    /// <summary>An Open or Save dialog.</summary>
    FileDialog,
}

/// <summary>The window in front.</summary>
/// <param name="Window">Its handle.</param>
/// <param name="Kind">Its kind.</param>
/// <param name="IsFileListFocused">Whether the list of files has the focus, and not a rename box, the address bar or the search box.</param>
/// <param name="ProcessId">Its process.</param>
public readonly record struct ForegroundTarget(nint Window, TargetKind Kind, bool IsFileListFocused, uint ProcessId)
{
    /// <summary>Gets a value indicating whether a key can be for Quick Look.</summary>
    public bool AcceptsTriggers => Kind != TargetKind.None && IsFileListFocused;

    /// <summary>Returns whether two targets are the same list of files. The desktop has several windows.</summary>
    /// <param name="other">The other one.</param>
    /// <returns><see langword="true"/> for the same one.</returns>
    public bool IsSameList(ForegroundTarget other) => Kind == other.Kind && (Window == other.Window || Kind == TargetKind.Desktop);
}

/// <summary>Looks at the window in front.</summary>
public interface IForegroundInspector
{
    /// <summary>Returns the window in front. Takes microseconds: it asks only Windows, never the other program.</summary>
    /// <returns>The window.</returns>
    ForegroundTarget Inspect();
}

/// <summary>The real <see cref="IForegroundInspector"/>.</summary>
/// <param name="isExcluded">Returns whether the user excluded a program, by the file name of its executable.</param>
public sealed class ForegroundInspector(Func<string, bool>? isExcluded = null) : IForegroundInspector
{
    // While a menu is open, or something is dragged, every key belongs to that.
    private const GUITHREADINFO_FLAGS Busy = GUITHREADINFO_FLAGS.GUI_INMENUMODE | GUITHREADINFO_FLAGS.GUI_POPUPMENUMODE | GUITHREADINFO_FLAGS.GUI_SYSTEMMENUMODE | GUITHREADINFO_FLAGS.GUI_INMOVESIZE;
    private const int DeepestList = 12;

    /// <inheritdoc />
    public ForegroundTarget Inspect() => Inspect(PInvoke.GetForegroundWindow());

    /// <summary>Returns what a top-level window is.</summary>
    /// <param name="window">The window.</param>
    /// <returns>The window with its kind.</returns>
    public ForegroundTarget Inspect(nint window) => Inspect((HWND)window);

    /// <summary>Returns the kind of a top-level window by its class.</summary>
    /// <param name="className">The class.</param>
    /// <returns>The kind.</returns>
    internal static TargetKind GetKind(string className) => className switch
    {
        "CabinetWClass" or "ExploreWClass" => TargetKind.Explorer,
        "Progman" or "WorkerW" => TargetKind.Desktop,
        "#32770" => TargetKind.FileDialog,
        _ => TargetKind.None,
    };

    /// <summary>Returns the class of a window.</summary>
    /// <param name="window">The window.</param>
    /// <returns>The class, or an empty text.</returns>
    [SkipLocalsInit]
    internal static unsafe string GetClassName(HWND window)
    {
        Span<char> buffer = stackalloc char[128];
        fixed (char* p = buffer)
        {
            return new string(p, 0, Math.Max(0, PInvoke.GetClassName(window, p, buffer.Length)));
        }
    }

    /// <summary>Returns the file name of the executable of a process.</summary>
    /// <param name="processId">The process.</param>
    /// <returns>The name, or an empty text.</returns>
    internal static unsafe string GetProcessName(uint processId)
    {
        using var process = PInvoke.OpenProcess_SafeHandle(PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION, false, processId);
        if (process.IsInvalid)
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[1024];
        var length = (uint)buffer.Length;
        return PInvoke.QueryFullProcessImageName(process, PROCESS_NAME_FORMAT.PROCESS_NAME_WIN32, buffer, ref length) ? Path.GetFileName(new string(buffer[..(int)length])) : string.Empty;
    }

    private unsafe ForegroundTarget Inspect(HWND window)
    {
        var kind = window.IsNull ? TargetKind.None : GetKind(GetClassName(window));
        if (kind == TargetKind.None)
        {
            return default;
        }

        uint processId;
        var thread = PInvoke.GetWindowThreadProcessId(window, &processId);
        var info = new GUITHREADINFO { cbSize = (uint)sizeof(GUITHREADINFO) };
        var hasFocusedList = PInvoke.GetGUIThreadInfo(thread, ref info) && (info.flags & Busy) == 0 && info.hwndCapture.IsNull && IsFileList(info.hwndFocus);
        if (isExcluded is not null && isExcluded(GetProcessName(processId)))
        {
            return default;
        }

        return new ForegroundTarget(window, kind, hasFocusedList, processId);
    }

    /// <summary>
    /// The files are in a window below SHELLDLL_DefView. The box in which a name is edited is there too, but has a class of its own;
    /// the address bar, the search box and the folder tree are elsewhere.
    /// </summary>
    private static bool IsFileList(HWND focus)
    {
        if (focus.IsNull || GetClassName(focus) is not ("DirectUIHWND" or "SysListView32" or "SHELLDLL_DefView"))
        {
            return false;
        }

        for (var i = 0; i < DeepestList && !focus.IsNull; i++)
        {
            if (GetClassName(focus) == "SHELLDLL_DefView")
            {
                return true;
            }

            focus = PInvoke.GetParent(focus);
        }

        return false;
    }
}
