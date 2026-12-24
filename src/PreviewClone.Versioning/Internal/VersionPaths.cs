namespace PreviewClone.Versioning.Internal;

/// <summary>Path normalisation shared by the identity service, the store and the tracker.</summary>
internal static class VersionPaths
{
    private const string ExtendedPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    /// <summary>Returns the full path without an extended-length prefix and without trailing separators (roots keep theirs).</summary>
    /// <param name="path">A relative or absolute path.</param>
    /// <returns>The normalised full path.</returns>
    public static string Normalize(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path.Replace('/', '\\'));
        if (full.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase))
        {
            full = @"\\" + full[ExtendedUncPrefix.Length..];
        }
        else if (full.StartsWith(ExtendedPrefix, StringComparison.Ordinal))
        {
            full = full[ExtendedPrefix.Length..];
        }

        var root = Path.GetPathRoot(full) ?? string.Empty;
        while (full.Length > root.Length && full.EndsWith('\\'))
        {
            full = full[..^1];
        }

        return full;
    }

    /// <summary>Returns the case-insensitive lookup key of a normalised path (Windows paths ignore case).</summary>
    /// <param name="normalizedPath">A path returned by <see cref="Normalize"/>.</param>
    /// <returns>The key.</returns>
    public static string Key(string normalizedPath) => normalizedPath.ToUpperInvariant();

    /// <summary>Returns the path in the form <c>CreateFileW</c> accepts beyond <c>MAX_PATH</c>.</summary>
    /// <param name="normalizedPath">A path returned by <see cref="Normalize"/>.</param>
    /// <returns>The path, extended-length prefixed when long.</returns>
    public static string ToNative(string normalizedPath)
    {
        if (normalizedPath.Length < 248)
        {
            return normalizedPath;
        }

        return normalizedPath.StartsWith(@"\\", StringComparison.Ordinal)
            ? ExtendedUncPrefix + normalizedPath[2..]
            : ExtendedPrefix + normalizedPath;
    }

    /// <summary>Returns whether a normalised path is on a UNC share.</summary>
    /// <param name="normalizedPath">A path returned by <see cref="Normalize"/>.</param>
    /// <returns><see langword="true"/> for <c>\\server\share\…</c>.</returns>
    public static bool IsUnc(string normalizedPath) => normalizedPath.StartsWith(@"\\", StringComparison.Ordinal);

    /// <summary>Deletes a file, ignoring failures (best-effort cleanup).</summary>
    /// <param name="path">The file.</param>
    /// <returns><see langword="true"/> when the file no longer exists.</returns>
    public static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return !File.Exists(path);
        }
    }
}
