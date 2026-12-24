namespace PreviewClone.Core.QuickLook;

/// <summary>Tells when the slide show goes on. The time comes from outside, so that nothing has to wait in a test.</summary>
/// <param name="interval">How long each file is shown; 4 seconds by default.</param>
public sealed class SlideshowClock(TimeSpan? interval = null)
{
    private readonly TimeSpan _interval = interval ?? TimeSpan.FromSeconds(4);
    private TimeSpan _since;

    /// <summary>Gets a value indicating whether the slide show runs.</summary>
    public bool IsPlaying { get; private set; }

    /// <summary>Starts or pauses the slide show.</summary>
    /// <param name="now">The time now.</param>
    public void Toggle(TimeSpan now)
    {
        IsPlaying = !IsPlaying;
        _since = now;
    }

    /// <summary>Stops the slide show.</summary>
    public void Stop() => IsPlaying = false;

    /// <summary>The file changed, by itself or by the user: it gets its full time.</summary>
    /// <param name="now">The time now.</param>
    public void OnItemShown(TimeSpan now) => _since = now;

    /// <summary>Returns whether it is time for the next file.</summary>
    /// <param name="now">The time now.</param>
    /// <returns><see langword="true"/> once per interval.</returns>
    public bool Tick(TimeSpan now)
    {
        if (!IsPlaying || now - _since < _interval)
        {
            return false;
        }

        _since = now;
        return true;
    }
}

/// <summary>Whether the floating controls are visible: while the pointer moves, and as long as they are in use.</summary>
/// <param name="hideAfter">The time without a movement after which they hide; 2 seconds by default.</param>
public sealed class HudVisibility(TimeSpan? hideAfter = null)
{
    private readonly TimeSpan _hideAfter = hideAfter ?? TimeSpan.FromSeconds(2);
    private TimeSpan? _lastMove;

    /// <summary>Gets or sets a value indicating whether the pointer is over the controls or one of them has the focus.</summary>
    public bool IsInUse { get; set; }

    /// <summary>The pointer moved, or a key was used.</summary>
    /// <param name="now">The time now.</param>
    public void OnActivity(TimeSpan now) => _lastMove = now;

    /// <summary>Returns whether the controls are visible.</summary>
    /// <param name="now">The time now.</param>
    /// <returns><see langword="true"/> for visible.</returns>
    public bool IsVisible(TimeSpan now) => IsInUse || (_lastMove is { } last && now - last < _hideAfter);
}
