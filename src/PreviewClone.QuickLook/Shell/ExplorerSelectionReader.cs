using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.QuickLook;
using PreviewClone.QuickLook.Input;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.System.Variant;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;
using IServiceProvider = Windows.Win32.System.Com.IServiceProvider;

namespace PreviewClone.QuickLook.Shell;

/// <summary>Reads and moves the selection of Explorer, the desktop and file dialogs.</summary>
public interface IExplorerSelectionReader
{
    /// <summary>Raised when the selection in the watched window may have changed. On any thread, and at most a few times a second.</summary>
    event EventHandler? SelectionChanged;

    /// <summary>Reads the selected files.</summary>
    /// <param name="target">The window.</param>
    /// <param name="ct">Cancels the wait, for a program that hangs.</param>
    /// <returns>The files, the last selected first; <see langword="null"/> when nothing on a drive is selected.</returns>
    Task<QuickLookSelection?> ReadAsync(ForegroundTarget target, CancellationToken ct = default);

    /// <summary>Selects the file before or after the one with the focus, as an arrow key would.</summary>
    /// <param name="target">The window.</param>
    /// <param name="steps">How many files forward; negative for back.</param>
    /// <returns>Whether the selection moved.</returns>
    Task<bool> MoveAsync(ForegroundTarget target, int steps);

    /// <summary>Watches the selection of a window, instead of the one before.</summary>
    /// <param name="target">The window, or <see langword="null"/> to stop.</param>
    void Watch(ForegroundTarget? target);
}

/// <summary>
/// Reads Explorer and the desktop through Shell COM (<c>IShellWindows</c> → <c>IShellBrowser</c> → <c>IFolderView2</c>). File dialogs
/// are not in <c>IShellWindows</c>, so there the selected names come from UI Automation and the folder from the dialog's address bar.
/// </summary>
public sealed class ExplorerSelectionReader : IExplorerSelectionReader, IDisposable
{
    /// <summary>More files than this are not read: Ctrl+A in a folder with 100,000 pictures must not block anything.</summary>
    public const int MostFiles = 5000;

    private static readonly TimeSpan s_quiet = TimeSpan.FromMilliseconds(40);
    private readonly ComThread _shell = new("Quick Look shell", isSta: true);
    private readonly ILogger _logger;
    private readonly WinEventWatcher _watcher;
    private readonly Timer _debounce;

