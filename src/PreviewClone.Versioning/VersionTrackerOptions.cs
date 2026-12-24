using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.Versioning;

/// <summary>Configuration of <see cref="VersionTracker"/>.</summary>
public sealed class VersionTrackerOptions
{
    /// <summary>Gets the retention policy applied after snapshots (default <see cref="RetentionPolicy.Default"/>).</summary>
    public RetentionPolicy RetentionPolicy { get; init; } = RetentionPolicy.Default;

    /// <summary>Gets the minimum time between two automatic prunes (default 10 min; the first runs after the first snapshot).</summary>
    public TimeSpan PruneInterval { get; init; } = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Gets how long a save waits for its pre-save snapshot (default 30 s). After that the snapshot is abandoned and logged and
    /// the save proceeds: versioning never blocks saving.
    /// </summary>
    public TimeSpan BeforeSaveTimeout { get; init; } = TimeSpan.FromSeconds(30);
}
