namespace PreviewClone.Vault.Storage;

/// <summary>
/// A cross-process exclusive lock backed by a lock file opened with <see cref="FileShare.None"/> and
/// <see cref="FileOptions.DeleteOnClose"/> (two app instances never interleave a read-modify-write of the same vault).
/// </summary>
internal sealed class FileLock : IDisposable
{
    private readonly FileStream stream;

    private FileLock(FileStream stream) => this.stream = stream;

    /// <summary>Acquires the lock, retrying while another process holds it.</summary>
    /// <param name="path">The lock file path.</param>
    /// <param name="timeout">How long to wait.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The held lock.</returns>
    /// <exception cref="TimeoutException">Another process held the lock for the whole timeout.</exception>
    public static async Task<FileLock> AcquireAsync(string path, TimeSpan timeout, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                return new FileLock(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
            }
            catch (IOException) when (DateTime.UtcNow < deadline)
            {
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            catch (UnauthorizedAccessException) when (DateTime.UtcNow < deadline)
            {
                // A pending delete-on-close from the previous holder.
                await Task.Delay(25, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new TimeoutException($"The vault is locked by another process ({Path.GetFileName(path)}).", ex);
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose() => stream.Dispose();
}
