using System.Runtime.CompilerServices;
using SharpGen.Runtime;
using Vortice.Direct3D12;
using Vortice.DXGI;

using PreviewClone.Rendering.Internal;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>
/// A point on the GPU timeline: everything recorded up to a canvas frame serial (frames submitted by the canvas renderer)
/// and up to an own fence value (immediate submissions of the 3D renderer).
/// </summary>
/// <param name="CanvasSerial">The canvas frame serial.</param>
/// <param name="Fence">The own fence value.</param>
internal readonly record struct GpuToken(long CanvasSerial, ulong Fence);

/// <summary>
/// Tracks completion of the GPU work that may reference the renderer's resources: canvas frames (completion learned from
/// <c>CanvasContentContext.CompletedFrameSerial</c>) and the renderer's own submissions (a fence on the shared direct queue).
/// Released objects are disposed only once every frame that could still use them has completed.
/// </summary>
internal sealed class GpuTimeline : IDisposable
{
    private readonly ID3D12Device _device;
    private readonly ID3D12CommandQueue _queue;
    private readonly ID3D12Fence _fence;
    private readonly AutoResetEvent _event = new(false);
    private readonly List<(GpuToken Token, IDisposable Item)> _deferred = [];
    private ulong _lastSignaled;
    private long _lastCanvasRecorded;
    private long _completedCanvas;
    private bool _inImmediate;
    private bool _inCanvas;

    public GpuTimeline(ID3D12Device device, ID3D12CommandQueue queue)
    {
        _device = device;
        _queue = queue;
        _fence = device.CreateFence(0, FenceFlags.None);
        _fence.Name = "PreviewClone 3D fence";
    }

    /// <summary>Gets the token covering everything recorded so far (including the open command list).</summary>
    public GpuToken CurrentToken => new(_lastCanvasRecorded, _inImmediate ? _lastSignaled + 1 : _lastSignaled);

    public void BeginCanvasFrame(long serial, long completedSerial)
    {
        _lastCanvasRecorded = Math.Max(_lastCanvasRecorded, serial);
        _completedCanvas = Math.Max(_completedCanvas, completedSerial);
        _inCanvas = true;
        Collect();
    }

    public void EndCanvasFrame() => _inCanvas = false;

    public void BeginImmediate()
    {
        _inImmediate = true;
        Collect();
    }

    /// <summary>Signals the fence after an immediate submission and returns its value.</summary>
    public ulong SignalImmediate()
    {
        var value = ++_lastSignaled;
        _queue.Signal(_fence, value).CheckError();
        _inImmediate = false;
        return value;
    }

    public bool IsComplete(GpuToken token) => token.CanvasSerial <= _completedCanvas && token.Fence <= _fence.CompletedValue;

    /// <summary>Disposes <paramref name="item"/> once the work recorded so far has completed.</summary>
    public void Release(IDisposable? item)
    {
        if (item is not null)
        {
            _deferred.Add((CurrentToken, item));
        }
    }

    public void Collect()
    {
        for (var i = 0; i < _deferred.Count; i++)
        {
            if (IsComplete(_deferred[i].Token))
            {
                _deferred[i].Item.Dispose();
                _deferred.RemoveAt(i--);
            }
        }
    }

    public void Wait(ulong value) => FenceWait.Wait(_device, _fence, value, _event);

    /// <summary>Waits for every submitted command list (canvas frames before the one being recorded included).</summary>
    public void WaitIdle()
    {
        var value = ++_lastSignaled;
        _queue.Signal(_fence, value).CheckError();
        Wait(value);
        _completedCanvas = Math.Max(_completedCanvas, _inCanvas ? _lastCanvasRecorded - 1 : _lastCanvasRecorded);
        Collect();
    }

    public void Dispose()
    {
        try
        {
            if (_device.DeviceRemovedReason.Success)
            {
                var value = ++_lastSignaled;
                _queue.Signal(_fence, value).CheckError();
                Wait(value);
            }
        }
        catch (SharpGenException)
        {
            // Device lost: nothing is executing any more.
        }

        foreach (var (_, item) in _deferred)
        {
            item.Dispose();
        }

        _deferred.Clear();
        _fence.Dispose();
        _event.Dispose();
    }
}

/// <summary>A descriptor heap with a first-fit block allocator.</summary>
internal sealed class DescriptorHeap : IDisposable
{
    private readonly List<(int Start, int Count)> _free;

    public DescriptorHeap(ID3D12Device device, DescriptorHeapType type, int capacity, bool shaderVisible, string name)
    {
        var description = new DescriptorHeapDescription(type, (uint)capacity, shaderVisible ? DescriptorHeapFlags.ShaderVisible : DescriptorHeapFlags.None, 0);
        Heap = device.CreateDescriptorHeap(in description);
        Heap.Name = name;
        Increment = device.GetDescriptorHandleIncrementSize(type);
        CpuStart = Heap.GetCPUDescriptorHandleForHeapStart();
        GpuStart = shaderVisible ? Heap.GetGPUDescriptorHandleForHeapStart() : default;
        Capacity = capacity;
        _free = [(0, capacity)];
    }

