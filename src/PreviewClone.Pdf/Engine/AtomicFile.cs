namespace PreviewClone.Pdf.Engine;

/// <summary>
/// Atomic file replacement for the direct-on-file workflow: output is written to a temporary file in the target's folder
/// (same volume) and then swapped in, so a crash or error never leaves a half-written PDF at the target path.
/// </summary>
internal static class AtomicFile
{
    /// <summary>Returns a unique temporary path next to <paramref name="targetPath"/>.</summary>
    /// <param name="targetPath">The final path.</param>
    /// <returns>The temporary path (the file does not exist yet).</returns>
    public static string CreateTempPath(string targetPath)
    {
        var full = Path.GetFullPath(targetPath);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("The output path has no folder.", nameof(targetPath));
        Directory.CreateDirectory(directory);
        return Path.Combine(directory, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
    }

    /// <summary>Moves <paramref name="tempPath"/> over <paramref name="targetPath"/>.</summary>
    /// <remarks>
    /// An existing target is replaced with <see cref="File.Replace(string, string, string?, bool)"/> (keeps its ACL,
    /// attributes and creation time); when the file system does not support that, <see cref="File.Move(string, string, bool)"/>
    /// with overwrite performs an atomic rename on the same volume.
    /// </remarks>
    /// <param name="tempPath">The finished temporary file.</param>
    /// <param name="targetPath">The final path.</param>
    public static void Commit(string tempPath, string targetPath)
    {
        var target = Path.GetFullPath(targetPath);
        if (File.Exists(target))
        {
            try
            {
                File.Replace(tempPath, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Fall back to a plain atomic rename below.
            }
        }

        File.Move(tempPath, target, overwrite: true);
    }

    /// <summary>Deletes a temporary file, ignoring failures.</summary>
    /// <param name="path">The file, or <see langword="null"/>.</param>
    public static void TryDelete(string? path)
    {
        if (path is null)
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a leftover hidden .tmp file is harmless.
        }
    }

    /// <summary>Writes a file atomically.</summary>
    /// <param name="targetPath">The final path.</param>
    /// <param name="write">Writes the content to the temporary path.</param>
    /// <returns>A task that completes when the file is in place.</returns>
    public static async Task WriteAsync(string targetPath, Func<string, Task> write)
    {
        var temp = CreateTempPath(targetPath);
        try
        {
            await write(temp).ConfigureAwait(false);
            Commit(temp, targetPath);
        }
        finally
        {
            TryDelete(File.Exists(temp) ? temp : null);
        }
    }
}
