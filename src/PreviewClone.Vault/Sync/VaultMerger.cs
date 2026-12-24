using System.Security.Cryptography;
using System.Text;
using PreviewClone.Vault.Serialization;

namespace PreviewClone.Vault.Sync;

/// <summary>One signature id's state on one side of a merge: a live signature or a tombstone.</summary>
internal sealed class VaultEntry
{
    private VaultEntry(Guid id, SignatureDto? signature, TombstoneDto? tombstone, string hash)
    {
        Id = id;
        Signature = signature;
        Tombstone = tombstone;
        Hash = hash;
    }

    /// <summary>Gets the id.</summary>
    public Guid Id { get; }

    /// <summary>Gets the live signature, or <see langword="null"/> for a tombstone.</summary>
    public SignatureDto? Signature { get; }

    /// <summary>Gets the tombstone, or <see langword="null"/> for a live signature.</summary>
    public TombstoneDto? Tombstone { get; }

    /// <summary>Gets the content hash (compared with the merge base).</summary>
    public string Hash { get; }

    /// <summary>Gets a value indicating whether this is a live signature.</summary>
    public bool IsLive => Signature is not null;

    /// <summary>Gets the last-writer-wins timestamp.</summary>
    public DateTimeOffset Timestamp => Signature?.ModifiedAt ?? Tombstone!.DeletedAt;

    /// <summary>Creates a live entry.</summary>
    /// <param name="signature">The signature.</param>
    /// <returns>The entry.</returns>
    public static VaultEntry Live(SignatureDto signature) => new(signature.Id, signature, null, SignatureMapper.ContentHash(signature));

    /// <summary>Creates a tombstone entry.</summary>
    /// <param name="tombstone">The tombstone.</param>
    /// <returns>The entry.</returns>
    public static VaultEntry Deleted(TombstoneDto tombstone)
        => new(tombstone.Id, null, tombstone, "T:" + tombstone.DeletedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Indexes signatures and tombstones by id (a live signature beats a tombstone with the same id).</summary>
    /// <param name="signatures">The signatures.</param>
    /// <param name="tombstones">The tombstones.</param>
    /// <returns>The entries.</returns>
    public static Dictionary<Guid, VaultEntry> Index(IEnumerable<SignatureDto> signatures, IEnumerable<TombstoneDto> tombstones)
    {
        var entries = new Dictionary<Guid, VaultEntry>();
        foreach (var t in tombstones)
        {
            if (!entries.TryGetValue(t.Id, out var existing) || existing.Timestamp < t.DeletedAt)
            {
                entries[t.Id] = Deleted(t);
            }
        }

        foreach (var s in signatures)
        {
            if (!entries.TryGetValue(s.Id, out var existing) || !existing.IsLive || existing.Timestamp < s.ModifiedAt)
            {
                entries[s.Id] = Live(s);
            }
        }

        return entries;
    }
}

/// <summary>The result of <see cref="VaultMerger.Merge"/>.</summary>
/// <param name="Entries">The merged entries (the new state of both sides).</param>
/// <param name="Added">Live signatures that appeared locally from the remote side.</param>
/// <param name="Updated">Local live signatures replaced by a newer remote version.</param>
/// <param name="Deleted">Local live signatures removed by a remote tombstone.</param>
/// <param name="Conflicts">Ids changed on both sides since the last sync.</param>
/// <param name="LocalChanged">Whether the merged state differs from the local state.</param>
/// <param name="RemoteChanged">Whether the merged state differs from the remote state.</param>
internal sealed record VaultMergeResult(
    IReadOnlyDictionary<Guid, VaultEntry> Entries,
    int Added,
    int Updated,
    int Deleted,
    int Conflicts,
    bool LocalChanged,
    bool RemoteChanged);

/// <summary>
/// The three-way, per-signature merge of the sync protocol (M3-DESIGN §7). The base is the hash of every entry at the last
/// successful sync on this machine. Rules: a side that did not change since the base takes the other side's version;
/// when both changed, two live versions resolve last-writer-wins by <see cref="SignatureDto.ModifiedAt"/> and the loser is kept
/// as a "(conflict copy)" when its ink differs (a signature is never lost); an edit always beats a concurrent delete; two
/// deletes keep the later tombstone. Tombstones older than the retention are dropped.
/// </summary>
internal static class VaultMerger
{
    /// <summary>The suffix appended to the name of a conflict copy.</summary>
    public const string ConflictCopySuffix = " (conflict copy)";

