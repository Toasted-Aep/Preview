namespace PreviewClone.QuickLook.Media;

/// <summary>Puts a finished file in the place of another one.</summary>
public static class FileReplacement
{
    /// <summary>
    /// Replaces a file in one step of the file system. The new content is on the disk before that, so that a power failure leaves one
    /// of the two files whole.
    /// </summary>
    /// <param name="temporary">The new file, in the same folder.</param>
    /// <param name="target">The file whose place it takes.</param>
    public static void Commit(string temporary, string target)
    {
        ArgumentException.ThrowIfNullOrEmpty(temporary);
        ArgumentException.ThrowIfNullOrEmpty(target);
        using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
        {
            stream.Flush(flushToDisk: true);
        }

        if (File.Exists(target))
        {
            try
            {
                // Keeps the permissions and the time of creation of the old file.
                File.Replace(temporary, target, null, ignoreMetadataErrors: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException && File.Exists(temporary))
            {
                // Network drives and some file systems do not know this. If the old file is gone already, the new one still takes its name.
            }
        }

        File.Move(temporary, target, overwrite: true);
    }

    /// <summary>Deletes the temporary file, unless it is all that is left.</summary>
    /// <param name="temporary">The temporary file.</param>
    /// <param name="original">The file it was made from.</param>
    /// <returns><see langword="false"/> when it had to be kept.</returns>
    public static bool CleanUp(string temporary, string original)
    {
        if (!File.Exists(temporary))
        {
            return true;
        }

        if (!File.Exists(original))
        {
            return false;
        }

        File.Delete(temporary);
        return true;
    }
}
