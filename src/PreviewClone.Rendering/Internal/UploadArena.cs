using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Internal;

/// <summary>A sub-allocation in an upload-heap buffer.</summary>
internal readonly unsafe struct UploadAllocation
{
    /// <summary>Initializes the allocation.</summary>
    /// <param name="resource">The upload buffer.</param>
    /// <param name="offset">The byte offset of the allocation inside <paramref name="resource"/>.</param>
    /// <param name="cpuAddress">The persistently mapped CPU address of the allocation.</param>
    public UploadAllocation(ID3D12Resource resource, ulong offset, byte* cpuAddress)
    {
        Resource = resource;
        Offset = offset;
        CpuAddress = cpuAddress;
    }

    /// <summary>Gets the upload buffer.</summary>
    public ID3D12Resource Resource { get; }

    /// <summary>Gets the byte offset of the allocation inside <see cref="Resource"/>.</summary>
    public ulong Offset { get; }

    /// <summary>Gets the persistently mapped CPU address of the allocation.</summary>
    public byte* CpuAddress { get; }
}

/// <summary>
/// A per-frame linear allocator over persistently mapped upload-heap buffers. One arena belongs to one frame-in-flight
/// slot: it is only <see cref="Reset"/> after that slot's fence completed, which keeps every upload buffer alive until
/// the GPU copy that reads it has finished. Not thread-safe.
/// </summary>
internal sealed unsafe class UploadArena : IDisposable
{
    /// <summary><c>D3D12_TEXTURE_DATA_PLACEMENT_ALIGNMENT</c>: texture footprints in a buffer start at 512-byte offsets.</summary>
    public const ulong PlacementAlignment = 512;

    private const int MaxRetainedChunks = 2;

    private readonly ID3D12Device _device;
    private readonly ulong _chunkSize;
    private readonly string _name;
    private readonly List<Chunk> _chunks = [];
    private int _current;

    /// <summary>Initializes the arena.</summary>
    /// <param name="device">The device.</param>
    /// <param name="chunkSize">The default chunk size in bytes (larger requests get a dedicated chunk).</param>
    /// <param name="name">The debug name prefix.</param>
    public UploadArena(ID3D12Device device, ulong chunkSize, string name)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentOutOfRangeException.ThrowIfZero(chunkSize);
        _device = device;
        _chunkSize = chunkSize;
        _name = name;
    }

    /// <summary>Gets the number of upload buffers currently owned by the arena.</summary>
    public int ChunkCount => _chunks.Count;

    /// <summary>Gets the total size of the owned upload buffers in bytes.</summary>
    public ulong CapacityBytes => _chunks.Aggregate(0UL, static (sum, c) => sum + c.Size);

    /// <summary>Allocates <paramref name="size"/> bytes aligned to <paramref name="alignment"/>.</summary>
    /// <param name="size">The size in bytes.</param>
    /// <param name="alignment">The alignment (a power of two).</param>
    /// <returns>The allocation.</returns>
    public UploadAllocation Allocate(ulong size, ulong alignment = PlacementAlignment)
    {
        ArgumentOutOfRangeException.ThrowIfZero(size);
        if (alignment == 0 || (alignment & (alignment - 1)) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(alignment), alignment, "Alignment must be a power of two.");
        }

        for (; _current < _chunks.Count; _current++)
        {
            var chunk = _chunks[_current];
            var offset = AlignUp(chunk.Used, alignment);
            if (offset + size <= chunk.Size)
            {
                chunk.Used = offset + size;
                return new UploadAllocation(chunk.Resource, offset, chunk.Mapped + offset);
            }
        }

        var created = CreateChunk(Math.Max(_chunkSize, AlignUp(size, alignment)));
        _chunks.Add(created);
        _current = _chunks.Count - 1;
        created.Used = size;
        return new UploadAllocation(created.Resource, 0, created.Mapped);
    }

    /// <summary>
    /// Makes the whole arena available again. Only call once the GPU finished every copy that reads from it. Oversized and
    /// surplus chunks are released so a burst of large uploads does not pin memory forever.
    /// </summary>
    public void Reset()
    {
        var retained = 0;
        for (var i = 0; i < _chunks.Count; i++)
        {
            var chunk = _chunks[i];
            if (chunk.Size > _chunkSize || retained >= MaxRetainedChunks)
            {
                chunk.Release();
                _chunks.RemoveAt(i);
                i--;
                continue;
            }

            chunk.Used = 0;
            retained++;
        }

        _current = 0;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var chunk in _chunks)
        {
            chunk.Release();
        }

        _chunks.Clear();
        _current = 0;
    }

    /// <summary>Rounds <paramref name="value"/> up to a multiple of <paramref name="alignment"/> (a power of two).</summary>
    /// <param name="value">The value.</param>
    /// <param name="alignment">The alignment.</param>
    /// <returns>The aligned value.</returns>
    public static ulong AlignUp(ulong value, ulong alignment) => (value + alignment - 1) & ~(alignment - 1);

    private Chunk CreateChunk(ulong size)
    {
        var resource = _device.CreateCommittedResource(
            HeapType.Upload,
            ResourceDescription.Buffer(size),
            ResourceStates.GenericRead);
        resource.Name = $"{_name} upload chunk ({size} bytes)";
        var mapped = resource.Map<byte>(0);
        return new Chunk(resource, mapped, size);
    }

    private sealed class Chunk(ID3D12Resource resource, byte* mapped, ulong size)
    {
        public ID3D12Resource Resource { get; } = resource;

        public byte* Mapped { get; } = mapped;

        public ulong Size { get; } = size;

        public ulong Used { get; set; }

        public void Release()
        {
            Resource.Unmap(0);
            Resource.Dispose();
        }
    }
}
