using System.Globalization;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.App.Versions;

/// <summary>
/// One entry of the Version History timeline. Consecutive snapshots with identical content (e.g. "Saved" followed by the
/// next "Before saving") are shown once: the entry represents the newest of them, labelled with the most meaningful reason.
/// </summary>
internal sealed class VersionTimelineItem
{
    private VersionTimelineItem(VersionInfo version, string reason, IReadOnlyList<string> badges, int snapshotCount, bool isCurrent)
    {
        Version = version;
        ReasonText = reason;
        Badges = badges;
        SnapshotCount = snapshotCount;
        IsCurrent = isCurrent;
    }

    /// <summary>Gets the version that Restore / Restore a Copy use (the newest snapshot of the run).</summary>
    public VersionInfo Version { get; }

    /// <summary>Gets the reason label ("Saved", "Opened", …).</summary>
    public string ReasonText { get; }

    /// <summary>Gets the mark badges ("Last Opened", "Last Saved").</summary>
    public IReadOnlyList<string> Badges { get; }

    /// <summary>Gets how many stored snapshots share this content.</summary>
    public int SnapshotCount { get; }

    /// <summary>Gets a value indicating whether the version holds exactly the file's current content.</summary>
    public bool IsCurrent { get; }

    /// <summary>Gets the size label of the version's content.</summary>
    public string SizeText => VersionText.Size(Version.SizeBytes);

    /// <summary>Formats the entry's time.</summary>
    /// <param name="now">The current local time.</param>
    /// <param name="culture">The display culture.</param>
    /// <returns>The text.</returns>
    public string WhenText(DateTimeOffset now, CultureInfo culture) => VersionText.When(Version.CreatedAt, now, culture);

    /// <summary>Builds the timeline from versions sorted newest first.</summary>
    /// <param name="versions">The versions, newest first.</param>
    /// <param name="currentContentHash">The SHA-256 (lower-case hex) of the file as it is now, or <see langword="null"/> when unknown.</param>
    /// <returns>The entries, newest first.</returns>
    public static IReadOnlyList<VersionTimelineItem> Build(IReadOnlyList<VersionInfo> versions, string? currentContentHash = null)
    {
        ArgumentNullException.ThrowIfNull(versions);
        var items = new List<VersionTimelineItem>();
        var badgeShown = new HashSet<VersionMark>();
        var currentShown = string.IsNullOrEmpty(currentContentHash);
        var i = 0;
        while (i < versions.Count)
        {
            var newest = versions[i];
            var run = new List<VersionInfo> { newest };
            var j = i + 1;
            while (j < versions.Count && SameContent(versions[j], newest))
            {
                run.Add(versions[j]);
                j++;
            }

            var reason = run.MaxBy(v => VersionText.ReasonRank(v.Reason))!.Reason;
            var badges = new List<string>();
            foreach (var mark in new[] { VersionMark.LastOpened, VersionMark.LastSaved })
            {
                // Marks move to newer snapshots; only the newest snapshot carrying a mark gets its badge.
                if (!badgeShown.Contains(mark) && run.Any(v => v.Mark == mark) && VersionText.Mark(mark) is { } text)
                {
                    badges.Add(text);
                }

                if (run.Any(v => v.Mark == mark))
                {
                    badgeShown.Add(mark);
                }
            }

            var isCurrent = !currentShown && string.Equals(newest.ContentHash, currentContentHash, StringComparison.OrdinalIgnoreCase);
            currentShown |= isCurrent;
            items.Add(new VersionTimelineItem(newest, VersionText.Reason(reason), badges, run.Count, isCurrent));
            i = j;
        }

        return items;
    }

    private static bool SameContent(VersionInfo a, VersionInfo b)
        => a.SizeBytes == b.SizeBytes && !string.IsNullOrEmpty(a.ContentHash) && string.Equals(a.ContentHash, b.ContentHash, StringComparison.OrdinalIgnoreCase);
}
