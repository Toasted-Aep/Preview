using Vortice.Direct3D12;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// Our own GPU radix sort (M4-DESIGN §5): 32-bit keys with 32-bit values, 4 passes × 8 bits. Each pass sorts 256-key tiles
/// locally (stable one-bit splits), writes digit-major tile histograms, scans them with a multi-level exclusive prefix sum and
/// scatters. Keys and values are sorted in place in <see cref="Keys"/> / <see cref="Values"/> (all buffers stay in
/// <see cref="ResourceStates.UnorderedAccess"/>).
/// </summary>
internal sealed class GpuRadixSort : IDisposable
{
    public const int Tile = 256;
    private const int ScanBlock = 512;
    private readonly GpuContext _ctx;
    private readonly ID3D12Resource _keysB;
    private readonly ID3D12Resource _valuesB;
    private readonly ID3D12Resource _tileKeys;
    private readonly ID3D12Resource _tileValues;
    private readonly ID3D12Resource _histogram;
    private readonly List<ID3D12Resource> _sums = [];
    private readonly DescriptorBlock _even;
    private readonly DescriptorBlock _odd;

    public GpuRadixSort(GpuContext ctx, int capacity)
    {
        _ctx = ctx;
        Capacity = Math.Max(capacity, Tile);
        var tiles = (Capacity + Tile - 1) / Tile;
        var padded = tiles * Tile;
        Keys = Create(padded, "keys A");
        Values = Create(padded, "values A");
        _keysB = Create(padded, "keys B");
        _valuesB = Create(padded, "values B");
        _tileKeys = Create(padded, "tile keys");
        _tileValues = Create(padded, "tile values");
        var histogram = 256 * tiles;
        _histogram = Create(histogram, "histogram");
        for (var count = histogram; count > 1; count = (count + ScanBlock - 1) / ScanBlock)
        {
            _sums.Add(Create((count + ScanBlock - 1) / ScanBlock, $"scan sums {_sums.Count}"));
        }

        _even = ctx.Srv.Allocate(8);
        _odd = ctx.Srv.Allocate(8);
        WriteTable(_even, Keys, Values, _keysB, _valuesB, padded, histogram);
        WriteTable(_odd, _keysB, _valuesB, Keys, Values, padded, histogram);
    }

    public int Capacity { get; }

    /// <summary>Gets the key buffer (input and sorted output).</summary>
    public ID3D12Resource Keys { get; }

    /// <summary>Gets the value buffer (input and sorted output).</summary>
    public ID3D12Resource Values { get; }

    /// <summary>Records the sort of the first <paramref name="count"/> key/value pairs (ascending, stable).</summary>
    public void Sort(ID3D12GraphicsCommandList list, int count)
    {
        if (count <= 1)
        {
            return;
        }

        if (count > Capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, $"The sort holds {Capacity} keys.");
        }

        var tiles = (uint)((count + Tile - 1) / Tile);
        for (var pass = 0; pass < 4; pass++)
        {
            var constants = new SortConstantsData { Count = (uint)count, Shift = (uint)(pass * 8), TileCount = tiles };
            list.SetComputeRootDescriptorTable(Root.UavTable, (pass & 1) == 0 ? _even.Gpu() : _odd.Gpu());
            list.SetPipelineState(_ctx.Pipeline(PipelineId.SortLocal));
            list.SetComputeRoot32BitConstants(Root.Constants, constants, 0);
            list.Dispatch(tiles, 1, 1);
            UavBarrier(list, _tileKeys, _tileValues, _histogram);
            Scan(list, _histogram, (int)(256 * tiles), 0);
            list.SetComputeRootDescriptorTable(Root.UavTable, (pass & 1) == 0 ? _even.Gpu() : _odd.Gpu());
            list.SetPipelineState(_ctx.Pipeline(PipelineId.SortScatter));
            list.SetComputeRoot32BitConstants(Root.Constants, constants, 0);
            list.Dispatch(tiles, 1, 1);
            UavBarrier(list, Keys, Values, _keysB, _valuesB);
        }
    }

    public void Dispose()
    {
        _even.Dispose();
        _odd.Dispose();
        Keys.Dispose();
        Values.Dispose();
        _keysB.Dispose();
        _valuesB.Dispose();
        _tileKeys.Dispose();
        _tileValues.Dispose();
        _histogram.Dispose();
        foreach (var sums in _sums)
        {
            sums.Dispose();
        }
    }

    private static void UavBarrier(ID3D12GraphicsCommandList list, params ID3D12Resource[] resources)
    {
        foreach (var resource in resources)
        {
            list.ResourceBarrierUnorderedAccessView(resource);
        }
    }

    private void Scan(ID3D12GraphicsCommandList list, ID3D12Resource data, int count, int level)
    {
        var blocks = (count + ScanBlock - 1) / ScanBlock;
        var sums = _sums[level];
        list.SetPipelineState(_ctx.Pipeline(PipelineId.ScanBlocks));
        list.SetComputeRoot32BitConstants(Root.Constants, new SortConstantsData { ScanCount = (uint)count }, 0);
        list.SetComputeRootUnorderedAccessView(Root.Uav0, data.GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(Root.Uav1, sums.GPUVirtualAddress);
        list.Dispatch((uint)blocks, 1, 1);
        UavBarrier(list, data, sums);
        if (blocks <= 1)
        {
            return;
        }

        Scan(list, sums, blocks, level + 1);
        list.SetPipelineState(_ctx.Pipeline(PipelineId.ScanAdd));
        list.SetComputeRoot32BitConstants(Root.Constants, new SortConstantsData { ScanCount = (uint)count }, 0);
        list.SetComputeRootUnorderedAccessView(Root.Uav0, data.GPUVirtualAddress);
        list.SetComputeRootUnorderedAccessView(Root.Uav1, sums.GPUVirtualAddress);
        list.Dispatch((uint)((count + Tile - 1) / Tile), 1, 1);
        UavBarrier(list, data);
    }

    private ID3D12Resource Create(int elements, string name)
        => Gpu.CreateBuffer(_ctx.Device, (ulong)Math.Max(elements, 1) * 4, ResourceStates.UnorderedAccess, "PreviewClone radix " + name, ResourceFlags.AllowUnorderedAccess);

    private void WriteTable(DescriptorBlock table, ID3D12Resource inKeys, ID3D12Resource inValues, ID3D12Resource outKeys, ID3D12Resource outValues, int padded, int histogram)
    {
        var device = _ctx.Device;
        device.CreateUnorderedAccessView(inKeys, null, Gpu.BufferUav(padded, 4), table.Cpu(0));
        device.CreateUnorderedAccessView(inValues, null, Gpu.BufferUav(padded, 4), table.Cpu(1));
        device.CreateUnorderedAccessView(_tileKeys, null, Gpu.BufferUav(padded, 4), table.Cpu(2));
        device.CreateUnorderedAccessView(_tileValues, null, Gpu.BufferUav(padded, 4), table.Cpu(3));
        device.CreateUnorderedAccessView(_histogram, null, Gpu.BufferUav(histogram, 4), table.Cpu(4));
        device.CreateUnorderedAccessView(outKeys, null, Gpu.BufferUav(padded, 4), table.Cpu(5));
        device.CreateUnorderedAccessView(outValues, null, Gpu.BufferUav(padded, 4), table.Cpu(6));
        device.CreateUnorderedAccessView(_histogram, null, Gpu.BufferUav(histogram, 4), table.Cpu(7));
    }
}
