using Vortice.Direct3D12;
using Vortice.DXGI;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// Internal seam exposing a renderer's offscreen canvas to later GPU passes on the same device — the Milestone 2 Liquid
/// Glass refraction pass samples it beneath the floating toolbar capsules (SPEC §3). The canvas is linear scRGB with
/// premultiplied alpha in <see cref="Format.R16G16B16A16_Float"/>, sized to the client area in physical pixels.
/// </summary>
/// <remarks>
/// Between frames the canvas is in <see cref="CanvasStateBetweenPasses"/>; a pass that records after the composite pass
/// of a frame must leave it in that state. The SRV lives in <see cref="ShaderResourceHeap"/>, which a pass must bind with
/// <c>SetDescriptorHeaps</c> before using <see cref="CanvasSrvGpuHandle"/>. All members are only valid on the renderer's
/// thread and until <see cref="CanvasRecreated"/> is raised (resize or device loss).
/// </remarks>
internal interface ICanvasTextureSource
{
    /// <summary>Raised after the canvas texture was (re)created; cached handles must be refreshed.</summary>
    event EventHandler? CanvasRecreated;

    /// <summary>Gets the canvas texture, or <see langword="null"/> while the renderer has no size.</summary>
    ID3D12Resource? CanvasTexture { get; }

    /// <summary>Gets the canvas format (always <see cref="Format.R16G16B16A16_Float"/>).</summary>
    Format CanvasFormat { get; }

    /// <summary>Gets the canvas width in physical pixels.</summary>
    int CanvasWidth { get; }

    /// <summary>Gets the canvas height in physical pixels.</summary>
    int CanvasHeight { get; }

    /// <summary>Gets the resource state the canvas is in between passes.</summary>
    ResourceStates CanvasStateBetweenPasses { get; }

    /// <summary>Gets the shader-visible CBV/SRV/UAV heap holding the canvas SRV.</summary>
    ID3D12DescriptorHeap? ShaderResourceHeap { get; }

    /// <summary>Gets the GPU handle of the canvas SRV inside <see cref="ShaderResourceHeap"/>.</summary>
    GpuDescriptorHandle CanvasSrvGpuHandle { get; }

    /// <summary>Gets the device generation the canvas belongs to.</summary>
    long DeviceGeneration { get; }
}