    public ID3D12DescriptorHeap Heap { get; }

    public uint Increment { get; }

    public CpuDescriptorHandle CpuStart { get; }

    public GpuDescriptorHandle GpuStart { get; }

    public int Capacity { get; }

    public CpuDescriptorHandle Cpu(int index) => new() { Ptr = CpuStart.Ptr + (nuint)((long)index * Increment) };

    public GpuDescriptorHandle Gpu(int index) => new() { Ptr = GpuStart.Ptr + ((ulong)index * Increment) };

    public DescriptorBlock Allocate(int count)
    {
        for (var i = 0; i < _free.Count; i++)
        {
            var (start, size) = _free[i];
            if (size >= count)
            {
                if (size == count)
                {
                    _free.RemoveAt(i);
                }
                else
                {
                    _free[i] = (start + count, size - count);
                }

                return new DescriptorBlock(this, start, count);
            }
        }

        throw new InvalidOperationException($"The descriptor heap '{Heap.Name}' is full ({Capacity} descriptors).");
    }

    public void Free(int start, int count)
    {
        var index = 0;
        while (index < _free.Count && _free[index].Start < start)
        {
            index++;
        }

        _free.Insert(index, (start, count));
        if (index + 1 < _free.Count && _free[index].Start + _free[index].Count == _free[index + 1].Start)
        {
            _free[index] = (_free[index].Start, _free[index].Count + _free[index + 1].Count);
            _free.RemoveAt(index + 1);
        }

        if (index > 0 && _free[index - 1].Start + _free[index - 1].Count == _free[index].Start)
        {
            _free[index - 1] = (_free[index - 1].Start, _free[index - 1].Count + _free[index].Count);
            _free.RemoveAt(index);
        }
    }

    public void Dispose() => Heap.Dispose();
}

/// <summary>A contiguous range of descriptors; disposing returns it to its heap.</summary>
internal sealed class DescriptorBlock(DescriptorHeap heap, int start, int count) : IDisposable
{
    private bool _freed;

    public int Start { get; } = start;

    public int Count { get; } = count;

    public CpuDescriptorHandle Cpu(int offset = 0) => heap.Cpu(Start + offset);

    public GpuDescriptorHandle Gpu(int offset = 0) => heap.Gpu(Start + offset);

    public void Dispose()
    {
        if (!_freed)
        {
            _freed = true;
            heap.Free(Start, Count);
        }
    }
}

/// <summary>A CPU-writable upload allocation.</summary>
/// <param name="resource">The upload buffer.</param>
/// <param name="offset">The byte offset in <paramref name="resource"/>.</param>
/// <param name="cpu">The CPU address.</param>
/// <param name="gpu">The GPU virtual address.</param>
internal readonly unsafe struct UploadAllocation(ID3D12Resource resource, ulong offset, byte* cpu, ulong gpu)
{
    public ID3D12Resource Resource { get; } = resource;

    public ulong Offset { get; } = offset;

    public byte* Cpu { get; } = cpu;

    public ulong Gpu { get; } = gpu;

    public Span<byte> Span(int length) => new(Cpu, length);
}

/// <summary>
/// Linear sub-allocation from persistently mapped upload buffers. A full chunk is retired through the timeline and pooled
/// again once the GPU has finished with it.
/// </summary>
internal sealed unsafe class UploadRing : IDisposable
{
    private const ulong ChunkSize = 8UL << 20;
    private readonly ID3D12Device _device;
    private readonly GpuTimeline _timeline;
    private readonly Stack<Chunk> _pool = new();
    private Chunk? _current;

    public UploadRing(ID3D12Device device, GpuTimeline timeline)
    {
        _device = device;
        _timeline = timeline;
    }

    public UploadAllocation Allocate(ulong size, ulong alignment = 256)
    {
        size = Math.Max(size, 1);
        if (_current is { } chunk)
        {
            var offset = Align(chunk.Offset, alignment);
            if (offset + size <= chunk.Size)
            {
                chunk.Offset = offset + size;
                return new UploadAllocation(chunk.Resource, offset, chunk.Mapped + offset, chunk.Resource.GPUVirtualAddress + offset);
            }

            _timeline.Release(chunk);
            _current = null;
        }

        if (size > ChunkSize / 2)
        {
            var dedicated = new Chunk(this, CreateBuffer(Align(size, 65536)), pooled: false);
            _timeline.Release(dedicated);
            return new UploadAllocation(dedicated.Resource, 0, dedicated.Mapped, dedicated.Resource.GPUVirtualAddress);
        }

        _current = _pool.Count > 0 ? _pool.Pop() : new Chunk(this, CreateBuffer(ChunkSize), pooled: true);
        _current.Offset = size;
        return new UploadAllocation(_current.Resource, 0, _current.Mapped, _current.Resource.GPUVirtualAddress);
    }

