using PreviewClone.Core.Commands;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Core.Tests;

/// <summary>Shared assertions and fakes.</summary>
internal static class TestSupport
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static void Near(PointD expected, PointD actual, double tolerance = 1e-9)
    {
        Assert.True(
            expected.IsNear(actual, tolerance),
            $"Expected {expected} but got {actual} (tolerance {tolerance}).");
    }

    public static void Near(RectD expected, RectD actual, double tolerance = 1e-9)
    {
        Assert.True(
            expected.IsNear(actual, tolerance),
            $"Expected {expected} but got {actual} (tolerance {tolerance}).");
    }

    public static void Near(double expected, double actual, double tolerance = 1e-9)
    {
        Assert.True(Math.Abs(expected - actual) <= tolerance, $"Expected {expected} but got {actual} (tolerance {tolerance}).");
    }
}

/// <summary>A controllable clock.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    private DateTimeOffset _now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _now.UtcTicks;

    public void Advance(TimeSpan delta) => _now += delta;
}

/// <summary>A command that records its calls in a shared log and can be told to fail.</summary>
internal sealed class RecordingCommand : DocumentCommand
{
    private readonly List<string> _log;

    public RecordingCommand(string name, List<string> log, CommandCategory category = CommandCategory.Structural)
        : base(name, category)
    {
        _log = log;
    }

    public bool FailOnExecute { get; set; }

    public bool FailOnUndo { get; set; }

    public int ExecuteCount { get; private set; }

    public int UndoCount { get; private set; }

    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        if (FailOnExecute)
        {
            _log.Add($"fail-exec:{Description}");
            throw new InvalidOperationException($"{Description} failed to execute.");
        }

        ExecuteCount++;
        _log.Add($"exec:{Description}");
        return ValueTask.CompletedTask;
    }

    public override ValueTask UndoAsync(CancellationToken ct)
    {
        if (FailOnUndo)
        {
            _log.Add($"fail-undo:{Description}");
            throw new InvalidOperationException($"{Description} failed to undo.");
        }

        UndoCount++;
        _log.Add($"undo:{Description}");
        return ValueTask.CompletedTask;
    }
}

/// <summary>A mutable integer target for property commands.</summary>
internal sealed class Counter
{
    public int Value { get; set; }

    public DelegateCommand Add(int delta, string? name = null)
        => new(name ?? $"Add {delta}", CommandCategory.Raster, () => Value += delta, () => Value -= delta);
}
