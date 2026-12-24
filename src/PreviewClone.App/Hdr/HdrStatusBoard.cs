using PreviewClone.Core.Abstractions.Rendering;

namespace PreviewClone.App.Hdr;

/// <summary>A snapshot of one window's HDR gate (Inspector › General, telemetry).</summary>
/// <param name="Display">The display the window is on.</param>
/// <param name="CurrentHeadroom">The headroom presented now (ramped).</param>
/// <param name="TargetHeadroom">The headroom the gate is ramping to.</param>
/// <param name="ContentPeakHeadroom">The active image's peak headroom (1 = SDR content).</param>
/// <param name="IsAllowed">Whether View › HDR Display is on.</param>
/// <param name="IsForeground">Whether the app is in the foreground.</param>
/// <param name="IsKeyWindow">Whether the window is the active (key) window.</param>
public sealed record HdrStatus(HdrDisplayInfo Display, double CurrentHeadroom, double TargetHeadroom, double ContentPeakHeadroom, bool IsAllowed, bool IsForeground, bool IsKeyWindow)
{
    /// <summary>Gets the status before any window reported.</summary>
    public static HdrStatus Unknown { get; } = new(HdrDisplayInfo.Sdr, 1, 1, 1, true, false, false);
}

/// <summary>
/// Process-wide board holding the latest <see cref="HdrStatus"/> of the active window's HDR gate so the Inspector can
/// show it. <see cref="Changed"/> is raised on the UI thread.
/// </summary>
public sealed class HdrStatusBoard
{
    private HdrStatus _current = HdrStatus.Unknown;

    /// <summary>Raised after <see cref="Current"/> changed (UI thread).</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the latest status.</summary>
    public HdrStatus Current => Volatile.Read(ref _current);

    /// <summary>Publishes a window's status.</summary>
    /// <param name="status">The status.</param>
    public void Publish(HdrStatus status)
    {
        ArgumentNullException.ThrowIfNull(status);
        if (Equals(Interlocked.Exchange(ref _current, status), status))
        {
            return;
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }
}
