using System.Runtime.InteropServices;

namespace PreviewClone.QuickLook.Shell;

/// <summary>
/// The parts of <c>IShellBrowser</c> that are used. CsWin32 cannot generate it for a library without a fixed processor. The members
/// that are not used only keep the order.
/// </summary>
[ComImport]
[Guid("000214E2-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellBrowser
{
    /// <summary>Returns the window of the browser: a tab in Windows 11, the whole window before.</summary>
    /// <returns>The window.</returns>
    nint GetWindow();

    void ContextSensitiveHelp();

    void InsertMenusSB();

    void SetMenuSB();

    void RemoveMenusSB();

    void SetStatusTextSB();

    void EnableModelessSB();

    void TranslateAcceleratorSB();

    void BrowseObject();

    void GetViewStateStream();

    void GetControlWindow();

    void SendControlMsg();

    /// <summary>Returns the list of files.</summary>
    /// <returns>The view.</returns>
    [return: MarshalAs(UnmanagedType.IUnknown)]
    object QueryActiveShellView();
}
