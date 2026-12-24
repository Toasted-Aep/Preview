namespace PreviewClone.QuickLook.Content;

/// <summary>Reads from another stream until the user goes on to something else, or until more was read than an entry of an archive can need.</summary>
/// <param name="inner">The stream; it stays open.</param>
/// <param name="ct">Cancels it.</param>
internal sealed class WatchedStream(Stream inner, CancellationToken ct) : Stream
{
    private long _left = long.MaxValue;

    /// <inheritdoc />
    public override bool CanRead => true;

    /// <inheritdoc />
    public override bool CanSeek => inner.CanSeek;

    /// <inheritdoc />
    public override bool CanWrite => false;

    /// <inheritdoc />
    public override long Length => inner.Length;

    /// <inheritdoc />
    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    /// <summary>Says how much may be read from here on.</summary>
    /// <param name="length">The number of bytes.</param>
    public void Allow(long length) => _left = length;

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ct.ThrowIfCancellationRequested();
        var read = inner.Read(buffer);
        _left -= read;
        return _left >= 0 ? read : throw new InvalidDataException("The archive is damaged.");
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
