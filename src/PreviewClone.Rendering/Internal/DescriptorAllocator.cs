using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// A fixed-capacity descriptor heap with a free-list allocator. Indices below <c>reservedCount</c> are owned by the
/// renderer (null SRV, canvas SRV) and never handed out. Not thread-safe (owned by one renderer).
/// </summary>
internal sealed class DescriptorAllocator : IDisposable
{
    private readonly Stack<int> _free;
    private readonly bool[] _inUse;

    /// <summary>Creates the heap.</summary>
    /// <param name="device">The device.</param>
    /// <param name="type">The heap type.</param>
    /// <param name="capacity">The number of descriptors.</param>
    /// <param name="shaderVisible">Whether the heap is shader-visible (CBV/SRV/UAV and sampler heaps only).</param>
    /// <param name="reservedCount">The number of leading descriptors reserved for fixed use.</param>
    /// <param name="name">The debug name.</param>
    public DescriptorAllocator(ID3D12Device device, DescriptorHeapType type, int capacity, bool shaderVisible, int reservedCount, string name)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(reservedCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(reservedCount, capacity);

        var description = new DescriptorHeapDescription(
            type,
            (uint)capacity,
            shaderVisible ? DescriptorHeapFlags.ShaderVisible : DescriptorHeapFlags.None,
            0);
        Heap = device.CreateDescriptorHeap(in description);
        Heap.Name = name;
        Capacity = capacity;
        ReservedCount = reservedCount;
        IncrementSize = device.GetDescriptorHandleIncrementSize(type);
        CpuStart = Heap.GetCPUDescriptorHandleForHeapStart();
        GpuStart = shaderVisible ? Heap.GetGPUDescriptorHandleForHeapStart() : default;
        _inUse = new bool[capacity];
        _free = new Stack<int>(capacity - reservedCount);
        for (var i = capacity - 1; i >= reservedCount; i--)
        {
            _free.Push(i);
        }
    }

    /// <summary>Gets the descriptor heap.</summary>
    public ID3D12DescriptorHeap Heap { get; }

    /// <summary>Gets the number of descriptors.</summary>
    public int Capacity { get; }

    /// <summary>Gets the number of reserved leading descriptors.</summary>
    public int ReservedCount { get; }

    /// <summary>Gets the descriptor increment size in bytes.</summary>
    public uint IncrementSize { get; }

    /// <summary>Gets the CPU handle of descriptor 0.</summary>
    public CpuDescriptorHandle CpuStart { get; }

    /// <summary>Gets the GPU handle of descriptor 0 (default for non-shader-visible heaps).</summary>
    public GpuDescriptorHandle GpuStart { get; }

    /// <summary>Gets the number of descriptors that can still be allocated.</summary>
    public int FreeCount => _free.Count;

    /// <summary>Allocates one descriptor.</summary>
    /// <param name="index">The allocated index.</param>
    /// <returns><see langword="false"/> when the heap is full.</returns>
    public bool TryAllocate(out int index)
    {
        if (_free.TryPop(out index))
        {
            _inUse[index] = true;
            return true;
        }

        index = -1;
        return false;
    }

    /// <summary>Returns a descriptor to the free list (the caller guarantees the GPU no longer reads it).</summary>
    /// <param name="index">The index from <see cref="TryAllocate"/>.</param>
    /// <exception cref="ArgumentOutOfRangeException">The index is reserved or out of range.</exception>
    /// <exception cref="InvalidOperationException">The index is not allocated.</exception>
    public void Free(int index)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(index, ReservedCount);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(index, Capacity);
        if (!_inUse[index])
        {
            throw new InvalidOperationException($"Descriptor {index} is not allocated.");
        }

        _inUse[index] = false;
        _free.Push(index);
    }

    /// <summary>Returns the CPU handle of descriptor <paramref name="index"/>.</summary>
    /// <param name="index">The index.</param>
    /// <returns>The handle.</returns>
    public CpuDescriptorHandle GetCpuHandle(int index)
        => new() { Ptr = CpuStart.Ptr + (nuint)((long)index * IncrementSize) };

    /// <summary>Returns the GPU handle of descriptor <paramref name="index"/> (shader-visible heaps only).</summary>
    /// <param name="index">The index.</param>
    /// <returns>The handle.</returns>
    public GpuDescriptorHandle GetGpuHandle(int index)
        => new() { Ptr = GpuStart.Ptr + ((ulong)index * IncrementSize) };

    /// <inheritdoc />
    public void Dispose() => Heap.Dispose();
}
