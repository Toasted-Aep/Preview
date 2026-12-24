using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.Versioning;

/// <summary>
/// Re-keys a version chain after the app itself replaced a file. Atomic saves and restores (<see cref="File.Replace(string, string, string?)"/>
/// of a temporary sibling) give the file a new NTFS file id; without re-keying, the next snapshot would start a new chain
/// as if another program had replaced the file.
/// </summary>
public interface IVersionChainRebinder
{
    /// <summary>
    /// Moves the chain of <paramref name="previous"/> to the identity the file at <paramref name="path"/> has now (and to that
    /// path). A chain already keyed by the new identity is merged into it.
    /// </summary>
    /// <param name="previous">The identity the file had before the app replaced it.</param>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns><see langword="true"/> when a chain was found and re-keyed.</returns>
    Task<bool> RebindIdentityAsync(FileIdentity previous, string path, CancellationToken ct = default);
}
