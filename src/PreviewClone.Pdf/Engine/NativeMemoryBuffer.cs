using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Engine;

/// <summary>
/// An owned block of unmanaged memory holding a complete PDF file. PDFium's <c>FPDF_LoadMemDocument64</c> reads the
/// document lazily from this block, so it must outlive the native document; <see cref="NativeDocument"/> keeps a
/// reference (<see cref="SafeHandle.DangerousAddRef"/>) until it closes the document.
/// </summary>
internal sealed unsafe partial class NativeMemoryBuffer : SafeHandle
{
    private const int ReadChunkBytes = 1 << 20;

    private NativeMemoryBuffer(long length)
        : base(0, ownsHandle: true)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(length);
        Length = length;
        SetHandle((nint)NativeMemory.Alloc((nuint)Math.Max(1, length)));
        if (length > 0)
        {
            GC.AddMemoryPressure(length);
        }
    }

    /// <summary>Gets the number of bytes.</summary>
    public long Length { get; }

    /// <summary>Gets the start of the block.</summary>
    public byte* Pointer => (byte*)handle;

    /// <inheritdoc />
    public override bool IsInvalid => handle == 0;

    /// <summary>Copies bytes into a new block.</summary>
    /// <param name="bytes">The content.</param>
    /// <returns>The block.</returns>
    public static NativeMemoryBuffer FromBytes(ReadOnlySpan<byte> bytes)
    {
        var buffer = new NativeMemoryBuffer(bytes.Length);
        bytes.CopyTo(new Span<byte>(buffer.Pointer, bytes.Length));
        return buffer;
    }

    /// <summary>
    /// Reads a whole file into a new block. The file is opened with full sharing and closed before this method returns,
    /// so the document never locks its source (saving back over the same path works).
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The block.</returns>
    public static Task<NativeMemoryBuffer> ReadFileAsync(string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Task.Run(
            () =>
            {
                using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.SequentialScan);
                var length = RandomAccess.GetLength(file);
                var buffer = new NativeMemoryBuffer(length);
                try
                {
                    long offset = 0;
                    while (offset < length)
                    {
                        ct.ThrowIfCancellationRequested();
                        var chunk = (int)Math.Min(ReadChunkBytes, length - offset);
                        var read = RandomAccess.Read(file, new Span<byte>(buffer.Pointer + offset, chunk), offset);
                        if (read == 0)
                        {
                            throw new EndOfStreamException($"The file '{path}' was truncated while it was being read.");
                        }

                        offset += read;
                    }

                    return buffer;
                }
                catch
                {
                    buffer.Dispose();
                    throw;
                }
            },
            ct);
    }

    /// <summary>Returns whether some bytes occur in the content (in its first 2 GB).</summary>
    /// <param name="bytes">The bytes to look for.</param>
    /// <returns>Whether they occur.</returns>
    public bool Contains(ReadOnlySpan<byte> bytes) => new ReadOnlySpan<byte>(Pointer, (int)Math.Min(Length, int.MaxValue)).IndexOf(bytes) >= 0;

    /// <summary>Copies the content to a managed array.</summary>
    /// <returns>The bytes.</returns>
    public byte[] ToArray() => new ReadOnlySpan<byte>(Pointer, checked((int)Length)).ToArray();

    /// <inheritdoc />
    protected override bool ReleaseHandle()
    {
        NativeMemory.Free((void*)handle);
        if (Length > 0)
        {
            GC.RemoveMemoryPressure(Length);
        }

        return true;
    }
}

/// <summary>The async (therefore safe-context) members of <see cref="NativeMemoryBuffer"/>.</summary>
internal sealed partial class NativeMemoryBuffer
{
    /// <summary>Reads a stream to its end into a new block.</summary>
    /// <param name="stream">The stream (not disposed).</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The block.</returns>
    public static async Task<NativeMemoryBuffer> ReadStreamAsync(Stream stream, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(stream);
        using var copy = new MemoryStream();
        await stream.CopyToAsync(copy, ct).ConfigureAwait(false);
        return FromBytes(copy.GetBuffer().AsSpan(0, (int)copy.Length));
    }
}
