using System.Drawing;
using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.Shell.PropertiesSystem;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PreviewClone.QuickLook.Shell;

/// <summary>
/// Shows a file with the preview of another program, as the preview pane of Explorer does. The code of that program never runs in
/// this process: Windows starts it in a process of its own (prevhost.exe, with few rights), and it only draws into a window of ours.
/// </summary>
/// <remarks>Make and dispose it on the thread of the parent window. The calls run on another thread, because the program can hang.</remarks>
public sealed class PreviewHandler : IDisposable
{
    private const string PreviewHandlerKey = "{8895b1c6-b41f-4c1c-a562-0d564250836f}";
    private static readonly TimeSpan s_patience = TimeSpan.FromSeconds(10);
    private readonly ComThread _thread = new("Preview handler", isSta: false);
    private readonly SynchronizationContext? _windowThread = SynchronizationContext.Current;
    private readonly HWND _window;
    private static readonly HashSet<PreviewHandler> s_open = [];
    private static readonly List<Task> s_unloading = [];
    private IPreviewHandler? _handler;
    private Rectangle _place;
    private bool _isDisposed;

    private unsafe PreviewHandler(nint parent, Rectangle place)
    {
        _place = place;
        using var instance = PInvoke.GetModuleHandle((string?)null);
        _window = PInvoke.CreateWindowEx(
            default, "Static", string.Empty, WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_CLIPCHILDREN | WINDOW_STYLE.WS_CLIPSIBLINGS, place.X, place.Y, place.Width, place.Height, (HWND)parent, null, instance, null);
        if (_window.IsNull)
        {
            Marshal.ThrowExceptionForHR(Marshal.GetHRForLastWin32Error());
        }

        lock (s_open)
        {
            s_open.Add(this);
        }
    }

    /// <summary>Gets the number of windows the other program made.</summary>
    public int WindowCount
    {
        get
        {
            var count = 0;
            PInvoke.EnumChildWindows(_window, (_, _) =>
            {
                count++;
                return true;
            }, 0);
            return count;
        }
    }

    /// <summary>Looks for a program that can show a type of file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>Its class, or <see langword="null"/>.</returns>
    public static unsafe Guid? Find(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var extension = Path.GetExtension(path);
        if (extension.Length < 2)
        {
            return null;
        }

        Span<char> buffer = stackalloc char[64];
        var length = (uint)buffer.Length;
        fixed (char* e = extension)
        fixed (char* extra = PreviewHandlerKey)
        fixed (char* b = buffer)
        {
            return PInvoke.AssocQueryString(ASSOCF.ASSOCF_NOTRUNCATE, ASSOCSTR.ASSOCSTR_SHELLEXTENSION, e, extra, b, &length).Succeeded
                && Guid.TryParse(new string(b), out var id) ? id : null;
        }
    }

    /// <summary>Starts the program and lets it draw the file.</summary>
    /// <param name="handler">The class from <see cref="Find"/>.</param>
    /// <param name="path">The file.</param>
    /// <param name="parent">The window to draw into.</param>
    /// <param name="place">Where in that window, in pixels.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The preview. It is not visible yet.</returns>
    public static async Task<PreviewHandler> OpenAsync(Guid handler, string path, nint parent, Rectangle place, CancellationToken ct)
    {
        var result = new PreviewHandler(parent, place);
        try
        {
            await result._thread.InvokeAsync(() => result.Start(handler, path)).WaitAsync(s_patience, ct);
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    /// <summary>Moves the preview.</summary>
    /// <param name="place">Where it is in the parent, in pixels.</param>
    /// <param name="isVisible">Whether it is visible.</param>
    public void Place(Rectangle place, bool isVisible)
    {
        if (_isDisposed)
        {
            return;
        }

        const SET_WINDOW_POS_FLAGS Flags = SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE;
        PInvoke.SetWindowPos(_window, default, // at the top
             place.X, place.Y, place.Width, place.Height, Flags | (isVisible ? SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW : SET_WINDOW_POS_FLAGS.SWP_HIDEWINDOW));
        if (place.Size != _place.Size)
        {
            _place = place;
            _ = _thread.InvokeAsync(() => _handler?.SetRect(new RECT(0, 0, place.Width, place.Height)));
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_isDisposed)
        {
            return;
        }

        _isDisposed = true;
        lock (s_open)
        {
            s_open.Remove(this);
        }

        PInvoke.SetWindowPos(_window, default, 0, 0, 0, 0, SET_WINDOW_POS_FLAGS.SWP_HIDEWINDOW | SET_WINDOW_POS_FLAGS.SWP_NOMOVE | SET_WINDOW_POS_FLAGS.SWP_NOSIZE | SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
        var unload = _thread.InvokeAsync(() =>
        {
            try
            {
                if (_handler is { } handler)
                {
                    _handler = null;
                    handler.Unload();
                    Marshal.FinalReleaseComObject(handler);
                }
            }
            catch (COMException)
            {
                // The other program ended by itself.
            }
            finally
            {
                // Only now nobody draws into it any more. A window ends on its own thread.
                if (_windowThread is null)
                {
                    PInvoke.PostMessage(_window, PInvoke.WM_CLOSE, default, default);
                }
                else
                {
                    _windowThread.Post(_ => PInvoke.DestroyWindow(_window), null);
                }
            }
        });
        _thread.Dispose();
        lock (s_open)
        {
            s_unloading.RemoveAll(t => t.IsCompleted);
            s_unloading.Add(unload);
        }
    }

    /// <summary>
    /// Ends all previews before this process ends. Otherwise the other programs, for example Word, would stay in memory for minutes.
    /// </summary>
    /// <param name="patience">How long it may take.</param>
    public static void CloseAll(TimeSpan patience)
    {
        PreviewHandler[] open;
        lock (s_open)
        {
            open = [.. s_open];
        }

        foreach (var preview in open)
        {
            preview.Dispose();
        }

        Task[] unloading;
        lock (s_open)
        {
            unloading = [.. s_unloading];
        }

        try
        {
            Task.WaitAll(unloading, patience); // windows of this thread still get messages meanwhile
        }
        catch (AggregateException)
        {
            // It hangs or ended by itself; nothing more can be done.
        }
    }

    private unsafe void Start(Guid id, string path)
    {
        PInvoke.CoCreateInstance(id, null, CLSCTX.CLSCTX_LOCAL_SERVER, out IPreviewHandler handler).ThrowOnFailure();
        _handler = handler;
        Initialize(handler, path);
        var place = new RECT(0, 0, _place.Width, _place.Height);
        handler.SetWindow(_window, place);
        handler.DoPreview();
    }

    /// <summary>A handler takes a stream, an item or a path. With a stream it needs no right to read the file itself.</summary>
    private static unsafe void Initialize(object handler, string path)
    {
        const uint Read = (uint)(STGM.STGM_READ | STGM.STGM_SHARE_DENY_NONE);
        if (handler is IInitializeWithStream withStream)
        {
            PInvoke.SHCreateStreamOnFileEx(path, Read, 0, false, null, out var stream).ThrowOnFailure();
            withStream.Initialize(stream, (uint)STGM.STGM_READ);
        }
        else if (handler is IInitializeWithItem withItem)
        {
            PInvoke.SHCreateItemFromParsingName<IShellItem>(path, null, out var item).ThrowOnFailure();
            withItem.Initialize(item, (uint)STGM.STGM_READ);
        }
        else if (handler is IInitializeWithFile withFile)
        {
            withFile.Initialize(path, (uint)STGM.STGM_READ);
        }
        else
        {
            throw new NotSupportedException("The preview of the other program takes no file.");
        }
    }
}
