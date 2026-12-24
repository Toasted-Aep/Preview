using System.Runtime.InteropServices;
using Microsoft.UI.Xaml.Controls;
using WinRT;

namespace PreviewClone.App.Interop;

/// <summary>
/// AOT-friendly access to <c>ISwapChainPanelNative</c> (IID 63aad0b8-7c24-40ff-85a8-640d944cc325): the panel's WinRT
/// object is queried for the interface and <c>SetSwapChain</c> (vtable slot 3) is called through a function pointer, with
/// no <c>ComImport</c> or runtime marshalling.
/// </summary>
internal static class SwapChainPanelNative
{
    private static readonly Guid IidSwapChainPanelNative = new(0x63aad0b8, 0x7c24, 0x40ff, 0x85, 0xa8, 0x64, 0x0d, 0x94, 0x4c, 0xc3, 0x25);

    /// <summary>Attaches (or, with <see cref="IntPtr.Zero"/>, detaches) a composition swap chain to the panel.</summary>
    /// <param name="panel">The panel.</param>
    /// <param name="swapChain">An <c>IDXGISwapChain1*</c> created for composition, or zero.</param>
    /// <exception cref="COMException">The panel rejected the swap chain.</exception>
    public static unsafe void SetSwapChain(SwapChainPanel panel, nint swapChain)
    {
        ArgumentNullException.ThrowIfNull(panel);
        var thisPtr = ((IWinRTObject)panel).NativeObject.ThisPtr;
        var iid = IidSwapChainPanelNative;
        Marshal.ThrowExceptionForHR(Marshal.QueryInterface(thisPtr, in iid, out var native));
        try
        {
            // ISwapChainPanelNative : IUnknown { HRESULT SetSwapChain(IDXGISwapChain*) } -> slot 3.
            var vtable = *(nint**)native;
            var setSwapChain = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[3];
            Marshal.ThrowExceptionForHR(setSwapChain(native, swapChain));
        }
        finally
        {
            Marshal.Release(native);
        }
    }
}
