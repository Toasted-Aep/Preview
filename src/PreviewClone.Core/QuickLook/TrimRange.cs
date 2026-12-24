using System.Globalization;

namespace PreviewClone.Core.QuickLook;

/// <summary>The part of a video or sound file between the two yellow handles. Immutable.</summary>
public sealed record TrimRange
{
    /// <summary>The shortest part that can be kept.</summary>
    public static readonly TimeSpan Shortest = TimeSpan.FromMilliseconds(100);

    /// <summary>Initializes a new instance of the <see cref="TrimRange"/> class with everything kept.</summary>
    /// <param name="duration">The length of the file.</param>
    public TrimRange(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        Duration = duration;
        End = duration;
    }

    /// <summary>Gets the length of the file.</summary>
    public TimeSpan Duration { get; }

    /// <summary>Gets the first moment that is kept.</summary>
    public TimeSpan Start { get; private init; }

    /// <summary>Gets the moment after the last one that is kept.</summary>
    public TimeSpan End { get; private init; }

    /// <summary>Gets the length of what is kept.</summary>
    public TimeSpan Length => End - Start;

    /// <summary>Gets a value indicating whether nothing is cut off.</summary>
    public bool IsEverything => Start == TimeSpan.Zero && End == Duration;

    /// <summary>Moves the left handle.</summary>
    /// <param name="time">The moment.</param>
    /// <returns>The new range.</returns>
    public TrimRange WithStart(TimeSpan time) => this with { Start = Max(TimeSpan.Zero, Min(time, End - LeastLength)) };

    /// <summary>Moves the right handle.</summary>
    /// <param name="time">The moment.</param>
    /// <returns>The new range.</returns>
    public TrimRange WithEnd(TimeSpan time) => this with { End = Min(Duration, Max(time, Start + LeastLength)) };

    /// <summary>Puts both handles back.</summary>
    /// <returns>The range with everything.</returns>
    public TrimRange Revert() => new(Duration);

    /// <summary>Returns the moment playback goes on from: outside the range it starts at the left handle.</summary>
    /// <param name="position">The position of the player.</param>
    /// <returns>The position inside the range.</returns>
    public TimeSpan PlayFrom(TimeSpan position) => position < Start || position >= End ? Start : position;

    /// <summary>Returns the name of a new clip that does not exist yet: <c>Name (Trimmed).mp4</c>, then <c>Name (Trimmed 2).mp4</c>.</summary>
    /// <param name="path">The original.</param>
    /// <param name="exists">Whether a file exists.</param>
    /// <returns>The path of the new clip, next to the original.</returns>
    public static string GetClipPath(string path, Func<string, bool> exists)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        ArgumentNullException.ThrowIfNull(exists);
        var folder = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        for (var number = 1; ; number++)
        {
            var suffix = number == 1 ? "(Trimmed)" : string.Create(CultureInfo.InvariantCulture, $"(Trimmed {number})");
            var candidate = Path.Combine(folder, $"{name} {suffix}{Path.GetExtension(path)}");
            if (!exists(candidate))
            {
                return candidate;
            }
        }
    }

    private TimeSpan LeastLength => Min(Shortest, Duration);

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
