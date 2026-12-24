namespace PreviewClone.Rendering;

/// <summary>Options for <see cref="D3D12DeviceProvider"/> (register an instance in DI before <c>AddPreviewCloneRendering</c> to override).</summary>
public sealed class D3D12DeviceOptions
{
    /// <summary>Gets the default options (hardware adapter first, debug layer in DEBUG builds when installed).</summary>
    public static D3D12DeviceOptions Default { get; } = new();

    /// <summary>
    /// Gets a value indicating whether the WARP software adapter is used even when a suitable hardware adapter exists
    /// (deterministic rendering for tests and CI machines without a GPU).
    /// </summary>
    public bool ForceWarp { get; init; }

    /// <summary>
    /// Gets a value indicating whether the D3D12 debug layer, the DXGI debug factory and the info queue are enabled.
    /// Only honoured in DEBUG builds and only when the Graphics Tools optional feature is installed; Release builds never
    /// enable them. The debug layer is process-wide, so it is enabled at most once, before the first device is created.
    /// </summary>
    public bool EnableDebugLayer { get; init; } = true;
}
