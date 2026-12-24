using System.Diagnostics;
using System.Globalization;

namespace PreviewClone.Scene3D;

/// <summary>
/// The private working folders of 3D sessions below <c>%TEMP%\PreviewClone\scene3d</c> (copies of scenes opened from a stream,
/// converted import textures). A session deletes its folder when it closes; <see cref="Sweep"/> removes what a crash left.
/// The folder name starts with the process id, so a folder of a running process is never removed.
/// </summary>
public static class Scene3DTempFolders
{
    /// <summary>Gets the folder that holds the working folders.</summary>
    public static string Root => Path.Combine(Path.GetTempPath(), "PreviewClone", "scene3d");

    /// <summary>Creates a new working folder for this process.</summary>
    /// <returns>The full path.</returns>
    public static string Create()
        => Directory.CreateDirectory(Path.Combine(Root, string.Create(CultureInfo.InvariantCulture, $"{Environment.ProcessId}-{Guid.NewGuid():N}"))).FullName;

    /// <summary>Deletes the working folders whose process has ended (failures are skipped; links are not followed).</summary>
    /// <param name="root">The folder to sweep, or <see langword="null"/> for <see cref="Root"/>.</param>
    /// <returns>The number of folders deleted.</returns>
    public static int Sweep(string? root = null)
    {
        var directory = new DirectoryInfo(root ?? Root);
        if (!directory.Exists)
        {
            return 0;
        }

        var removed = 0;
        foreach (var folder in directory.EnumerateDirectories("*", new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint }))
        {
            try
            {
                if (!BelongsToRunningProcess(folder))
                {
                    folder.Delete(recursive: true);
                    removed++;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Still in use: the next start tries again.
            }
        }

        return removed;
    }

    private static bool BelongsToRunningProcess(DirectoryInfo folder)
    {
        var dash = folder.Name.IndexOf('-', StringComparison.Ordinal);
        if (dash <= 0 || !int.TryParse(folder.Name.AsSpan(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
        {
            return folder.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1); // not one of ours: keep it while it is fresh
        }

        try
        {
            using var process = Process.GetProcessById(id);

            // Windows reuses process ids: a process that started after the folder was made is not its owner.
            return process.StartTime.ToUniversalTime() <= folder.CreationTimeUtc.AddSeconds(2);
        }
        catch (ArgumentException)
        {
            return false; // no such process
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true; // cannot tell: keep it
        }
    }
}
