using Microsoft.Win32.SafeHandles;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// Tells when a swap chain takes another frame. Handing over a frame blocks while the desktop has not taken the ones before. For a
/// window that is hidden, or just appears, that is a quarter of a second each time, in which the window could not even be laid out.
/// </summary>
internal sealed class FramePacer : IDisposable
{
    private const uint MostFrames = 2;
    private const int LongestWait = 1000;
    private readonly Lock _gate = new();
    private readonly AutoResetEvent _handle = new(false);
    private RegisteredWaitHandle? _wait;
    private Action? _ready;
    private bool _hasRoom;
    private bool _isDisposed;

    /// <summary>Initializes a new instance of the <see cref="FramePacer"/> class.</summary>
    /// <param name="swapChain">A swap chain that was made with <see cref="SwapChainFlags.FrameLatencyWaitableObject"/>.</param>
    public FramePacer(IDXGISwapChain2 swapChain)
    {
        swapChain.MaximumFrameLatency = MostFrames;
        _handle.SafeWaitHandle.Dispose();
        _handle.SafeWaitHandle = new SafeWaitHandle(swapChain.FrameLatencyWaitableObject, ownsHandle: true);
    }

    /// <summary>Returns whether the next frame would have to wait.</summary>
    /// <param name="ready">Called once, on a pool thread, when there is room for it. Not called when the result is <see langword="false"/>.</param>
    /// <returns><see langword="false"/> when a frame can be shown now.</returns>
    public bool MustWait(Action ready)
    {
        lock (_gate)
        {
            if (_isDisposed || _hasRoom || _wait is null && (_hasRoom = FenceWait.IsSignaled(_handle, 0)))
            {
                return false;
            }

            _ready = ready;
            _wait ??= ThreadPool.RegisterWaitForSingleObject(_handle, (_, _) => OnRoom(), null, LongestWait, executeOnlyOnce: true);
            return true;
        }
    }

    /// <summary>Waits for room when nobody asked with <see cref="MustWait"/> before.</summary>
    public void BeforePresent()
    {
        lock (_gate)
        {
            if (!_hasRoom && _wait is null)
            {
                FenceWait.IsSignaled(_handle, LongestWait);
            }

            _hasRoom = false;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Action? ready;
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            _isDisposed = true;
            _wait?.Unregister(null);
            _handle.Dispose();
            ready = _ready;
            _ready = null;
        }

        if (ready is not null)
        {
            ThreadPool.QueueUserWorkItem(static r => r(), ready, preferLocal: false); // there is another swap chain now, or none
        }
    }

    private void OnRoom()
    {
        Action? ready;
        lock (_gate)
        {
            if (_isDisposed)
            {
                return;
            }

            _wait?.Unregister(null);
            _wait = null;
            _hasRoom = true;
            ready = _ready;
            _ready = null;
        }

        ready?.Invoke();
    }
}
