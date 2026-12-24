using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using SharpGen.Runtime;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// Waits for the graphics card. <see cref="WaitHandle.WaitOne()"/> must not be used for that on the UI thread: it lets window
/// messages through while it waits. A change of the window size then runs in the middle of a frame, and frees the textures the
/// frame was recorded with, so that the graphics card draws into memory that is gone.
/// </summary>
internal static partial class FenceWait
{
    private const uint Slice = 2000;

    /// <summary>Blocks until a fence reached a value. No message and no other call gets in between.</summary>
    /// <param name="device">The device, asked now and then whether it still exists.</param>
    /// <param name="fence">The fence.</param>
    /// <param name="value">The value.</param>
    /// <param name="signal">An event to wait with. An old signal in it does no harm.</param>
    /// <param name="onSlow">Called every two seconds with the number of the call, or <see langword="null"/>.</param>
    /// <exception cref="SharpGenException">The device was removed.</exception>
    public static void Wait(ID3D12Device device, ID3D12Fence fence, ulong value, AutoResetEvent signal, Action<int>? onSlow = null)
    {
        if (fence.CompletedValue >= value)
        {
            return;
        }

        fence.SetEventOnCompletion(value, signal).CheckError();
        for (var slices = 0; ;)
        {
            var isTimeout = WaitForSingleObject(signal.SafeWaitHandle, Slice) != 0;
            if (fence.CompletedValue >= value)
            {
                return;
            }

            if (isTimeout)
            {
                onSlow?.Invoke(++slices);
                var reason = device.DeviceRemovedReason;
                if (reason.Failure)
                {
                    throw new SharpGenException(reason);
                }
            }
        }
    }

    /// <summary>Waits for an event. No message gets in between.</summary>
    /// <param name="signal">The event.</param>
    /// <param name="milliseconds">How long.</param>
    /// <returns>Whether it was signalled.</returns>
    public static bool IsSignaled(WaitHandle signal, int milliseconds) => WaitForSingleObject(signal.SafeWaitHandle, (uint)milliseconds) == 0;

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial uint WaitForSingleObject(SafeWaitHandle handle, uint milliseconds);
}
