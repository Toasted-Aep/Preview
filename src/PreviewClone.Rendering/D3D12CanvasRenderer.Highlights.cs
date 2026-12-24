using PreviewClone.Core.Abstractions.Rendering;
using PreviewClone.Core.Geometry;
using PreviewClone.Rendering.Internal;
using Vortice.Direct3D;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering;

/// <content>
/// Milestone 2 dark-aware highlights: <see cref="CanvasHighlightLayer"/>s are screen-composited into the canvas at their
/// position in the scene (after the page tiles beneath them) by <see cref="HighlightScreenPass"/>, so the blend reads the real
/// dark-appearance page pixels. Consecutive highlight layers form one batch.
/// </content>
public sealed unsafe partial class D3D12CanvasRenderer
{
    private readonly HighlightScreenPass _highlightPass = new();
    private readonly List<HighlightBatch> _highlightBatches = [];
    private int _highlightBatchCount;
    private (int Items, int Groups, int Batches) _lastHighlightStatistics;

    /// <inheritdoc />
    /// <remarks>True when the device supports output-merger logic ops (every Direct3D 12 GPU at feature level 11_1 and WARP).</remarks>
    public bool SupportsHighlightLayers
    {
        get
        {
            lock (_sync)
            {
                if (_disposed)
                {
                    return false;
                }

                try
                {
                    EnsureDeviceResources();
                    return _context is { } context && _highlightPass.IsSupported(context.Device);
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    return false;
                }
            }
        }
    }

    /// <summary>Gets the highlight items, non-overlapping groups and batches composited by the last frame (tests, diagnostics).</summary>
    internal (int Items, int Groups, int Batches) LastHighlightStatistics => _lastHighlightStatistics;

    private void BeginHighlightCollection()
    {
        for (var i = 0; i < _highlightBatchCount; i++)
        {
            _highlightBatches[i].Layers.Clear();
        }

        _highlightBatchCount = 0;
        _lastHighlightStatistics = default;
    }

    /// <summary>Queues a visible highlight layer after the draws collected so far.</summary>
    private void CollectHighlight(CanvasHighlightLayer layer, in Matrix2D transform, int width, int height)
    {
        if (!(layer.EffectiveAlpha > 0) || layer.Quads is not { Count: > 0 } || !IsVisible(transform, layer.GetBounds(), width, height))
        {
            return;
        }

        var drawIndex = _draws.Count;
        if (_highlightBatchCount > 0 && _highlightBatches[_highlightBatchCount - 1].DrawIndex == drawIndex)
        {
            _highlightBatches[_highlightBatchCount - 1].Layers.Add(layer);
            return;
        }

        if (_highlightBatches.Count == _highlightBatchCount)
        {
            _highlightBatches.Add(new HighlightBatch());
        }

        var batch = _highlightBatches[_highlightBatchCount++];
        batch.DrawIndex = drawIndex;
        batch.Layers.Add(layer);
    }

    /// <summary>Records the batch queued before draw <paramref name="drawIndex"/>, if any.</summary>
    /// <returns>Whether pipeline state changed (the composite state must be re-bound).</returns>
    private bool RecordHighlightBatches(int drawIndex, FrameContext frame, Vortice.Direct3D12.CpuDescriptorHandle canvasRtv)
    {
        var recorded = false;
        for (var i = 0; i < _highlightBatchCount; i++)
        {
            var batch = _highlightBatches[i];
            if (batch.DrawIndex != drawIndex || batch.Layers.Count == 0)
            {
                continue;
            }

            var context = new HighlightPassContext(
                _context!.Device,
                _commandList!,
                _canvas!,
                canvasRtv,
                _rtvHeap!.GetCpuHandle(HighlightMaskRtvIndex),
                _srvHeap!,
                HighlightSrvBase,
                frame.Uploads,
                _width,
                _height,
                _scene.ViewToScreen);
            if (_highlightPass.Record(in context, batch.Layers))
            {
                recorded = true;
                var (items, groups, batches) = _lastHighlightStatistics;
                _lastHighlightStatistics = (items + _highlightPass.LastItemCount, groups + _highlightPass.LastGroupCount, batches + 1);
            }
        }

        return recorded;
    }

    /// <summary>Re-binds the composite pass state after a highlight batch changed it.</summary>
    private void BindCompositeState(Vortice.Direct3D12.CpuDescriptorHandle canvasRtv, int width, int height)
    {
        var commandList = _commandList!;
        commandList.OMSetRenderTargets(canvasRtv);
        commandList.RSSetViewport(0f, 0f, width, height);
        commandList.RSSetScissorRect(width, height);
        commandList.SetGraphicsRootSignature(_pipeline!.RootSignature);
        commandList.SetPipelineState(_pipeline.CompositePipeline);
        commandList.SetDescriptorHeaps(_srvHeap!.Heap);
        commandList.IASetPrimitiveTopology(PrimitiveTopology.TriangleStrip);
    }

    private void InitializeHighlightDescriptors(ID3D12Device device)
        => _highlightPass.ReleaseSizeResources(_srvHeap, device, HighlightSrvBase);

    private void ReleaseHighlightSizeResources()
        => _highlightPass.ReleaseSizeResources(_srvHeap, _context?.Device, HighlightSrvBase);

    /// <summary>The highlight layers queued before one composite draw.</summary>
    private sealed class HighlightBatch
    {
        public int DrawIndex { get; set; }

        public List<CanvasHighlightLayer> Layers { get; } = [];
    }
}
