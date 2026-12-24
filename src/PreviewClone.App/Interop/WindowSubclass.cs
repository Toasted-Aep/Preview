using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PreviewClone.App.Interop;

/// <summary>
/// Observes the messages of a top-level window through <c>SetWindowSubclass</c> (comctl32). The subclass procedure is
/// an <see cref="UnmanagedCallersOnly"/> static function, so no delegate can be collected while Windows still calls it;
/// the instance is reached through a <see cref="GCHandle"/> passed as the subclass reference data and kept alive until
/// <see cref="Dispose"/> (or <c>WM_NCDESTROY</c>) removes the subclass. Every message is forwarded to
/// <c>DefSubclassProc</c> unchanged: this class only observes.
/// </summary>
internal sealed unsafe partial class WindowSubclass : IDisposable
{
    /// <summary>WM_MOVE.</summary>
    public const uint WmMove = 0x0003;

    /// <summary>WM_ACTIVATE.</summary>
    public const uint WmActivate = 0x0006;

    /// <summary>WM_ACTIVATEAPP.</summary>
    public const uint WmActivateApp = 0x001C;

    /// <summary>WM_NCACTIVATE (the caption switches between active and inactive).</summary>
    public const uint WmNcActivate = 0x0086;

    /// <summary>WM_WINDOWPOSCHANGED.</summary>
    public const uint WmWindowPosChanged = 0x0047;

    /// <summary>WM_DISPLAYCHANGE.</summary>
    public const uint WmDisplayChange = 0x007E;

    /// <summary>WM_DPICHANGED.</summary>
    public const uint WmDpiChanged = 0x02E0;

    private const uint WmNcDestroy = 0x0082;
    private static nuint s_nextId = 0x50434C4E; // 'PCLN'

    private readonly nint _hwnd;
    private readonly nuint _id = s_nextId++; // a window can have several observers; all are made on the UI thread
    private readonly Action<uint, nint, nint> _observer;
    private GCHandle _self;
    private bool _installed;

    /// <summary>Initializes and installs the subclass. Call on the window's UI thread.</summary>
    /// <param name="hwnd">The window.</param>
    /// <param name="observer">Receives (message, wParam, lParam) on the UI thread; exceptions are caught.</param>
    /// <exception cref="System.ComponentModel.Win32Exception">SetWindowSubclass failed.</exception>
    public WindowSubclass(nint hwnd, Action<uint, nint, nint> observer)
    {
        _hwnd = hwnd != 0 ? hwnd : throw new ArgumentException("A window handle is required.", nameof(hwnd));
        _observer = observer ?? throw new ArgumentNullException(nameof(observer));
        _self = GCHandle.Alloc(this);
        if (!SetWindowSubclass(_hwnd, &SubclassProc, _id, (nuint)GCHandle.ToIntPtr(_self)))
        {
            var error = Marshal.GetLastPInvokeError();
            _self.Free();
            throw new System.ComponentModel.Win32Exception(error, "SetWindowSubclass failed.");
        }

        _installed = true;
    }

    /// <summary>Gets or sets the handler of exceptions thrown by the observer (they never cross into native code).</summary>
    public Action<Exception>? ObserverFailed { get; set; }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_installed)
        {
            _installed = false;
            _ = RemoveWindowSubclass(_hwnd, &SubclassProc, _id);
        }

        if (_self.IsAllocated)
        {
            _self.Free();
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint SubclassProc(nint hwnd, uint message, nint wParam, nint lParam, nuint id, nuint refData)
    {
        if (refData != 0 && GCHandle.FromIntPtr((nint)refData).Target is WindowSubclass self)
        {
            try
            {
                self._observer(message, wParam, lParam);
            }
            catch (Exception ex)
            {
                try
                {
                    self.ObserverFailed?.Invoke(ex);
                }
                catch (Exception)
                {
                    // Never let an exception unwind into the window procedure.
                }
            }

            if (message == WmNcDestroy)
            {
                self.Dispose();
            }
        }

        return DefSubclassProc(hwnd, message, wParam, lParam);
    }

    [LibraryImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> subclassProc, nuint id, nuint refData);

    [LibraryImport("comctl32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool RemoveWindowSubclass(nint hwnd, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nuint, nint> subclassProc, nuint id);

    [LibraryImport("comctl32.dll")]
    private static partial nint DefSubclassProc(nint hwnd, uint message, nint wParam, nint lParam);
}
