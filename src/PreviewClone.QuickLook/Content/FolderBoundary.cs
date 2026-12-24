namespace PreviewClone.QuickLook.Content;

/// <summary>Decides which files a document may bring along.</summary>
public static class FolderBoundary
{
    /// <summary>Returns whether a file is inside a folder.</summary>
    /// <param name="path">The full path of the file.</param>
    /// <param name="folder">The full path of the folder; the root of a drive ends with a separator, others do not have to.</param>
    /// <returns><see langword="true"/> inside it, at any depth.</returns>
    public static bool Contains(string path, string folder)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(folder);
        return path.StartsWith(Path.EndsInDirectorySeparator(folder) ? folder : folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Returns whether a path begins with the letter of a drive. Every other form can lead to another computer or a device.</summary>
    /// <param name="path">The full path.</param>
    /// <returns><see langword="true"/> for <c>C:\\…</c>.</returns>
    public static bool IsOnDrive(string path) => path is [var letter, ':', '\\', ..] && char.IsAsciiLetter(letter);
}
