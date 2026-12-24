using System.Globalization;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.Core.Versioning;

/// <summary>A version offered to the <see cref="RetentionPlanner"/>.</summary>
/// <param name="Id">The version.</param>
/// <param name="ChainKey">The file chain the version belongs to (file row id, identity or path).</param>
/// <param name="CreatedAt">When it was taken.</param>
/// <param name="StoredBytes">The blob's stored size.</param>
/// <param name="ContentHash">The blob hash (versions sharing a blob are only counted once per byte budget).</param>
/// <param name="IsProtected">Whether it must survive (Last Opened of an open document).</param>
/// <param name="FileMissing">
/// Whether the chain's file no longer exists at its last known path. The newest version of such a chain is not pinned: it
/// ages out like any other version and is the first to go under the store-wide cap.
/// </param>
public sealed record RetentionCandidate(VersionId Id, string ChainKey, DateTimeOffset CreatedAt, long StoredBytes, string ContentHash, bool IsProtected = false, bool FileMissing = false);

/// <summary>The decision of the <see cref="RetentionPlanner"/>.</summary>
/// <param name="Keep">The surviving versions (ascending id).</param>
/// <param name="Prune">The versions to delete (ascending id).</param>
public sealed record RetentionPlan(IReadOnlyList<VersionId> Keep, IReadOnlyList<VersionId> Prune);

/// <summary>
/// Pure, deterministic retention planning (M3-DESIGN §8). Per chain: protected versions, and the newest version while the
/// chain's file still exists, always survive; versions younger than <see cref="RetentionPolicy.KeepAllFor"/> survive; older ones survive as the newest version
/// of their UTC hour (≤ <see cref="RetentionPolicy.HourlyFor"/>), UTC day (≤ <see cref="RetentionPolicy.DailyFor"/>) or
/// ISO week (≤ <see cref="RetentionPolicy.WeeklyFor"/>); anything older is pruned. Then, while a chain's stored bytes exceed
/// <see cref="RetentionPolicy.MaxBytesPerFile"/>, its oldest removable version is pruned, and while the store exceeds
/// <see cref="RetentionPolicy.MaxBytesTotal"/>, the globally oldest removable version is pruned; if the store is still over
/// that cap, the newest versions of the least recently touched chains go too (oldest first, protected versions never), so
/// the store-wide cap holds. Bytes count each distinct
/// <see cref="RetentionCandidate.ContentHash"/> once. Ties order by version id.
/// </summary>
public static class RetentionPlanner
{
    /// <summary>Plans which versions survive.</summary>
    /// <param name="candidates">Every version in the store (or in the chains being pruned).</param>
    /// <param name="policy">The policy.</param>
    /// <param name="now">The current time.</param>
    /// <returns>The plan.</returns>
    public static RetentionPlan Plan(IReadOnlyList<RetentionCandidate> candidates, RetentionPolicy policy, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        ArgumentNullException.ThrowIfNull(policy);
        if (candidates.Select(c => c.Id).Distinct().Count() != candidates.Count)
        {
            throw new ArgumentException("Version ids must be unique.", nameof(candidates));
        }

        var keep = new HashSet<VersionId>();
        var pinned = new HashSet<VersionId>();
        var protectedIds = candidates.Where(c => c.IsProtected).Select(c => c.Id).ToHashSet();
        var chains = candidates.GroupBy(c => c.ChainKey, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal).ToArray();
        foreach (var chain in chains)
        {
            var ordered = chain.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id.Value).ToArray();
            if (!ordered[0].FileMissing)
            {
                pinned.Add(ordered[0].Id);
            }

            var buckets = new HashSet<string>(StringComparer.Ordinal);
            foreach (var c in ordered)
            {
                if (c.IsProtected)
                {
                    pinned.Add(c.Id);
                }

                if (pinned.Contains(c.Id))
                {
                    keep.Add(c.Id);
                    continue;
                }

                var age = now - c.CreatedAt;
                var bucket = BucketOf(c.CreatedAt.ToUniversalTime(), age, policy);
                if (bucket is null)
                {
                    continue;
                }

                // Newest first: the first version seen in a bucket is the newest of that bucket.
                if (bucket.Length == 0 || buckets.Add(bucket))
                {
                    keep.Add(c.Id);
                }
            }
        }

        // Per-chain byte caps, oldest removable first.
        foreach (var chain in chains)
        {
            var kept = chain.Where(c => keep.Contains(c.Id)).ToList();
            EnforceCap(kept, keep, pinned, policy.MaxBytesPerFile);
        }

        // Store-wide cap: removable versions first, then the pinned newest versions of the least recently touched chains.
        EnforceCap(candidates.Where(c => keep.Contains(c.Id)).ToList(), keep, pinned, policy.MaxBytesTotal);
        EnforceCap(candidates.Where(c => keep.Contains(c.Id)).ToList(), keep, protectedIds, policy.MaxBytesTotal);

        var keepList = candidates.Where(c => keep.Contains(c.Id)).Select(c => c.Id).OrderBy(id => id.Value).ToArray();
        var pruneList = candidates.Where(c => !keep.Contains(c.Id)).Select(c => c.Id).OrderBy(id => id.Value).ToArray();
        return new RetentionPlan(keepList, pruneList);
    }

    /// <summary>Returns the stored bytes of a set of versions, counting each content hash once.</summary>
    /// <param name="versions">The versions.</param>
    /// <returns>The bytes.</returns>
    public static long DistinctBytes(IEnumerable<RetentionCandidate> versions)
    {
        ArgumentNullException.ThrowIfNull(versions);
        long total = 0;
        foreach (var group in versions.GroupBy(v => v.ContentHash, StringComparer.Ordinal))
        {
            total += group.Max(v => v.StoredBytes);
        }

        return total;
    }

    // "" = keep-all tier (always kept); null = too old; otherwise the tier-qualified bucket key.
    private static string? BucketOf(DateTimeOffset createdUtc, TimeSpan age, RetentionPolicy policy)
    {
        if (age <= policy.KeepAllFor)
        {
            return string.Empty;
        }

        var t = createdUtc.UtcDateTime;
        if (age <= policy.HourlyFor)
        {
            return string.Create(CultureInfo.InvariantCulture, $"h:{t:yyyyMMddHH}");
        }

        if (age <= policy.DailyFor)
        {
            return string.Create(CultureInfo.InvariantCulture, $"d:{t:yyyyMMdd}");
        }

        if (age <= policy.WeeklyFor)
        {
            return string.Create(CultureInfo.InvariantCulture, $"w:{ISOWeek.GetYear(t)}-{ISOWeek.GetWeekOfYear(t)}");
        }

        return null;
    }

    private static void EnforceCap(List<RetentionCandidate> kept, HashSet<VersionId> keep, HashSet<VersionId> pinned, long cap)
    {
        if (cap == long.MaxValue)
        {
            return;
        }

        var removable = kept.Where(c => !pinned.Contains(c.Id)).OrderBy(c => c.CreatedAt).ThenBy(c => c.Id.Value).ToList();
        var index = 0;
        while (DistinctBytes(kept) > cap && index < removable.Count)
        {
            var victim = removable[index++];
            kept.Remove(victim);
            keep.Remove(victim.Id);
        }
    }
}