    /// <summary>Copies <paramref name="data"/> into a new allocation.</summary>
    public UploadAllocation Upload<T>(ReadOnlySpan<T> data, ulong alignment = 256)
        where T : unmanaged
    {
        var bytes = (ulong)data.Length * (ulong)sizeof(T);
        var allocation = Allocate(bytes, alignment);
        fixed (T* source = data)
        {
            Buffer.MemoryCopy(source, allocation.Cpu, (long)bytes, (long)bytes);
        }

        return allocation;
    }

    public UploadAllocation UploadValue<T>(in T value, ulong alignment = 256)
        where T : unmanaged
        => Upload(new ReadOnlySpan<T>(in value), alignment);

    public void Dispose()
    {
        _current?.DisposeResource();
        _current = null;
        while (_pool.Count > 0)
        {
            _pool.Pop().DisposeResource();
        }
    }

    private static ulong Align(ulong value, ulong alignment) => (value + alignment - 1) / alignment * alignment;

    private ID3D12Resource CreateBuffer(ulong size)
    {
        var resource = _device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(size), ResourceStates.GenericRead);
        resource.Name = "PreviewClone 3D upload";
        return resource;
    }

    private sealed class Chunk(UploadRing owner, ID3D12Resource resource, bool pooled) : IDisposable
    {
        public ID3D12Resource Resource { get; } = resource;

        public byte* Mapped { get; } = resource.Map<byte>(0);

        public ulong Size { get; } = resource.Description.Width;

        public ulong Offset { get; set; }

        public void Dispose()
        {
            if (pooled && owner._pool.Count < 6)
            {
                Offset = 0;
                owner._pool.Push(this);
            }
            else
            {
                DisposeResource();
            }
        }

        public void DisposeResource()
        {
            Resource.Unmap(0);
            Resource.Dispose();
        }
    }
}

/// <summary>Creation and upload helpers.</summary>
internal static unsafe class Gpu
{
    public const ResourceStates ReadState = ResourceStates.AllShaderResource | ResourceStates.VertexAndConstantBuffer | ResourceStates.IndexBuffer;

    public static ID3D12Resource CreateBuffer(ID3D12Device device, ulong size, ResourceStates state, string name, ResourceFlags flags = ResourceFlags.None)
    {
        var resource = device.CreateCommittedResource(HeapType.Default, ResourceDescription.Buffer(Math.Max(size, 16), flags), state);
        resource.Name = name;
        return resource;
    }

    /// <summary>Creates a default-heap buffer and records the copy of <paramref name="data"/> into it (ends in <paramref name="finalState"/>).</summary>
    public static ID3D12Resource CreateBuffer<T>(ID3D12Device device, ID3D12GraphicsCommandList list, UploadRing uploads, ReadOnlySpan<T> data, ResourceStates finalState, string name, ResourceFlags flags = ResourceFlags.None)
        where T : unmanaged
    {
        var bytes = (ulong)data.Length * (ulong)sizeof(T);
        var resource = CreateBuffer(device, bytes, ResourceStates.CopyDest, name, flags);
        if (bytes > 0)
        {
            var allocation = uploads.Upload(data, 16);
            list.CopyBufferRegion(resource, 0, allocation.Resource, allocation.Offset, bytes);
        }

        list.ResourceBarrierTransition(resource, ResourceStates.CopyDest, finalState);
        return resource;
    }

    public static ID3D12Resource CreateTexture2D(ID3D12Device device, Format format, int width, int height, int arraySize, int mips, ResourceFlags flags, ResourceStates state, string name, int samples = 1, ClearValue? clear = null)
    {
        var description = ResourceDescription.Texture2D(format, (uint)width, (uint)height, (ushort)arraySize, (ushort)mips, (uint)samples, 0, flags);
        var resource = device.CreateCommittedResource(HeapType.Default, description, state, clear);
        resource.Name = name;
        return resource;
    }

