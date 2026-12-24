namespace PreviewClone.Versioning;

/// <summary>Configuration of <see cref="SqliteVersionStore"/>.</summary>
public sealed class VersionStoreOptions
{
    /// <summary>Gets the default store root: <c>%LocalAppData%\PreviewClone\Versions</c>.</summary>
    public static string DefaultRootDirectory
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "PreviewClone", "Versions");

    /// <summary>Gets the directory holding <c>versions.db</c> and <c>blobs\</c> (tests use a temporary directory).</summary>
    public string RootDirectory { get; init; } = DefaultRootDirectory;

    /// <summary>
    /// Gets the largest file the store snapshots (default 512 MB, the default per-file retention cap: a larger blob could
    /// never satisfy it because a chain's newest version is never pruned). Larger files throw <see cref="IOException"/>.
    /// </summary>
    public long MaxSnapshotFileBytes { get; init; } = 512L * 1024 * 1024;

    /// <summary>
    /// Gets how old an unreferenced blob or staging file must be before the start-up sweep deletes it (default 15 min), so a
    /// second app instance that is between writing a blob and inserting its row is not disturbed.
    /// </summary>
    public TimeSpan OrphanGracePeriod { get; init; } = TimeSpan.FromMinutes(15);
}
