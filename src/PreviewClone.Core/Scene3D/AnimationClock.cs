using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Scene3D;

/// <summary>
/// The deterministic animation clock behind the scrubber (M4-DESIGN §1, §6): play/pause (Space), looping by default,
/// <see cref="PlayOnce"/> (Alt-click Play) stopping at the end, stepping and scrubbing by time code, and seconds ⇄ time
/// codes at the stage's <see cref="TimeCodesPerSecond"/>. Time only moves through <see cref="Advance"/>, so the caller owns
/// the timer and tests are exact.
/// </summary>
public sealed class AnimationClock
{
    /// <summary>Initializes a stopped clock at the start of a range.</summary>
    /// <param name="startTimeCode">The first time code.</param>
    /// <param name="endTimeCode">The last time code (not before the start).</param>
    /// <param name="timeCodesPerSecond">The playback rate (positive).</param>
    /// <exception cref="ArgumentOutOfRangeException">The range or rate is invalid.</exception>
    public AnimationClock(double startTimeCode, double endTimeCode, double timeCodesPerSecond)
    {
        if (!double.IsFinite(startTimeCode) || !double.IsFinite(endTimeCode) || endTimeCode < startTimeCode)
        {
            throw new ArgumentOutOfRangeException(nameof(endTimeCode), "The time range must be finite and not reversed.");
        }

        if (!(timeCodesPerSecond > 0) || !double.IsFinite(timeCodesPerSecond))
        {
            throw new ArgumentOutOfRangeException(nameof(timeCodesPerSecond), timeCodesPerSecond, "The rate must be positive.");
        }

        StartTimeCode = startTimeCode;
        EndTimeCode = endTimeCode;
        TimeCodesPerSecond = timeCodesPerSecond;
        CurrentTimeCode = startTimeCode;
    }

    /// <summary>Gets the first time code.</summary>
    public double StartTimeCode { get; }

    /// <summary>Gets the last time code.</summary>
    public double EndTimeCode { get; }

    /// <summary>Gets the playback rate.</summary>
    public double TimeCodesPerSecond { get; }

    /// <summary>Gets the current time code.</summary>
    public double CurrentTimeCode { get; private set; }

    /// <summary>Gets a value indicating whether playback is running.</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>Gets a value indicating whether the current playback stops at the end instead of looping.</summary>
    public bool PlayOnce { get; private set; }

    /// <summary>Gets a value indicating whether the range is animated (the scrubber is shown).</summary>
    public bool HasAnimation => EndTimeCode > StartTimeCode;

    /// <summary>Gets the range duration in seconds.</summary>
    public double DurationSeconds => (EndTimeCode - StartTimeCode) / TimeCodesPerSecond;

    /// <summary>Creates a clock for a stage's time range.</summary>
    /// <param name="stage">The stage information.</param>
    /// <returns>The clock.</returns>
    public static AnimationClock FromStage(SceneStageInfo stage)
    {
        ArgumentNullException.ThrowIfNull(stage);
        return new AnimationClock(stage.StartTimeCode, stage.EndTimeCode, stage.TimeCodesPerSecond);
    }

    /// <summary>Starts playback (looping, or once for Alt-click). Playing once from the end restarts at the start.</summary>
    /// <param name="once">Whether to stop at the end.</param>
    /// <returns><see langword="false"/> when the range is not animated.</returns>
    public bool Play(bool once = false)
    {
        if (!HasAnimation)
        {
            return false;
        }

        PlayOnce = once;
        if (once && CurrentTimeCode >= EndTimeCode)
        {
            CurrentTimeCode = StartTimeCode;
        }

        IsPlaying = true;
        return true;
    }

    /// <summary>Pauses playback.</summary>
    public void Pause() => IsPlaying = false;

    /// <summary>Toggles play/pause (Space); resuming loops.</summary>
    /// <returns>Whether the clock is playing afterwards.</returns>
    public bool TogglePlayPause()
    {
        if (IsPlaying)
        {
            Pause();
            return false;
        }

        return Play();
    }

    /// <summary>
    /// Advances a playing clock by wall-clock time: loops back into the range, or stops at the end when playing once.
    /// </summary>
    /// <param name="elapsed">The elapsed time (negative values are ignored).</param>
    /// <returns>Whether <see cref="CurrentTimeCode"/> changed.</returns>
    public bool Advance(TimeSpan elapsed)
    {
        if (!IsPlaying || elapsed <= TimeSpan.Zero || !HasAnimation)
        {
            return false;
        }

        var before = CurrentTimeCode;
        var next = CurrentTimeCode + (elapsed.TotalSeconds * TimeCodesPerSecond);
        if (next > EndTimeCode)
        {
            if (PlayOnce)
            {
                next = EndTimeCode;
                IsPlaying = false;
            }
            else
            {
                var length = EndTimeCode - StartTimeCode;
                next = StartTimeCode + ((next - StartTimeCode) % length);
            }
        }

        CurrentTimeCode = next;
        return CurrentTimeCode != before;
    }

    /// <summary>Moves to a time code, clamped to the range (scrubbing). Playback state is unchanged.</summary>
    /// <param name="timeCode">The time code.</param>
    /// <returns>Whether the time changed.</returns>
    public bool Scrub(double timeCode)
    {
        if (double.IsNaN(timeCode))
        {
            throw new ArgumentOutOfRangeException(nameof(timeCode));
        }

        var before = CurrentTimeCode;
        CurrentTimeCode = Math.Clamp(timeCode, StartTimeCode, EndTimeCode);
        return CurrentTimeCode != before;
    }

    /// <summary>Pauses and steps by whole time codes (clamped to the range).</summary>
    /// <param name="steps">The number of time codes (negative steps back).</param>
    /// <returns>Whether the time changed.</returns>
    public bool Step(int steps)
    {
        Pause();
        return Scrub(Math.Round(CurrentTimeCode) + steps);
    }

    /// <summary>Converts seconds from the start of the range to a time code.</summary>
    /// <param name="seconds">The seconds.</param>
    /// <returns>The time code.</returns>
    public double SecondsToTimeCode(double seconds) => StartTimeCode + (seconds * TimeCodesPerSecond);

    /// <summary>Converts a time code to seconds from the start of the range.</summary>
    /// <param name="timeCode">The time code.</param>
    /// <returns>The seconds.</returns>
    public double TimeCodeToSeconds(double timeCode) => (timeCode - StartTimeCode) / TimeCodesPerSecond;

    /// <summary>Returns the view-state record of the clock.</summary>
    /// <returns>The playback state.</returns>
    public AnimationPlayback ToPlayback() => new(CurrentTimeCode, StartTimeCode, EndTimeCode, IsPlaying, PlayOnce);
}
