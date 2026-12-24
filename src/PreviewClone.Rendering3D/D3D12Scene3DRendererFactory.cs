using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Rendering;

namespace PreviewClone.Rendering3D;

/// <summary>Creates <see cref="D3D12Scene3DRenderer"/> instances on the app's shared Direct3D 12 device.</summary>
public sealed class D3D12Scene3DRendererFactory : IScene3DRendererFactory
{
    private readonly D3D12DeviceProvider _provider;
    private readonly IImageCodecRegistry? _codecs;
    private readonly Func<IScene3DEngine?> _engine;
    private readonly ILoggerFactory? _loggerFactory;

    /// <summary>Creates the factory.</summary>
    /// <param name="provider">The shared device provider.</param>
    /// <param name="codecs">The image codecs used for material textures, or <see langword="null"/>.</param>
    /// <param name="engine">Returns the 3D engine (Storm capability), or <see langword="null"/>.</param>
    /// <param name="loggerFactory">The logger factory, or <see langword="null"/>.</param>
    public D3D12Scene3DRendererFactory(D3D12DeviceProvider provider, IImageCodecRegistry? codecs = null, Func<IScene3DEngine?>? engine = null, ILoggerFactory? loggerFactory = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        _provider = provider;
        _codecs = codecs;
        _engine = engine ?? (static () => null);
        _loggerFactory = loggerFactory;
    }

    /// <inheritdoc />
    public bool IsAvailable(RendererBackend3D backend, out string? reason)
    {
        switch (backend)
        {
            case RendererBackend3D.Direct3D12Pbr:
                try
                {
                    _ = _provider.SharedDevice;
                    reason = null;
                    return true;
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    reason = $"Direct3D 12 is not available: {ex.Message}";
                    return false;
                }

            case RendererBackend3D.OpenUsdStorm:
                reason = StormReason();
                return reason is null;
            case RendererBackend3D.Raytracer:
                reason = Raytracing.RaytracingSupport.UnavailableReason(_provider);
                return reason is null;
            default:
                throw new ArgumentOutOfRangeException(nameof(backend), backend, null);
        }
    }

    /// <inheritdoc />
    public IScene3DRenderer Create(RendererBackend3D backend = RendererBackend3D.Direct3D12Pbr)
    {
        var initial = IsAvailable(backend, out _) ? backend : RendererBackend3D.Direct3D12Pbr;
        return new D3D12Scene3DRenderer(_provider, _codecs, _loggerFactory?.CreateLogger<D3D12Scene3DRenderer>(), initial, StormReason);
    }

    private string? StormReason()
    {
        if (RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
        {
            return Scene3DEngineCapabilities.Arm64Reason;
        }

        var capabilities = _engine()?.Capabilities;
        return capabilities is { StormAvailable: true } ? null : capabilities?.Reason ?? "OpenUSD Storm is not available (the native 3D engine has not provided it).";
    }
}
