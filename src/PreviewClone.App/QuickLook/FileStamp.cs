namespace PreviewClone.App.QuickLook;

/// <summary>Size and time of a file, by which a change of another program is noticed.</summary>
/// <param name="Length">The size.</param>
/// <param name="Written">When it was written last.</param>
internal readonly record struct FileStamp(long Length, DateTime Written)
{
    /// <summary>Reads the stamp of a file.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The stamp, or the default when there is no such file.</returns>
    public static FileStamp Of(string path)
    {
        try
        {
            return new FileInfo(path) is { Exists: true } file ? new FileStamp(file.Length, file.LastWriteTimeUtc) : default;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return default;
        }
    }
}
