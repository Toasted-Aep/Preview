namespace PreviewClone.Metadata.Writing;

/// <summary>Temp-file-and-replace helpers: the target file is either fully replaced or left untouched.</summary>
internal static class AtomicFile
{
    /// <summary>Returns a unique hidden temporary path next to <paramref name="path"/> (same volume, so the replace is atomic).</summary>
    public static string CreateTempPath(string path)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(path)) ?? throw new ArgumentException("The path has no directory.", nameof(path));
        return Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
    }

    /// <summary>Replaces <paramref name="target"/> with <paramref name="temp"/>, keeping the target's attributes when possible.</summary>
    public static void Replace(string temp, string target)
    {
        if (File.Exists(target))
        {
            try
            {
                File.Replace(temp, target, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (IOException) when (File.Exists(temp))
            {
                // File systems without ReplaceFile support: fall back to an overwriting move.
            }
            catch (PlatformNotSupportedException) when (File.Exists(temp))
            {
            }
        }

        File.Move(temp, target, overwrite: true);
    }

    /// <summary>Deletes a temporary file, ignoring failures.</summary>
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
}
