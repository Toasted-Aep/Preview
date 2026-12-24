namespace PreviewClone.Export.IO;

/// <summary>Forwards progress clamped to [0, 1], mapped into a sub-range, and never decreasing.</summary>
internal sealed class MonotonicProgress : IProgress<double>
{
    private readonly IProgress<double>? _inner;
    private readonly double _start;
    private readonly double _span;
    private readonly Lock _gate = new();
    private double _last = double.NegativeInfinity;

    /// <summary>Initializes a new instance of the <see cref="MonotonicProgress"/> class.</summary>
    /// <param name="inner">The receiver (may be null).</param>
    /// <param name="start">Start of the sub-range.</param>
    /// <param name="end">End of the sub-range.</param>
    public MonotonicProgress(IProgress<double>? inner, double start = 0, double end = 1)
    {
        _inner = inner;
        _start = start;
        _span = end - start;
    }

    /// <summary>Creates a child that maps [0, 1] into [<paramref name="start"/>, <paramref name="end"/>] of this range.</summary>
    public MonotonicProgress Slice(double start, double end) => new(this, start, end);

    /// <inheritdoc/>
    public void Report(double value)
    {
        if (_inner is null || double.IsNaN(value))
        {
            return;
        }

        var mapped = _start + (Math.Clamp(value, 0, 1) * _span);
        lock (_gate)
        {
            if (mapped <= _last)
            {
                return;
            }

            _last = mapped;
        }

        _inner.Report(mapped);
    }
}
