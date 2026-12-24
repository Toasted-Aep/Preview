using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Versioning;

namespace PreviewClone.Core.Tests.M3;

public sealed class RetentionPlannerTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void DefaultPolicy_MatchesTheDesign()
    {
        var p = RetentionPolicy.Default;

        Assert.Equal(TimeSpan.FromHours(24), p.KeepAllFor);
        Assert.Equal(TimeSpan.FromDays(7), p.HourlyFor);
        Assert.Equal(TimeSpan.FromDays(30), p.DailyFor);
        Assert.Equal(TimeSpan.FromDays(365), p.WeeklyFor);
        Assert.Equal(512L * 1024 * 1024, p.MaxBytesPerFile);
        Assert.Equal(4L * 1024 * 1024 * 1024, p.MaxBytesTotal);
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetentionPolicy(TimeSpan.FromDays(2), TimeSpan.FromDays(1), TimeSpan.FromDays(30), TimeSpan.FromDays(365), 1, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new RetentionPolicy(TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, TimeSpan.Zero, 0, 1));
    }

    [Fact]
    public void KeepAllTier_KeepsEverythingYoungerThan24Hours()
    {
        var versions = Enumerable.Range(1, 6).Select(i => V(i, "a", Now.AddHours(-i * 3.5))).ToArray();

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default, Now);

        Assert.Empty(plan.Prune);
    }

    [Fact]
    public void HourlyTier_KeepsTheNewestVersionOfEachHour()
    {
        RetentionCandidate[] versions =
        [
            V(1, "a", At(2026, 11, 29, 10, 5)), V(2, "a", At(2026, 11, 29, 10, 20)), V(3, "a", At(2026, 11, 29, 10, 40)),
            V(4, "a", At(2026, 11, 29, 11, 15)), V(5, "a", Now),
        ];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default, Now);

        Assert.Equal([1L, 2L], plan.Prune.Select(v => v.Value));
    }

    [Fact]
    public void DailyAndWeeklyTiers_KeepOnePerDayAndPerIsoWeek()
    {
        RetentionCandidate[] versions =
        [
            V(1, "a", At(2026, 11, 21, 8, 0)), V(2, "a", At(2026, 11, 21, 20, 0)), V(3, "a", At(2026, 11, 20, 9, 0)), // daily
            V(4, "a", At(2026, 8, 18, 9, 0)), V(5, "a", At(2026, 8, 20, 9, 0)), V(6, "a", At(2026, 8, 25, 9, 0)),    // weekly: 4,5 same ISO week
            V(7, "a", Now),
        ];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default, Now);

        Assert.Equal([1L, 4L], plan.Prune.Select(v => v.Value));
    }

    [Fact]
    public void VersionsOlderThanAYear_ArePrunedButTheNewestNeverIs()
    {
        RetentionCandidate[] versions = [V(1, "a", Now.AddDays(-500)), V(2, "a", Now.AddDays(-400)), V(3, "lonely", Now.AddDays(-900))];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default, Now);

        Assert.Equal([1L], plan.Prune.Select(v => v.Value));
        Assert.Contains(new VersionId(3), plan.Keep);
    }

    [Fact]
    public void ProtectedVersions_SurviveThinningAndCaps()
    {
        RetentionCandidate[] versions =
        [
            V(1, "a", At(2026, 11, 29, 10, 5), bytes: 100, isProtected: true), V(2, "a", At(2026, 11, 29, 10, 40), bytes: 100),
            V(3, "a", Now, bytes: 100),
        ];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default with { MaxBytesPerFile = 150 }, Now);

        Assert.Equal([2L], plan.Prune.Select(v => v.Value));
    }

    [Fact]
    public void PerFileCap_PrunesOldestFirst()
    {
        var versions = Enumerable.Range(1, 5).Select(i => V(i, "a", Now.AddHours(-10 + i), bytes: 100)).ToArray();

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default with { MaxBytesPerFile = 250 }, Now);

        Assert.Equal([1L, 2L, 3L], plan.Prune.Select(v => v.Value));
    }

    [Fact]
    public void TotalCap_PrunesTheGloballyOldestAcrossChains()
    {
        RetentionCandidate[] versions =
        [
            V(1, "a", Now.AddHours(-6), bytes: 100), V(2, "a", Now.AddHours(-4), bytes: 100), V(3, "a", Now.AddHours(-1), bytes: 100),
            V(4, "b", Now.AddHours(-5), bytes: 100), V(5, "b", Now.AddHours(-3), bytes: 100), V(6, "b", Now.AddHours(-2), bytes: 100),
        ];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default with { MaxBytesTotal = 350 }, Now);

        Assert.Equal([1L, 2L, 4L], plan.Prune.Select(v => v.Value));
    }

    [Fact]
    public void SharedBlobs_AreCountedOnceAgainstTheCaps()
    {
        var versions = Enumerable.Range(1, 3).Select(i => V(i, "a", Now.AddHours(-i), bytes: 100, hash: "same")).ToArray();

        Assert.Equal(100, RetentionPlanner.DistinctBytes(versions));
        Assert.Empty(RetentionPlanner.Plan(versions, RetentionPolicy.Default with { MaxBytesPerFile = 150 }, Now).Prune);
    }

    [Fact]
    public void Plan_IsDeterministicAndRejectsDuplicateIds()
    {
        var versions = Enumerable.Range(1, 40).Select(i => V(i, i % 3 == 0 ? "a" : "b", Now.AddHours(-i * 17), bytes: 10 * i)).ToArray();
        var policy = RetentionPolicy.Default with { MaxBytesPerFile = 2000, MaxBytesTotal = 3000 };

        var a = RetentionPlanner.Plan(versions, policy, Now);
        var b = RetentionPlanner.Plan(versions.Reverse().ToArray(), policy, Now);

        Assert.Equal(a.Keep, b.Keep);
        Assert.Equal(a.Prune, b.Prune);
        Assert.Throws<ArgumentException>(() => RetentionPlanner.Plan([V(1, "a", Now), V(1, "b", Now)], policy, Now));
    }

    [Fact]
    public void NewestVersion_OfAChainWhoseFileIsGone_IsNotPinned()
    {
        RetentionCandidate[] versions =
        [
            V(1, "gone", Now.AddDays(-400)) with { FileMissing = true },
            V(2, "recent-gone", Now.AddHours(-2)) with { FileMissing = true },
            V(3, "kept", Now.AddDays(-400)),
        ];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default, Now);

        Assert.Equal([new VersionId(1)], plan.Prune);
    }

    [Fact]
    public void TotalCap_HoldsEvenWhenOnlyNewestVersionsAreLeft_ButNeverDropsProtectedOnes()
    {
        RetentionCandidate[] versions =
        [
            V(1, "a", Now.AddDays(-3)),
            V(2, "b", Now.AddDays(-2)),
            V(3, "c", Now.AddDays(-1)),
            V(4, "d", Now.AddDays(-10), isProtected: true),
        ];

        var plan = RetentionPlanner.Plan(versions, RetentionPolicy.Default with { MaxBytesTotal = 25 }, Now);

        // 40 bytes against a 25-byte cap: the least recently touched unprotected chains go first.
        Assert.Equal([new VersionId(1), new VersionId(2)], plan.Prune);
        Assert.Contains(new VersionId(4), plan.Keep);
        Assert.Equal([new VersionId(4)], RetentionPlanner.Plan(versions, RetentionPolicy.Default with { MaxBytesTotal = 5 }, Now).Keep);
    }

    private static DateTimeOffset At(int y, int mo, int d, int h, int mi) => new(y, mo, d, h, mi, 0, TimeSpan.Zero);

    private static RetentionCandidate V(long id, string chain, DateTimeOffset created, long bytes = 10, string? hash = null, bool isProtected = false)
        => new(new VersionId(id), chain, created, bytes, hash ?? $"h{id}", isProtected);
}
