using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.Versioning.Tests;

/// <summary><see cref="NtfsFileIdentityService"/> and the identity-keyed chains of <see cref="SqliteVersionStore"/>.</summary>
public sealed class FileIdentityTests : IDisposable
{
    private readonly TestDirectory _dir = new();
    private readonly FakeTimeProvider _time = new();
    private readonly NtfsFileIdentityService _identity = new();

    public void Dispose() => _dir.Dispose();

    [Fact]
    public void Identity_IsStablePerFile_DistinctBetweenFiles_AndNullWhenMissing()
    {
        var a = _dir.Write("a.pdf", "a");
        var b = _dir.Write("b.pdf", "b");

        var first = _identity.TryGetIdentity(a);
        var again = _identity.TryGetIdentity(a.ToUpperInvariant());

        Assert.NotNull(first);
        Assert.False(first.Value.IsPathKeyed); // the temp folder is on NTFS
        Assert.NotEqual(0UL, first.Value.VolumeSerialNumber);
        Assert.Equal(first, again);
        Assert.NotEqual(first, _identity.TryGetIdentity(b));
        Assert.Null(_identity.TryGetIdentity(_dir.File("missing.pdf")));
        Assert.Null(_identity.TryGetIdentity("   "));
        Assert.NotNull(_identity.TryGetIdentity(_dir.Path)); // directories open with FILE_FLAG_BACKUP_SEMANTICS
    }

    [Fact]
    public void Identity_SurvivesRenameAndMove_AndLeavesNoHandleOpen()
    {
        var path = _dir.Write("photo.png", "pixels");
        var before = _identity.TryGetIdentity(path);
        var moved = _dir.File(Path.Combine("sub", "renamed.png"));
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);

        File.Move(path, moved);

        Assert.Equal(before, _identity.TryGetIdentity(moved));
        using (new FileStream(moved, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            // An exclusive open succeeds only when the service closed its handle.
        }

        File.Delete(moved);
        Assert.False(File.Exists(moved));
    }

    [Fact]
    public void Identity_WhileAnotherProgramHasTheFileOpen_IsStillRead()
    {
        var path = _dir.Write("locked.pdf", "x");
        var expected = _identity.TryGetIdentity(path);

        using var other = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);

        Assert.Equal(expected, _identity.TryGetIdentity(path));
    }

    [Theory]
    [InlineData("NTFS", true)]
    [InlineData("ReFS", true)]
    [InlineData("FAT32", false)]
    [InlineData("exFAT", false)]
    [InlineData(null, false)]
    public void HasStableFileIds_OnlyForNtfsAndReFS(string? fileSystem, bool expected)
        => Assert.Equal(expected, NtfsFileIdentityService.HasStableFileIds(fileSystem));

    [Fact]
    public async Task Chain_FollowsRenameAndMoveOnTheSameVolume()
    {
        var path = _dir.Write("contract.pdf", "v1");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        var moved = _dir.File(Path.Combine("archive", "contract-final.pdf"));
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.Move(path, moved);
        File.WriteAllText(moved, "v2");

        var v2 = await store.SnapshotAsync(moved, VersionReasons.Saved, ct);

        var list = await store.ListAsync(moved, ct);
        Assert.Equal([v2, v1], list.Select(v => v.Id));
        Assert.Equal(1, (await store.StatsAsync(ct)).FileCount);
        Assert.Equal(list[0].Identity, list[1].Identity);
        Assert.Equal([v2, v1], (await store.ListByIdentityAsync(_identity.TryGetIdentity(moved)!.Value, ct)).Select(v => v.Id));
    }

    [Fact]
    public async Task ReplacedFile_StartsANewChain_AndRebindJoinsItToThePreviousOne()
    {
        var path = _dir.Write("scan.pdf", "original");
        await using var store = _dir.CreateStore(_time);
        var ct = TestContext.Current.CancellationToken;
        var v1 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);
        var oldIdentity = _identity.TryGetIdentity(path)!.Value;
        TestDirectory.ReplaceAtomically(path, "replaced by another program");
        var newIdentity = _identity.TryGetIdentity(path)!.Value;
        Assert.NotEqual(oldIdentity, newIdentity);

        var v2 = await store.SnapshotAsync(path, VersionReasons.Opened, ct);

        Assert.Equal(2, (await store.StatsAsync(ct)).FileCount);
        Assert.Equal([v2], (await store.ListByIdentityAsync(newIdentity, ct)).Select(v => v.Id));
        Assert.Equal([v1], (await store.ListByIdentityAsync(oldIdentity, ct)).Select(v => v.Id));
        Assert.Equal([v2, v1], (await store.ListAsync(path, ct)).Select(v => v.Id)); // the path still finds both

        Assert.True(await store.RebindIdentityAsync(oldIdentity, path, ct));

        Assert.Equal(1, (await store.StatsAsync(ct)).FileCount);
        Assert.Equal([v2, v1], (await store.ListByIdentityAsync(newIdentity, ct)).Select(v => v.Id));
        Assert.Empty(await store.ListByIdentityAsync(oldIdentity, ct));
        Assert.False(await store.RebindIdentityAsync(oldIdentity, path, ct));
    }

    [Fact]
    public async Task WithoutFileIds_ChainsArePathKeyed()
    {
        var path = _dir.Write("network.png", "x");
        await using var store = new SqliteVersionStore(new VersionStoreOptions { RootDirectory = _dir.StoreRoot }, new NoIdentityService(), _time);
        var ct = TestContext.Current.CancellationToken;

        var info = await store.SnapshotAsync(new VersionSnapshotRequest(path, VersionReasons.Opened), ct);
        File.WriteAllText(path, "y");
        await store.SnapshotAsync(path, VersionReasons.Saved, ct);

        Assert.True(info!.Identity!.Value.IsPathKeyed);
        Assert.Equal(FileIdentity.FromPath(path), info.Identity.Value);
        Assert.Equal(2, (await store.ListAsync(path, ct)).Count);
        Assert.Equal(2, (await store.ListByIdentityAsync(FileIdentity.FromPath(path), ct)).Count);
    }

    /// <summary>An identity service for a file system without stable ids (FAT, network shares).</summary>
    private sealed class NoIdentityService : IFileIdentityService
    {
        public FileIdentity? TryGetIdentity(string path) => null;
    }
}