    /// <summary>Merges local and remote entries.</summary>
    /// <param name="local">The local entries.</param>
    /// <param name="remote">The remote entries.</param>
    /// <param name="syncBase">The entry hashes at the last sync.</param>
    /// <param name="tombstoneCutoff">Tombstones deleted before this instant are dropped.</param>
    /// <returns>The result.</returns>
    public static VaultMergeResult Merge(
        IReadOnlyDictionary<Guid, VaultEntry> local,
        IReadOnlyDictionary<Guid, VaultEntry> remote,
        IReadOnlyDictionary<Guid, string> syncBase,
        DateTimeOffset tombstoneCutoff)
    {
        var merged = new Dictionary<Guid, VaultEntry>();
        var copies = new List<(VaultEntry Copy, bool FromRemote)>();
        int added = 0, updated = 0, deleted = 0, conflicts = 0;
        foreach (var id in local.Keys.Union(remote.Keys).Order())
        {
            local.TryGetValue(id, out var l);
            remote.TryGetValue(id, out var r);
            VaultEntry result;
            if (l is null)
            {
                result = r!;
                added += r!.IsLive ? 1 : 0;
            }
            else if (r is null || l.Hash == r.Hash)
            {
                result = l;
            }
            else
            {
                var hasBase = syncBase.TryGetValue(id, out var b);
                var localChanged = !hasBase || l.Hash != b;
                var remoteChanged = !hasBase || r.Hash != b;
                if (!remoteChanged)
                {
                    result = l;
                }
                else if (!localChanged)
                {
                    result = r;
                    (added, updated, deleted) = Count(l, r, added, updated, deleted);
                }
                else
                {
                    conflicts += l.IsLive || r.IsLive ? 1 : 0;
                    result = ResolveConflict(l, r, copies);
                    (added, updated, deleted) = Count(l, result, added, updated, deleted);
                }
            }

            if (result.IsLive || result.Tombstone!.DeletedAt >= tombstoneCutoff)
            {
                merged[id] = result;
            }
        }

        foreach (var (copy, fromRemote) in copies)
        {
            if (merged.TryAdd(copy.Id, copy) && fromRemote && !local.ContainsKey(copy.Id))
            {
                added++;
            }
        }

        return new VaultMergeResult(merged, added, updated, deleted, conflicts, !SameState(merged, local), !SameState(merged, remote));
    }

    /// <summary>Returns the deterministic id of the conflict copy of an entry (both machines create the same copy).</summary>
    /// <param name="loser">The losing entry.</param>
    /// <returns>The id.</returns>
    public static Guid ConflictCopyId(VaultEntry loser)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("conflict-copy:" + loser.Id.ToString("N") + ":" + loser.Hash));
        hash[7] = (byte)((hash[7] & 0x0F) | 0x80); // RFC 9562 version 8 (custom).
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // RFC 4122 variant.
        return new Guid(hash.AsSpan(0, 16));
    }

    private static VaultEntry ResolveConflict(VaultEntry l, VaultEntry r, List<(VaultEntry Copy, bool FromRemote)> copies)
    {
        if (l.IsLive && r.IsLive)
        {
            var remoteWins = r.Timestamp > l.Timestamp || (r.Timestamp == l.Timestamp && string.CompareOrdinal(r.Hash, l.Hash) > 0);
            var (winner, loser) = remoteWins ? (r, l) : (l, r);
            if (SignatureMapper.GeometryHash(winner.Signature!) != SignatureMapper.GeometryHash(loser.Signature!))
            {
                var name = loser.Signature!.Name.EndsWith(ConflictCopySuffix, StringComparison.Ordinal) ? loser.Signature.Name : loser.Signature.Name + ConflictCopySuffix;
                copies.Add((VaultEntry.Live(loser.Signature with { Id = ConflictCopyId(loser), Name = name }), !remoteWins));
            }

            return winner;
        }

        if (l.IsLive != r.IsLive)
        {
            // An edit beats a concurrent delete: deleting never destroys work done elsewhere.
            return l.IsLive ? l : r;
        }

        return r.Timestamp > l.Timestamp ? r : l;
    }

    private static (int Added, int Updated, int Deleted) Count(VaultEntry before, VaultEntry after, int added, int updated, int deleted)
    {
        if (ReferenceEquals(before, after) || before.Hash == after.Hash)
        {
            return (added, updated, deleted);
        }

        return (before.IsLive, after.IsLive) switch
        {
            (true, true) => (added, updated + 1, deleted),
            (false, true) => (added + 1, updated, deleted),
            (true, false) => (added, updated, deleted + 1),
            _ => (added, updated, deleted),
        };
    }

    private static bool SameState(IReadOnlyDictionary<Guid, VaultEntry> a, IReadOnlyDictionary<Guid, VaultEntry> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var other) && other.Hash == kv.Value.Hash);
}