    /// <summary>Records the upload of tightly packed subresource data (mip-major per array slice as D3D12 orders subresources).</summary>
    public static void UploadSubresources(ID3D12Device device, ID3D12GraphicsCommandList list, UploadRing uploads, ID3D12Resource texture, IReadOnlyList<byte[]> subresources)
    {
        var description = texture.Description;
        var count = subresources.Count;
        var layouts = new PlacedSubresourceFootPrint[count];
        var rows = new uint[count];
        var rowSizes = new ulong[count];
        device.GetCopyableFootprints(description, 0, (uint)count, 0, layouts, rows, rowSizes, out var total);
        var allocation = uploads.Allocate(total, 512);
        for (var s = 0; s < count; s++)
        {
            var layout = layouts[s];
            var source = subresources[s];
            var rowBytes = (int)rowSizes[s];
            var depth = Math.Max(1, (int)layout.Footprint.Depth);
            var sliceRows = (int)rows[s];
            for (var z = 0; z < depth; z++)
            {
                for (var y = 0; y < sliceRows; y++)
                {
                    var sourceOffset = ((z * sliceRows) + y) * rowBytes;
                    if (sourceOffset + rowBytes > source.Length)
                    {
                        break;
                    }

                    var destination = allocation.Cpu + layout.Offset + ((ulong)z * layout.Footprint.RowPitch * (ulong)sliceRows) + ((ulong)y * layout.Footprint.RowPitch);
                    source.AsSpan(sourceOffset, rowBytes).CopyTo(new Span<byte>(destination, rowBytes));
                }
            }

            layout.Offset += allocation.Offset;
            list.CopyTextureRegion(new TextureCopyLocation(texture, (uint)s), 0, 0, 0, new TextureCopyLocation(allocation.Resource, layout), null);
        }
    }

    public static ShaderResourceViewDescription BufferSrv(int elements, int stride) => new()
    {
        Format = Format.Unknown,
        ViewDimension = ShaderResourceViewDimension.Buffer,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Buffer = new BufferShaderResourceView { FirstElement = 0, NumElements = (uint)elements, StructureByteStride = (uint)stride },
    };

    public static UnorderedAccessViewDescription BufferUav(int elements, int stride) => new()
    {
        Format = Format.Unknown,
        ViewDimension = UnorderedAccessViewDimension.Buffer,
        Buffer = new BufferUnorderedAccessView { FirstElement = 0, NumElements = (uint)elements, StructureByteStride = (uint)stride },
    };

    public static ShaderResourceViewDescription Texture2DSrv(Format format, int mips = -1, int mostDetailed = 0) => new()
    {
        Format = format,
        ViewDimension = ShaderResourceViewDimension.Texture2D,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Texture2D = new Texture2DShaderResourceView { MostDetailedMip = (uint)mostDetailed, MipLevels = unchecked((uint)mips) },
    };

    public static ShaderResourceViewDescription Texture2DArraySrv(Format format, int arraySize, int mostDetailed = 0, int mips = -1) => new()
    {
        Format = format,
        ViewDimension = ShaderResourceViewDimension.Texture2DArray,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Texture2DArray = new Texture2DArrayShaderResourceView { MostDetailedMip = (uint)mostDetailed, MipLevels = unchecked((uint)mips), FirstArraySlice = 0, ArraySize = (uint)arraySize },
    };

    public static ShaderResourceViewDescription CubeSrv(Format format) => new()
    {
        Format = format,
        ViewDimension = ShaderResourceViewDimension.TextureCube,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        TextureCube = new TextureCubeShaderResourceView { MostDetailedMip = 0, MipLevels = uint.MaxValue },
    };

    public static ShaderResourceViewDescription Texture3DSrv(Format format) => new()
    {
        Format = format,
        ViewDimension = ShaderResourceViewDimension.Texture3D,
        Shader4ComponentMapping = ShaderComponentMapping.Default,
        Texture3D = new Texture3DShaderResourceView { MostDetailedMip = 0, MipLevels = 1 },
    };

    public static UnorderedAccessViewDescription Texture2DArrayUav(Format format, int mip, int arraySize) => new()
    {
        Format = format,
        ViewDimension = UnorderedAccessViewDimension.Texture2DArray,
        Texture2DArray = new Texture2DArrayUnorderedAccessView { MipSlice = (uint)mip, FirstArraySlice = 0, ArraySize = (uint)arraySize },
    };

    public static UnorderedAccessViewDescription Texture2DUav(Format format) => new()
    {
        Format = format,
        ViewDimension = UnorderedAccessViewDimension.Texture2D,
        Texture2D = new Texture2DUnorderedAccessView { MipSlice = 0 },
    };

    /// <summary>Writes a null Texture2D SRV (reads return 0).</summary>
    public static void NullTexture2D(ID3D12Device device, CpuDescriptorHandle handle)
        => device.CreateShaderResourceView(null, Texture2DSrv(Format.R8G8B8A8_UNorm, 1), handle);

    public static void Barrier(ID3D12GraphicsCommandList list, ID3D12Resource resource, ResourceStates before, ResourceStates after)
    {
        if (before != after)
        {
            list.ResourceBarrierTransition(resource, before, after);
        }
    }

    public static int SizeOf<T>()
        where T : unmanaged
        => Unsafe.SizeOf<T>();
}
