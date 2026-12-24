namespace PreviewClone.Imaging.Codecs;

/// <summary>
/// A write-only, seekable stream that discards data and records the resulting length, so that an encoder can run to
/// completion and report the exact encoded size without buffering the output. Seeking back (as TIFF and other encoders
/// do to patch headers) is supported; reading is not.
/// </summary>
public sealed class CountingStream : Stream
{
    private long _position;
    private long _length;

    /// <inheritdoc />
    public override bool CanRead => false;

    /// <inheritdoc />
    public override bool CanSeek => true;

    /// <inheritdoc />
    public override bool CanWrite => true;

    /// <inheritdoc />
    public override long Length => _length;

    /// <inheritdoc />
    public override long Position
    {
        get => _position;
        set
        {
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            _position = value;
        }
    }

    /// <inheritdoc />
    public override void Flush()
    {
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException("A counting stream cannot be read.");

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin), origin, "Unknown seek origin."),
        };
        Position = target;
        return _position;
    }

    /// <inheritdoc />
    public override void SetLength(long value)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(value);
        _length = value;
        _position = Math.Min(_position, value);
    }

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count)
    {
        ValidateBufferArguments(buffer, offset, count);
        Advance(count);
    }

    /// <inheritdoc />
    public override void Write(ReadOnlySpan<byte> buffer) => Advance(buffer.Length);

    /// <inheritdoc />
    public override void WriteByte(byte value) => Advance(1);

    private void Advance(int count)
    {
        _position += count;
        _length = Math.Max(_length, _position);
    }
}
