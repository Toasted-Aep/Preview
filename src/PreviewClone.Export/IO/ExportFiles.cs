using System.Globalization;
using System.Text;
using PreviewClone.Core.Abstractions.Export;

namespace PreviewClone.Export.IO;

/// <summary>File-system helpers for atomic writes and output naming.</summary>
internal static class ExportFiles
{
    /// <summary>Returns a hidden temporary path next to <paramref name="target"/> that keeps its extension.</summary>
    public static string CreateTempPath(string target)
    {
        var full = Path.GetFullPath(target);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("The path has no directory.", nameof(target));
        Directory.CreateDirectory(directory);
        var name = Path.GetFileNameWithoutExtension(full);
        return Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $".{name}.{Guid.NewGuid():N}.tmp{Path.GetExtension(full)}"));
    }

    /// <summary>How old a file left in a private temporary folder must be before it is swept (a crashed or killed export).</summary>
    public static readonly TimeSpan StaleTempFileAge = TimeSpan.FromHours(12);

    private static readonly HashSet<string> SweptFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Returns a new file path in <c>%TEMP%/PreviewClone/<paramref name="folderName"/></c> (created when missing). The first
    /// call per folder and process also deletes files older than <see cref="StaleTempFileAge"/> there, so copies left
    /// behind by a crashed or killed export do not accumulate. Callers delete their file when done.
    /// </summary>
    /// <param name="folderName">The private sub-folder (for example <c>RedactedExports</c>).</param>
    /// <param name="extension">The file extension, with its leading dot.</param>
    /// <returns>The path of a file that does not exist yet.</returns>
    public static string CreatePrivateTempPath(string folderName, string extension)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folderName);
        var directory = Path.Combine(Path.GetTempPath(), "PreviewClone", folderName);
        Directory.CreateDirectory(directory);
        bool sweep;
        lock (SweptFolders)
        {
            sweep = SweptFolders.Add(directory);
        }

        if (sweep)
        {
            SweepStaleFiles(directory, DateTime.UtcNow - StaleTempFileAge);
        }

        return Path.Combine(directory, Guid.NewGuid().ToString("N") + extension);
    }

    /// <summary>Deletes the files of <paramref name="directory"/> last written before <paramref name="olderThanUtc"/>, ignoring failures.</summary>
    /// <param name="directory">The folder.</param>
    /// <param name="olderThanUtc">The cut-off.</param>
    internal static void SweepStaleFiles(string directory, DateTime olderThanUtc)
    {
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles())
            {
                if (file.LastWriteTimeUtc < olderThanUtc)
                {
                    TryDelete(file.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            // Best effort only.
        }
    }

    /// <summary>Atomically moves a finished temporary file over <paramref name="target"/>.</summary>
    public static void Commit(string temp, string target)
    {
        // Make the new bytes durable before they become the target, so a power loss can never leave a renamed but
        // empty or torn file (FlushFileBuffers flushes the file's cached data whichever handle wrote it).
        using (var flush = new FileStream(temp, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            flush.Flush(flushToDisk: true);
        }

        var full = Path.GetFullPath(target);
        if (File.Exists(full))
        {
            try
            {
                // Replace keeps the target's ACLs, alternate data streams and creation time.
                File.Replace(temp, full, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // Fall back to a plain move (for example on file systems without ReplaceFile support).
            }
        }

        File.Move(temp, full, overwrite: true);
    }

    /// <summary>
    /// Runs <paramref name="produce"/> against a temporary sibling of <paramref name="target"/> and, when it completes
    /// without cancellation, atomically replaces <paramref name="target"/> with it. The temporary file never survives.
    /// </summary>
    /// <returns>The size of the committed file in bytes.</returns>
    public static async Task<long> WriteAtomicAsync(string target, Func<string, Task> produce, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(produce);
        var temp = CreateTempPath(target);
        try
        {
            await produce(temp).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!File.Exists(temp))
            {
                throw new IOException($"The writer did not produce \"{Path.GetFileName(target)}\".");
            }

            Commit(temp, target);
            return SizeOf(target);
        }
        finally
        {
            TryDelete(temp);
        }
    }

    /// <summary>Opens a new temporary output file for an encoder (read/write so seeking encoders work).</summary>
    public static FileStream CreateOutputStream(string path)
        => new(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);

    /// <summary>Deletes a file, ignoring failures.</summary>
    public static void TryDelete(string? path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Returns the size of a file, or 0 when it does not exist.</summary>
    public static long SizeOf(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    /// <summary>Replaces characters that are invalid in file names; never returns an empty name.</summary>
    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Untitled";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(name.Length);
        foreach (var c in name.Trim())
        {
            sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }

        var result = sb.ToString().Trim().TrimEnd('.');
        return result.Length == 0 ? "Untitled" : result;
    }

    /// <summary>Returns "name (2).ext", "name (3).ext" and so on: the first path for which <paramref name="isTaken"/> is false.</summary>
    public static string AppendNumber(string path, Func<string, bool> isTaken)
    {
        if (!isTaken(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);
        for (var n = 2; ; n++)
        {
            var candidate = Path.Combine(directory, string.Create(CultureInfo.InvariantCulture, $"{name} ({n}){extension}"));
            if (!isTaken(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>Resolves the output path of a batch item under <paramref name="policy"/>; null means skip.</summary>
    /// <remarks>Names already produced by this batch are always renamed, never overwritten or skipped.</remarks>
    public static string? ResolveConflict(string path, FileNameConflictPolicy policy, ISet<string> producedByBatch)
    {
        bool Taken(string p) => producedByBatch.Contains(p) || File.Exists(p);

        if (producedByBatch.Contains(path))
        {
            return AppendNumber(path, Taken);
        }

        if (!File.Exists(path))
        {
            return path;
        }

        return policy switch
        {
            FileNameConflictPolicy.Overwrite => path,
            FileNameConflictPolicy.Skip => null,
            _ => AppendNumber(path, Taken),
        };
    }
}
