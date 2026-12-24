using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace PreviewClone.App.Interop;

/// <summary>
/// Share for HWND-based (non-CoreWindow) apps through <c>IDataTransferManagerInterop</c>
/// (IID 3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8), called through its vtable with no <c>ComImport</c> (AOT-friendly).
/// </summary>
internal static partial class ShareInterop
{
    private const string DataTransferManagerClass = "Windows.ApplicationModel.DataTransfer.DataTransferManager";
    private static readonly Guid IidDataTransferManagerInterop = new(0x3A3DCD6C, 0x3EAB, 0x43DC, 0xBC, 0xDE, 0x45, 0x67, 0x1C, 0xE8, 0x00, 0xC8);
    private static readonly Guid IidDataTransferManager = new(0xa5caee9b, 0x8708, 0x49d1, 0x8d, 0x36, 0x67, 0xd2, 0x5a, 0x8d, 0xa0, 0x0c);

    /// <summary>Gets the <see cref="DataTransferManager"/> of a top-level window.</summary>
    /// <param name="hwnd">The window handle.</param>
    /// <returns>The manager.</returns>
    public static unsafe DataTransferManager GetForWindow(nint hwnd)
    {
        var interop = GetInterop();
        try
        {
            var iid = IidDataTransferManager;
            nint result;
            var vtable = *(nint**)interop;
            // IDataTransferManagerInterop : IUnknown { GetForWindow (slot 3); ShowShareUIForWindow (slot 4) }
            var getForWindow = (delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)vtable[3];
            Marshal.ThrowExceptionForHR(getForWindow(interop, hwnd, &iid, &result));
            try
            {
                return WinRT.MarshalInterface<DataTransferManager>.FromAbi(result);
            }
            finally
            {
                Marshal.Release(result);
            }
        }
        finally
        {
            Marshal.Release(interop);
        }
    }

    /// <summary>Shows the system share sheet for a top-level window.</summary>
    /// <param name="hwnd">The window handle.</param>
    public static unsafe void ShowShareUIForWindow(nint hwnd)
    {
        var interop = GetInterop();
        try
        {
            var vtable = *(nint**)interop;
            var show = (delegate* unmanaged[Stdcall]<nint, nint, int>)vtable[4];
            Marshal.ThrowExceptionForHR(show(interop, hwnd));
        }
        finally
        {
            Marshal.Release(interop);
        }
    }

    private static nint GetInterop()
    {
        Marshal.ThrowExceptionForHR(WindowsCreateString(DataTransferManagerClass, DataTransferManagerClass.Length, out var hstring));
        try
        {
            var iid = IidDataTransferManagerInterop;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstring, in iid, out var factory));
            return factory;
        }
        finally
        {
            _ = WindowsDeleteString(hstring);
        }
    }

    [LibraryImport("combase.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int WindowsCreateString(string sourceString, int length, out nint hstring);

    [LibraryImport("combase.dll")]
    private static partial int WindowsDeleteString(nint hstring);

    [LibraryImport("combase.dll")]
    private static partial int RoGetActivationFactory(nint activatableClassId, in Guid iid, out nint factory);
}
