using PreviewClone.Core.Abstractions.Rendering;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// An immutable snapshot of the shared device objects of one device generation. A new instance replaces the old one after
/// device removal; consumers compare <see cref="Generation"/> to know when to rebuild their resources.
/// </summary>
internal sealed class D3D12DeviceContext
{
    /// <summary>Gets the DXGI factory the device and swap chains are created from.</summary>
    public required IDXGIFactory4 Factory { get; init; }

    /// <summary>Gets the adapter behind <see cref="Device"/>.</summary>
    public required IDXGIAdapter1 AdapterObject { get; init; }

    /// <summary>Gets the shared Direct3D 12 device.</summary>
    public required ID3D12Device Device { get; init; }

    /// <summary>Gets the shared direct command queue (also the "device" of composition swap chains).</summary>
    public required ID3D12CommandQueue DirectQueue { get; init; }

    /// <summary>Gets the adapter description.</summary>
    public required GpuAdapterInfo Adapter { get; init; }

    /// <summary>Gets a value indicating whether the device runs on WARP.</summary>
    public required bool IsWarp { get; init; }

    /// <summary>Gets the device generation (starts at 1, incremented on every recreation).</summary>
    public required long Generation { get; init; }

    /// <summary>Gets the debug info queue, or <see langword="null"/> when the debug layer is not active.</summary>
    public ID3D12InfoQueue? InfoQueue { get; init; }

    /// <summary>Releases every object of this generation (queue first, factory last).</summary>
    public void Release()
    {
        DirectQueue.Dispose();
        InfoQueue?.Dispose();
        Device.Dispose();
        AdapterObject.Dispose();
        Factory.Dispose();
    }
}
