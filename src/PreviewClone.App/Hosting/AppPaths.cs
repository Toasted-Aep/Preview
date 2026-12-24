namespace PreviewClone.App.Hosting;

/// <summary>Well-known per-user locations of the shell (all under <c>%LocalAppData%\PreviewClone</c>).</summary>
public sealed class AppPaths
{
    /// <summary>Initializes the paths below <paramref name="root"/>.</summary>
    /// <param name="root">The application data root folder.</param>
    public AppPaths(string root)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(root);
        Root = Path.GetFullPath(root);
    }

    /// <summary>Gets the default instance rooted at <c>%LocalAppData%\PreviewClone</c>.</summary>
    public static AppPaths Default { get; } = new(
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PreviewClone"));

    /// <summary>Gets the application data root folder.</summary>
    public string Root { get; }

    /// <summary>Gets the preferences file (<c>settings.json</c>) read by <c>JsonPreferencesStore</c>.</summary>
    public string SettingsFile => Path.Combine(Root, "settings.json");

    /// <summary>Gets the App-only shell state file (toolbar customisation, sidebar width, last viewed pages).</summary>
    public string ShellStateFile => Path.Combine(Root, "shell.json");

    /// <summary>Gets the rolling log folder.</summary>
    public string LogsFolder => Path.Combine(Root, "logs");

    /// <summary>Gets the folder for temporary files (drag-out extraction, share payloads).</summary>
    public string TempFolder => Path.Combine(Path.GetTempPath(), "PreviewClone");

    /// <summary>Creates a unique temporary file path with the given extension (the folder is created).</summary>
    /// <param name="fileName">The desired file name (sanitised); a unique sub-folder keeps the name intact.</param>
    /// <returns>The full path; the file itself is not created.</returns>
    public string CreateTempFilePath(string fileName)
    {
        var safe = string.Concat((string.IsNullOrWhiteSpace(fileName) ? "Untitled" : fileName)
            .Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
        var folder = Path.Combine(TempFolder, Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(folder);
        return Path.Combine(folder, safe);
    }
}
