using System.IO.Compression;
using System.Text;
using Microsoft.Data.Sqlite;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning.Tests;

/// <summary>CRUD, dedup, marks, GC, retention, caps and crash recovery of <see cref="SqliteVersionStore"/>.</summary>
public sealed class SqliteVersionStoreTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Snapshot_StoresVersionWithMetadata_AndReadsBackTheContent()
    {
        var file = _dir.Write("report.pdf", "%PDF version one");
        await using var store = _dir.CreateStore(_time);

        var info = await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.Manual, VersionMark.Manual, Kind: DocumentKind.Pdf, Label: "Draft"), TestContext.Current.CancellationToken);

        Assert.NotNull(info);
        Assert.Equal(file, info.Path);
        Assert.Equal(VersionReasons.Manual, info.Reason);
        Assert.Equal(VersionMark.Manual, info.Mark);
        Assert.Equal(DocumentKind.Pdf, info.DocumentKind);
        Assert.Equal("Draft", info.Label);
        Assert.Equal(_time.GetUtcNow(), info.CreatedAt);
        Assert.Equal(Encoding.UTF8.GetByteCount("%PDF version one"), info.SizeBytes);
        Assert.Equal(TestData.Sha256("%PDF version one"), info.ContentHash);
        Assert.True(info.StoredBytes > 0);
        Assert.NotNull(info.Identity);
        Assert.Equal(info, await store.GetAsync(info.Id, TestContext.Current.CancellationToken));
        Assert.Equal("%PDF version one", await TestData.ReadAllAsync(store, info.Id));
        Assert.True(File.Exists(store.GetBlobPath(info.ContentHash)));
        Assert.EndsWith(Path.Combine(info.ContentHash[..2], info.ContentHash[2..4], info.ContentHash + ".br"), store.GetBlobPath(info.ContentHash), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Snapshot_MissingFile_ReturnsNull_AndLegacyOverloadThrows()
    {
        await using var store = _dir.CreateStore(_time);
        var missing = _dir.File("missing.png");

        Assert.Null(await store.SnapshotAsync(new VersionSnapshotRequest(missing, VersionReasons.Opened), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<FileNotFoundException>(() => store.SnapshotAsync(missing, VersionReasons.Opened, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task SameContentTwice_StoresOneBlob_WithTwoReferences()
    {
        var a = _dir.Write("a.png", "same bytes");
        var b = _dir.Write("b.png", "same bytes");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;

        await store.SnapshotAsync(a, VersionReasons.Saved, ct);
        await store.SnapshotAsync(a, VersionReasons.Saved, ct);
        await store.SnapshotAsync(b, VersionReasons.Saved, ct);

        var stats = await store.StatsAsync(ct);
        Assert.Equal(2, stats.FileCount);
        Assert.Equal(3, stats.VersionCount);
        Assert.Equal(1, stats.BlobCount);
        Assert.Equal(3L * Encoding.UTF8.GetByteCount("same bytes"), stats.OriginalBytes);
        Assert.Equal(1, TestData.BlobFileCount(store));
    }

    [Fact]
    public async Task List_ReturnsVersionsOfTheFile_NewestFirst()
    {
        var file = _dir.Write("photo.jpg", "v1");
        var other = _dir.Write("other.jpg", "x");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var v1 = await store.SnapshotAsync(file, VersionReasons.Opened, ct);
        _time.Advance(TimeSpan.FromMinutes(1));
        File.WriteAllText(file, "v2");
        var v2 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        await store.SnapshotAsync(other, VersionReasons.Opened, ct);

        var list = await store.ListAsync(file, ct);

        Assert.Equal([v2, v1], list.Select(v => v.Id));
    }

    [Fact]
    public async Task SkipIfUnchanged_EqualContent_MarksNewestInsteadOfStoring()
    {
        var file = _dir.Write("doc.pdf", "content");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var first = await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.BeforeSave), ct);

        var again = await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.Opened, VersionMark.LastOpened, SkipIfUnchanged: true), ct);

        Assert.Equal(first!.Id, again!.Id);
        Assert.Equal(VersionMark.LastOpened, again.Mark);
        Assert.Single(await store.ListAsync(file, ct));
        Assert.Equal(VersionMark.LastOpened, (await store.GetAsync(first.Id, ct))!.Mark);
    }

    [Fact]
    public async Task SkipIfUnchanged_NewestCarriesAnotherMark_AddsRowSharingTheBlob()
    {
        var file = _dir.Write("doc.pdf", "content");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var saved = await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.Saved, VersionMark.LastSaved), ct);

        var opened = await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.Opened, VersionMark.LastOpened, SkipIfUnchanged: true), ct);

        Assert.NotEqual(saved!.Id, opened!.Id);
        Assert.Equal(VersionMark.LastSaved, (await store.GetAsync(saved.Id, ct))!.Mark);
        Assert.Equal(1, (await store.StatsAsync(ct)).BlobCount);
    }

    [Fact]
    public async Task SkipIfUnchanged_ChangedContent_StoresNewVersion()
    {
        var file = _dir.Write("doc.pdf", "one");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.Opened, SkipIfUnchanged: true), ct);
        File.WriteAllText(file, "two");

        await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.BeforeSave, SkipIfUnchanged: true), ct);

        Assert.Equal(2, (await store.ListAsync(file, ct)).Count);
    }

    [Fact]
    public async Task Mark_LastSavedIsExclusivePerChain_ManualIsNot_UnknownThrows()
    {
        var file = _dir.Write("doc.pdf", "1");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var v1 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        File.WriteAllText(file, "2");
        var v2 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        File.WriteAllText(file, "3");
        var v3 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);

        await store.MarkAsync(v1, VersionMark.LastSaved, ct);
        await store.MarkAsync(v2, VersionMark.LastSaved, ct);
        await store.MarkAsync(v1, VersionMark.Manual, ct);
        await store.MarkAsync(v3, VersionMark.Manual, ct);

        var marks = (await store.ListAsync(file, ct)).ToDictionary(v => v.Id, v => v.Mark);
        Assert.Equal(VersionMark.Manual, marks[v1]);
        Assert.Equal(VersionMark.LastSaved, marks[v2]);
        Assert.Equal(VersionMark.Manual, marks[v3]);
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.MarkAsync(new VersionId(999), VersionMark.Manual, ct));
    }

    [Fact]
    public async Task Delete_RemovesBlobOnlyWithItsLastReference_AndUnknownIsANoOp()
    {
        var file = _dir.Write("doc.pdf", "shared");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var v1 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        var v2 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        var blob = store.GetBlobPath((await store.GetAsync(v1, ct))!.ContentHash);

        await store.DeleteAsync(v1, ct);
        Assert.True(File.Exists(blob));
        Assert.Null(await store.GetAsync(v1, ct));

        await store.DeleteAsync(v2, ct);
        await store.DeleteAsync(new VersionId(12345), ct);

        Assert.False(File.Exists(blob));
        Assert.Equal(new VersionStoreStats(0, 0, 0, 0, 0), await store.StatsAsync(ct));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => store.OpenReadAsync(v2, ct));
    }

    [Fact]
    public async Task Prune_DropsVersionsOlderThanAYear_KeepsNewest_AndCollectsBlobs()
    {
        var file = _dir.Write("doc.pdf", "old 1");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var v1 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        _time.Advance(TimeSpan.FromHours(1));
        File.WriteAllText(file, "old 2");
        var v2 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
        _time.Advance(TimeSpan.FromDays(400));
        File.WriteAllText(file, "new");
        var v3 = await store.SnapshotAsync(file, VersionReasons.Saved, ct);

        var report = await store.PruneAsync(RetentionPolicy.Default, [], ct);

        Assert.Equal([v1, v2], report.Removed);
        Assert.Equal(2, report.BlobsRemoved);
        Assert.True(report.BytesFreed > 0);
        Assert.Equal([v3], (await store.ListAsync(file, ct)).Select(v => v.Id));
        Assert.Equal(1, TestData.BlobFileCount(store));
    }

    [Fact]
    public async Task Prune_LetsTheHistoryOfADeletedFileAgeOut_AndDeleteAllClearsTheStore()
    {
        var gone = _dir.Write("statement.pdf", "private");
        var kept = _dir.Write("kept.pdf", "kept");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        await store.SnapshotAsync(gone, VersionReasons.Opened, ct);
        var keptId = await store.SnapshotAsync(kept, VersionReasons.Opened, ct);
        File.Delete(gone);
        _time.Advance(TimeSpan.FromDays(400));

        var report = await store.PruneAsync(RetentionPolicy.Default, [], ct);

        Assert.Single(report.Removed);
        Assert.Empty(await store.ListAsync(gone, ct));
        Assert.Equal([keptId], (await store.ListAsync(kept, ct)).Select(v => v.Id)); // still on disk: its newest stays pinned
        Assert.Equal(1, await store.DeleteAllAsync(ct));
        Assert.Equal(0, (await store.StatsAsync(ct)).VersionCount);
        Assert.Equal(0, TestData.BlobFileCount(store));
    }

    [Fact]
    public async Task Prune_ThinsHourlyTier_AndNeverRemovesProtectedVersions()
    {
        var file = _dir.Write("doc.pdf", "a");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var ids = new List<VersionId>();
        foreach (var content in new[] { "a", "b", "c" })
        {
            File.WriteAllText(file, content);
            ids.Add(await store.SnapshotAsync(file, VersionReasons.Saved, ct));
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        _time.Advance(TimeSpan.FromHours(30));
        File.WriteAllText(file, "now");
        var newest = await store.SnapshotAsync(file, VersionReasons.Saved, ct);

        var report = await store.PruneAsync(RetentionPolicy.Default, [ids[0]], ct);

        // Same UTC hour, older than 24 h: only the newest of the hour (c) survives, plus the protected first one.
        Assert.Equal([ids[1]], report.Removed);
        Assert.Equal([newest, ids[2], ids[0]], (await store.ListAsync(file, ct)).Select(v => v.Id));
    }

    [Fact]
    public async Task Prune_EnforcesPerFileAndTotalByteCaps_OldestFirst()
    {
        var a = _dir.File("a.bin");
        var b = _dir.File("b.bin");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var random = new Random(42);
        var aIds = new List<VersionId>();
        for (var i = 0; i < 3; i++)
        {
            var bytes = new byte[4096];
            random.NextBytes(bytes); // incompressible: every blob ≈ 4 KB
            await File.WriteAllBytesAsync(a, bytes, ct);
            aIds.Add(await store.SnapshotAsync(a, VersionReasons.Saved, ct));
            _time.Advance(TimeSpan.FromMinutes(1));
        }

        var bBytes = new byte[4096];
        random.NextBytes(bBytes);
        await File.WriteAllBytesAsync(b, bBytes, ct);
        var bId = await store.SnapshotAsync(b, VersionReasons.Saved, ct);
        var unlimited = RetentionPolicy.Default with { MaxBytesPerFile = long.MaxValue, MaxBytesTotal = long.MaxValue };

        var perFile = await store.PruneAsync(unlimited with { MaxBytesPerFile = 9000 }, [], ct);
        Assert.Equal([aIds[0]], perFile.Removed);

        var total = await store.PruneAsync(unlimited with { MaxBytesTotal = 9000 }, [], ct);
        Assert.Equal([aIds[1]], total.Removed);
        Assert.Equal([aIds[2]], (await store.ListAsync(a, ct)).Select(v => v.Id));
        Assert.Equal([bId], (await store.ListAsync(b, ct)).Select(v => v.Id));
        Assert.Equal(2, (await store.StatsAsync(ct)).VersionCount);
    }

    [Fact]
    public async Task Reopen_PersistsVersions_InWalModeWithSchemaVersion()
    {
        var file = _dir.Write("doc.pdf", "persist me");
        var ct = TestContext.Current.CancellationToken;
        VersionId id;
        string dbPath;
        await using (var store = _dir.CreateStore(_time))
        {
            id = await store.SnapshotAsync(file, VersionReasons.Saved, ct);
            dbPath = store.DatabasePath;
        }

        await using (var reopened = _dir.CreateStore(_time))
        {
            Assert.Equal("persist me", await TestData.ReadAllAsync(reopened, id));
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = dbPath, Pooling = false }.ToString());
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "PRAGMA journal_mode;";
        Assert.Equal("wal", cmd.ExecuteScalar() as string);
        cmd.CommandText = "PRAGMA user_version;";
        Assert.Equal((long)SqliteVersionStore.SchemaVersion, cmd.ExecuteScalar());
    }

    [Fact]
    public async Task Open_DatabaseFromNewerApp_Throws()
    {
        Directory.CreateDirectory(_dir.StoreRoot);
        using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(_dir.StoreRoot, SqliteVersionStore.DatabaseFileName), Pooling = false }.ToString()))
        {
            connection.Open();
            using var cmd = connection.CreateCommand();
            cmd.CommandText = "PRAGMA user_version = 99;";
            cmd.ExecuteNonQuery();
        }

        await using var store = _dir.CreateStore(_time);
        await Assert.ThrowsAsync<InvalidOperationException>(() => store.InitializeAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CrashRecovery_BlobWithoutRow_AndStagingLeftovers_AreSweptOnStart()
    {
        var ct = TestContext.Current.CancellationToken;
        string orphan, staging;
        await using (var store = _dir.CreateStore(_time))
        {
            await store.InitializeAsync(ct);
            orphan = store.GetBlobPath(TestData.Sha256("never committed"));
            Directory.CreateDirectory(Path.GetDirectoryName(orphan)!);
            await File.WriteAllBytesAsync(orphan, [1, 2, 3], ct);
            staging = Path.Combine(store.RootDirectory, "staging", "crashed.tmp");
            await File.WriteAllBytesAsync(staging, [4, 5], ct);
        }

        await using (var restarted = _dir.CreateStore(_time))
        {
            await restarted.InitializeAsync(ct);
        }

        Assert.False(File.Exists(orphan));
        Assert.False(File.Exists(staging));
    }

    [Fact]
    public async Task CrashRecovery_RowWithoutBlob_DropsOnlyTheUnreadableVersions()
    {
        var lost = _dir.Write("lost.pdf", "blob will vanish");
        var kept = _dir.Write("kept.pdf", "blob stays");
        var ct = TestContext.Current.CancellationToken;
        VersionId keptId;
        await using (var store = _dir.CreateStore(_time))
        {
            var lostInfo = await store.SnapshotAsync(new VersionSnapshotRequest(lost, VersionReasons.Saved), ct);
            keptId = await store.SnapshotAsync(kept, VersionReasons.Saved, ct);
            File.Delete(store.GetBlobPath(lostInfo!.ContentHash));
        }

        await using var restarted = _dir.CreateStore(_time);

        Assert.Empty(await restarted.ListAsync(lost, ct));
        Assert.Equal("blob stays", await TestData.ReadAllAsync(restarted, keptId));
        Assert.Equal(new VersionStoreStats(1, 1, 1, Encoding.UTF8.GetByteCount("blob stays"), (await restarted.GetAsync(keptId, ct))!.StoredBytes), await restarted.StatsAsync(ct));
    }

    [Fact]
    public async Task Restore_ReplacesTheTargetWithTheVersion()
    {
        var file = _dir.Write("doc.pdf", "original");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var id = await store.SnapshotAsync(file, VersionReasons.Opened, ct);
        File.WriteAllText(file, "edited");

        await store.RestoreAsync(id, file, ct);

        Assert.Equal("original", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(_dir.Path)); // no temporary sibling left behind
    }

    [Fact]
    public async Task Restore_CorruptBlob_ThrowsAndLeavesTheTargetUntouched()
    {
        var file = _dir.Write("doc.pdf", "original");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var info = await store.SnapshotAsync(new VersionSnapshotRequest(file, VersionReasons.Opened), ct);
        await using (var blob = new FileStream(store.GetBlobPath(info!.ContentHash), FileMode.Create))
        await using (var brotli = new BrotliStream(blob, CompressionLevel.Fastest))
        {
            await brotli.WriteAsync(Encoding.UTF8.GetBytes("tampered"), ct);
        }

        File.WriteAllText(file, "current");

        await Assert.ThrowsAsync<InvalidDataException>(() => store.RestoreAsync(info.Id, file, ct));
        Assert.Equal("current", File.ReadAllText(file));
        Assert.Single(Directory.GetFiles(_dir.Path));
    }

    [Fact]
    public async Task Snapshot_FileLargerThanTheLimit_Throws()
    {
        var file = _dir.Write("big.tif", new string('x', 100));
        await using var store = _dir.CreateStore(_time, maxSnapshotBytes: 10);

        await Assert.ThrowsAsync<IOException>(() => store.SnapshotAsync(file, VersionReasons.Saved, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(Path.Combine(store.RootDirectory, "staging")));
    }

    [Fact]
    public async Task ConcurrentSnapshots_AreAllStored_WithDeduplicatedBlobs()
    {
        var files = Enumerable.Range(0, 4).Select(i => _dir.Write($"f{i}.png", i % 2 == 0 ? "even" : "odd")).ToArray();
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;

        var ids = await Task.WhenAll(Enumerable.Range(0, 24).Select(i => Task.Run(() => store.SnapshotAsync(files[i % files.Length], VersionReasons.AutoSave, ct), ct)));

        Assert.Equal(24, ids.Distinct().Count());
        var stats = await store.StatsAsync(ct);
        Assert.Equal(4, stats.FileCount);
        Assert.Equal(24, stats.VersionCount);
        Assert.Equal(2, stats.BlobCount);
        Assert.Equal(2, TestData.BlobFileCount(store));
        Assert.Empty(Directory.GetFiles(Path.Combine(store.RootDirectory, "staging")));
    }
}
