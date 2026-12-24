using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Rendering.Internal;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering;

/// <content>
/// Overlay pixels under the glass: <see cref="CanvasOverlayLayer"/>s (the part of the markup overlay that lies under the
/// toolbar) are composited after every other layer by <see cref="OverlayPixelsPass"/>, so the Liquid Glass pass that follows
/// blurs them together with the page.
/// </content>
public sealed unsafe partial class D3D12CanvasRenderer
{
    private readonly OverlayPixelsPass _overlayPass = new();
    private readonly List<CanvasOverlayLayer> _overlayLayers = [];

    /// <inheritdoc />
    /// <remarks>True until the renderer is disposed.</remarks>
    public bool SupportsOverlayLayers
    {
        get
        {
            lock (_sync)
            {
                return !_disposed;
            }
        }
    }

    /// <summary>Gets the number of overlay uploads so far (tests, diagnostics).</summary>
    internal int OverlayUploadCount => _overlayPass.UploadCount;

    /// <summary>Composites the overlay layers collected by <c>RecordCanvas</c> (canvas in the render target state).</summary>
    private void RecordOverlayLayers(FrameContext frame, CpuDescriptorHandle canvasRtv)
    {
        if (_overlayLayers.Count == 0)
        {
            return;
        }

        _overlayPass.Record(
            new OverlayPassContext(
                _context!.Device,
                _commandList!,
                _canvas!,
                canvasRtv,
                _srvHeap!,
                OverlaySrvBase,
                frame.Uploads,
                _width,
                _height,
                PresentsScRgb && _hdrState.IsHdrDisplay,
                _waitForGpuIdle),
            _overlayLayers);
        _overlayLayers.Clear();
    }

    private void InitializeOverlayDescriptors(ID3D12Device device)
        => _overlayPass.ReleaseSizeResources(_srvHeap, device, OverlaySrvBase);

    private void ReleaseOverlaySizeResources()
        => _overlayPass.ReleaseSizeResources(_srvHeap, _context?.Device, OverlaySrvBase);
}
