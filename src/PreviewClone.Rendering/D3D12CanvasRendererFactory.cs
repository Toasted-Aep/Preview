using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.Rendering;

/// <summary>Creates <see cref="D3D12CanvasRenderer"/>s (one per window) on the shared <see cref="D3D12DeviceProvider"/> device.</summary>
public sealed class D3D12CanvasRendererFactory : ICanvasRendererFactory
{
    private readonly D3D12DeviceProvider _provider;
    private readonly D3D12CanvasRendererOptions _options;
    private readonly ILoggerFactory? _loggerFactory;

    /// <summary>Initializes the factory.</summary>
    /// <param name="provider">The shared device provider.</param>
    /// <param name="options">The default renderer options, or <see langword="null"/> for <see cref="D3D12CanvasRendererOptions.Default"/>.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    public D3D12CanvasRendererFactory(D3D12DeviceProvider provider, D3D12CanvasRendererOptions? options = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _options = options ?? D3D12CanvasRendererOptions.Default;
        _options.Validate();
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public ICanvasRenderer Create() => Create(_options);

    /// <summary>Creates a renderer with explicit options (for example a specific <see cref="CanvasOutputMode"/>).</summary>
    /// <param name="options">The options.</param>
    /// <returns>The renderer; the caller owns and disposes it.</returns>
    public D3D12CanvasRenderer Create(D3D12CanvasRendererOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new D3D12CanvasRenderer(_provider, options, _loggerFactory?.CreateLogger<D3D12CanvasRenderer>());
    }
}
