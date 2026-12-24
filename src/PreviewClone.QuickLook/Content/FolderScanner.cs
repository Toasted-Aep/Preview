namespace PreviewClone.QuickLook.Content;

/// <summary>The size of a folder, as far as it is known.</summary>
/// <param name="Bytes">The size of all files.</param>
/// <param name="Files">The number of files, in all folders below.</param>
/// <param name="Folders">The number of folders, in all folders below.</param>
/// <param name="TopLevelItems">The number of files and folders directly in the folder.</param>
/// <param name="IsComplete">Whether everything was counted.</param>
/// <param name="Skipped">The number of folders that could not be read.</param>
public sealed record FolderSize(long Bytes, long Files, long Folders, long TopLevelItems, bool IsComplete, long Skipped);

/// <summary>Counts what is in a folder, without following links to other places.</summary>
public static class FolderScanner
{
    private static readonly TimeSpan s_reportEvery = TimeSpan.FromMilliseconds(150);

    /// <summary>Counts the files and their size.</summary>
    /// <param name="folder">The folder.</param>
    /// <param name="progress">Gets intermediate results a few times a second.</param>
    /// <param name="ct">Stops the scan; it is asked before every file.</param>
    /// <returns>The size.</returns>
    /// <exception cref="OperationCanceledException">The scan was stopped.</exception>
    public static Task<FolderSize> ScanAsync(string folder, IProgress<FolderSize>? progress, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(folder);
        return Task.Run(() => Scan(folder, progress, ct), ct);
    }

    private static FolderSize Scan(string root, IProgress<FolderSize>? progress, CancellationToken ct)
    {
        long bytes = 0, files = 0, folders = 0, top = 0, skipped = 0;
        var last = Environment.TickCount64;
        var pending = new Stack<string>([root]);
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (pending.TryPop(out var folder))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos("*", options))
                {
                    ct.ThrowIfCancellationRequested();
                    top += ReferenceEquals(folder, root) ? 1 : 0;
                    if (entry is FileInfo file)
                    {
                        files++;
                        bytes += file.Length;
                    }
                    else
                    {
                        folders++;
                        if (entry.LinkTarget is null)
                        {
                            pending.Push(entry.FullName);
                        }
                    }

                    if (progress is not null && Environment.TickCount64 - last > s_reportEvery.TotalMilliseconds)
                    {
                        last = Environment.TickCount64;
                        progress.Report(new FolderSize(bytes, files, folders, top, false, skipped));
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            {
                skipped++; // no permission, or deleted meanwhile
            }
        }

        return new FolderSize(bytes, files, folders, top, true, skipped);
    }
}