    /// <summary>Initializes a new instance of the <see cref="ExplorerSelectionReader"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public ExplorerSelectionReader(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _debounce = new Timer(_ => SelectionChanged?.Invoke(this, EventArgs.Empty));
        _watcher = new WinEventWatcher(() => _debounce.Change(s_quiet, Timeout.InfiniteTimeSpan));
    }

    /// <inheritdoc />
    public event EventHandler? SelectionChanged;

    /// <inheritdoc />
    public Task<QuickLookSelection?> ReadAsync(ForegroundTarget target, CancellationToken ct = default)
        => _shell.InvokeAsync(() => Try(() => target.Kind == TargetKind.FileDialog ? DialogSelection.Read(target.Window) : ReadView(target))).WaitAsync(ct);

    /// <inheritdoc />
    public Task<bool> MoveAsync(ForegroundTarget target, int steps)
        => _shell.InvokeAsync(() => Try(() => target.Kind == TargetKind.FileDialog ? DialogSelection.Move(target.Window, steps) : MoveView(target, steps)));

    /// <inheritdoc />
    public void Watch(ForegroundTarget? target)
    {
        _debounce.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _watcher.Watch(target);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _watcher.Dispose();
        _debounce.Dispose();
        _shell.Dispose();
    }

    /// <summary>Returns the path of an item, or <see langword="null"/> for what is not a file: This PC, a library, the Recycle Bin.</summary>
    /// <param name="item">The item.</param>
    /// <returns>The path.</returns>
    internal static unsafe string? GetPath(IShellItem item)
    {
        PWSTR name = default;
        try
        {
            item.GetDisplayName(SIGDN.SIGDN_FILESYSPATH, &name);
            return name.ToString();
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or NotImplementedException or FileNotFoundException)
        {
            return null;
        }
        finally
        {
            Marshal.FreeCoTaskMem((nint)name.Value);
        }
    }

    private static QuickLookSelection? ReadView(ForegroundTarget target)
    {
        if (GetView(target) is not { } view)
        {
            return null;
        }

        var files = new List<string>();
        try
        {
            view.Items<IShellItemArray>(_SVGIO.SVGIO_SELECTION | _SVGIO.SVGIO_FLAG_VIEWORDER, out var items);
            items.GetCount(out var count);
            for (uint i = 0; i < Math.Min(count, MostFiles); i++)
            {
                items.GetItemAt(i, out var item);
                if (GetPath(item) is { } path)
                {
                    files.Add(path);
                }
            }
        }
        catch (COMException)
        {
            return null; // nothing is selected
        }

        return QuickLookSelection.Create(files, GetFocused(view, files));
    }

    private static string? GetFocused(IFolderView2 view, List<string> selected)
    {
        try
        {
            view.GetFocusedItem(out var index);
            view.GetItem<IShellItem>(index, out var item);
            var path = GetPath(item);
            return path is not null && selected.Contains(path, StringComparer.OrdinalIgnoreCase) ? path : null;
        }
        catch (COMException)
        {
            return null;
        }
    }

    private static bool MoveView(ForegroundTarget target, int steps)
    {
        if (GetView(target) is not { } view)
        {
            return false;
        }

        view.GetFocusedItem(out var focused);
        view.ItemCount(_SVGIO.SVGIO_ALLVIEW, out var count);
        var next = Math.Clamp(focused + steps, 0, Math.Max(0, count - 1));
        if (count == 0 || next == focused)
        {
            return false;
        }

        view.SelectItem(next, (uint)(_SVSIF.SVSI_SELECT | _SVSIF.SVSI_DESELECTOTHERS | _SVSIF.SVSI_ENSUREVISIBLE | _SVSIF.SVSI_FOCUSED));
        return true;
    }

    /// <summary>Finds the list of files of a window. In a window with tabs, that is the list of the tab in front.</summary>
    internal static IFolderView2? GetView(ForegroundTarget target)
    {
        var windows = (IShellWindows)new ShellWindows();
        if (target.Kind == TargetKind.Desktop)
        {
            object empty = null!, location = 0; // CSIDL_DESKTOP
            return GetView(windows.FindWindowSW(in location, in empty, ShellWindowTypeConstants.SWC_DESKTOP, out _, ShellWindowFindWindowOptions.SWFO_NEEDDISPATCH));
        }

        // The tab in front is the first one in z-order. Windows 10 has no tabs, and no such window.
        var tab = PInvoke.FindWindowEx((HWND)target.Window, default, "ShellTabWindowClass", null);
        var count = windows.Count;
        for (var i = 0; i < count; i++)
        {
            object index = i;
            object? window;
            try
            {
                window = windows.Item(index);
            }
            catch (COMException)
            {
                continue; // closed in the meantime
            }

            if (window is null || GetBrowser(window) is not { } browser)
            {
                continue;
            }

            var own = (HWND)browser.GetWindow();
            if (own == (tab.IsNull ? (HWND)target.Window : tab) || (tab.IsNull && PInvoke.GetAncestor(own, GET_ANCESTOR_FLAGS.GA_ROOT) == (HWND)target.Window))
            {
                return GetView(browser);
            }
        }

        return null;
    }

    private static IFolderView2? GetView(object? window) => window is not null && GetBrowser(window) is { } browser ? GetView(browser) : null;

    private static IFolderView2? GetView(IShellBrowser browser)
    {
        try
        {
            return browser.QueryActiveShellView() as IFolderView2;
        }
        catch (COMException)
        {
            return null; // the tab is still opening its folder
        }
    }

    private static IShellBrowser? GetBrowser(object window)
    {
        if (window is not IServiceProvider provider)
        {
            return null;
        }

        try
        {
            provider.QueryService<IShellBrowser>(PInvoke.SID_STopLevelBrowser, out var browser);
            return browser;
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException)
        {
            return null;
        }
    }

    private T? Try<T>(Func<T?> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or IOException or ArgumentException)
        {
            // The window was closed, or its program hangs.
            _logger.LogDebug(ex, "The selection could not be read.");
            return default;
        }
    }

    /// <summary>The selection of an Open or Save dialog, read through UI Automation.</summary>
    private static class DialogSelection
    {
        private const int DeepestElement = 6;

        public static QuickLookSelection? Read(nint dialog)
        {
            var automation = (IUIAutomation)new CUIAutomation8();
            if (GetFolder((HWND)dialog) is not { } folder || GetList(automation, (HWND)dialog) is not { } list
                || list.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionPatternId) is not IUIAutomationSelectionPattern pattern)
            {
                return null;
            }

            var selection = pattern.GetCurrentSelection();
            var names = new List<string>();
            string? focused = null;
            for (var i = 0; i < Math.Min(selection.Length, MostFiles); i++)
            {
                var element = selection.GetElement(i);
                if (FindFile(folder, element.CurrentName.ToString()) is { } path)
                {
                    names.Add(path);
                    focused = element.CurrentHasKeyboardFocus ? path : focused;
                }
            }

            return QuickLookSelection.Create(names, focused);
        }

        public static bool Move(nint dialog, int steps)
        {
            var automation = (IUIAutomation)new CUIAutomation8();
            if (GetList(automation, (HWND)dialog) is not { } list || list.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionPatternId) is not IUIAutomationSelectionPattern pattern)
            {
                return false;
            }

            var selection = pattern.GetCurrentSelection();
            if (selection.Length == 0)
            {
                return false;
            }

            var walker = automation.ControlViewWalker;
            var element = selection.GetElement(selection.Length - 1);
            for (var i = 0; i < Math.Abs(steps); i++)
            {
                var next = steps > 0 ? walker.GetNextSiblingElement(element) : walker.GetPreviousSiblingElement(element);
                if (next?.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId) is null)
                {
                    return false;
                }

                element = next;
            }

            ((IUIAutomationSelectionItemPattern)element.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionItemPatternId)).Select();
            element.SetFocus();
            return true;
        }

        private static IUIAutomationElement? GetList(IUIAutomation automation, HWND dialog)
        {
            var view = FindChild(dialog, "SHELLDLL_DefView");
            if (view.IsNull)
            {
                return null;
            }

            // The focused element is a file, or a part of one. Its list is a few steps up.
            var walker = automation.ControlViewWalker;
            var element = automation.GetFocusedElement();
            for (var i = 0; i < DeepestElement && element is not null; i++)
            {
                if (element.CurrentControlType == UIA_CONTROLTYPE_ID.UIA_ListControlTypeId)
                {
                    return element;
                }

                element = walker.GetParentElement(element);
            }

            return automation.ElementFromHandle(view).FindFirst(TreeScope.TreeScope_Descendants, automation.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_ControlTypePropertyId, (int)UIA_CONTROLTYPE_ID.UIA_ListControlTypeId));
        }

        /// <summary>
        /// The address bar's text is "Address: C:\Users\…" in the language of Windows, or the name of a known folder. The Shell
        /// understands both.
        /// </summary>
        private static string? GetFolder(HWND dialog)
        {
            var bar = FindChild(FindChild(dialog, "Breadcrumb Parent"), "ToolbarWindow32");
            var text = bar.IsNull ? string.Empty : GetText(bar);
            var start = text.IndexOf(": ", StringComparison.Ordinal);
            var name = start < 0 ? text : text[(start + 2)..];
            if (name.Length == 0)
            {
                return null;
            }

            if (Path.IsPathFullyQualified(name))
            {
                return Directory.Exists(name) ? name : null;
            }

            return s_knownFolders.Select(Environment.GetFolderPath).Append(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"))
                .FirstOrDefault(f => f.Length > 0 && string.Equals(GetShellName(f), name, StringComparison.CurrentCultureIgnoreCase));
        }

        private static readonly Environment.SpecialFolder[] s_knownFolders =
        [
            Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolder.MyDocuments, Environment.SpecialFolder.MyPictures,
            Environment.SpecialFolder.MyVideos, Environment.SpecialFolder.MyMusic, Environment.SpecialFolder.UserProfile,
        ];

        private static unsafe string GetShellName(string path)
        {
            PInvoke.SHCreateItemFromParsingName<IShellItem>(path, null, out var item).ThrowOnFailure();
            PWSTR name = default;
            item.GetDisplayName(SIGDN.SIGDN_NORMALDISPLAY, &name);
            try
            {
                return name.ToString();
            }
            finally
            {
                Marshal.FreeCoTaskMem((nint)name.Value);
            }
        }

        /// <summary>Explorer hides known extensions, so a name may be only the first part of the file's name.</summary>
        internal static string? FindFile(string folder, string name)
        {
            var path = Path.Combine(folder, name);
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            {
                return null;
            }

            if (Path.Exists(path))
            {
                return path;
            }

            var candidates = Directory.EnumerateFiles(folder, name + ".*").Where(f => string.Equals(Path.GetFileNameWithoutExtension(f), name, StringComparison.OrdinalIgnoreCase)).Take(2).ToList();
            return candidates.Count == 1 ? candidates[0] : null; // two files with this name: do not guess
        }

        private static unsafe string GetText(HWND window)
        {
            const int Size = 2048;
            var buffer = stackalloc char[Size];
            nuint length;
            PInvoke.SendMessageTimeout(window, PInvoke.WM_GETTEXT, Size, (nint)buffer, SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG, 200, &length);
            return new string(buffer, 0, (int)Math.Min(length, Size - 1));
        }

        private static HWND FindChild(HWND parent, string className)
        {
            HWND found = default;
            if (!parent.IsNull)
            {
                PInvoke.EnumChildWindows(parent, (window, _) =>
                {
                    found = ForegroundInspector.GetClassName(window) == className ? window : default;
                    return found.IsNull;
                }, default);
            }

            return found;
        }
    }
}
