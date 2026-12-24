using PreviewClone.Core.Abstractions.Rendering;
using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering;

/// <summary>
/// The shared Direct3D 12 objects of one device generation, borrowed from <see cref="D3D12DeviceProvider.SharedDevice"/>
/// (Milestone 4 seam: the 3D renderers create their resources on the canvas device and submit to the same direct queue).
/// Never dispose these objects; rebuild everything created from them when <see cref="D3D12DeviceProvider.DeviceRemoving"/>
/// is raised or <see cref="Generation"/> changes. Query newer interfaces (for example <c>ID3D12Device5</c> for DXR) with
/// <c>QueryInterfaceOrNull</c> and dispose those wrappers yourself.
/// </summary>
/// <param name="Device">The device.</param>
/// <param name="DirectQueue">The shared direct command queue (the canvas renderers submit to it too).</param>
/// <param name="Factory">The DXGI factory the device was created from.</param>
/// <param name="Adapter">The DXGI adapter behind the device.</param>
/// <param name="AdapterInfo">The adapter description.</param>
/// <param name="IsWarp">Whether the device runs on WARP.</param>
/// <param name="Generation">The device generation (starts at 1, incremented after each device-loss recovery).</param>
public sealed record D3D12SharedDevice(
    ID3D12Device Device,
    ID3D12CommandQueue DirectQueue,
    IDXGIFactory4 Factory,
    IDXGIAdapter1 Adapter,
    GpuAdapterInfo AdapterInfo,
    bool IsWarp,
    long Generation);
