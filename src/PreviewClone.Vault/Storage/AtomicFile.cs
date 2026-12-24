namespace PreviewClone.Vault.Storage;

/// <summary>Crash-safe whole-file writes: write a sibling temporary file, flush it to disk, then rename it over the target.</summary>
internal static class AtomicFile
{
    /// <summary>The suffix of in-flight temporary files.</summary>
    public const string TempSuffix = ".tmp";

    /// <summary>Atomically replaces <paramref name="path"/> with <paramref name="content"/> (creating the folder).</summary>
    /// <param name="path">The target file.</param>
    /// <param name="content">The bytes.</param>
    /// <param name="ct">Cancellation token (checked before the rename only; a started write completes).</param>
    /// <returns>A task that completes when the file is in place.</returns>
    public static async Task WriteAllBytesAsync(string path, ReadOnlyMemory<byte> content, CancellationToken ct = default)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new ArgumentException("The path has no folder.", nameof(path));
        Directory.CreateDirectory(folder);
        var temp = Path.Combine(folder, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}{TempSuffix}");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content, CancellationToken.None).ConfigureAwait(false);
                await stream.FlushAsync(CancellationToken.None).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            await RetryAsync(() => File.Move(temp, path, overwrite: true)).ConfigureAwait(false);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Reads a file, or returns <see langword="null"/> when it does not exist.</summary>
    /// <param name="path">The file.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The bytes, or <see langword="null"/>.</returns>
    public static async Task<byte[]?> TryReadAllBytesAsync(string path, CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false);
            }
            catch (FileNotFoundException)
            {
                return null;
            }
            catch (DirectoryNotFoundException)
            {
                return null;
            }
            catch (IOException) when (attempt < 5)
            {
                // Sharing violation while a writer renames the file into place, or a sync client holds it briefly.
                await Task.Delay(40 * (attempt + 1), ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Deletes a file, ignoring a missing file and transient failures.</summary>
    /// <param name="path">The file.</param>
    /// <returns><see langword="true"/> when the file no longer exists.</returns>
    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (IOException)
        {
            return !File.Exists(path);
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Moves a damaged file aside as <c>&lt;name&gt;.&lt;tag&gt;-yyyyMMddHHmmss</c> so its bytes are never lost.</summary>
    /// <param name="path">The file.</param>
    /// <param name="tag">A short tag such as <c>corrupt</c> or <c>bak</c>.</param>
    /// <param name="now">The time used in the name.</param>
    /// <returns>The backup path, or <see langword="null"/> when the file could not be moved.</returns>
    public static string? MoveAside(string path, string tag, DateTimeOffset now)
    {
        var stamp = now.UtcDateTime.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < 100; i++)
        {
            var backup = i == 0 ? $"{path}.{tag}-{stamp}" : $"{path}.{tag}-{stamp}-{i}";
            if (File.Exists(backup))
            {
                continue;
            }

            try
            {
                File.Move(path, backup);
                return backup;
            }
            catch (IOException) when (File.Exists(backup))
            {
                // Lost a race for this name; try the next one.
            }
            catch (IOException)
            {
                return null;
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }

        return null;
    }

    private static async Task RetryAsync(Action action)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                action();
                return;
            }
            catch (Exception ex) when (attempt < 6 && ex is IOException or UnauthorizedAccessException)
            {
                // Antivirus scanners and sync clients (OneDrive) briefly lock freshly written files.
                await Task.Delay(50 * (attempt + 1)).ConfigureAwait(false);
            }
        }
    }
}
