using System.Diagnostics;
using System.Text.Json;

namespace PreviewClone.Core.Abstractions.Preferences;

/// <summary>
/// Stores <see cref="PreviewPreferences"/> as JSON. Saves are atomic (write a temporary file in the same folder, then
/// <see cref="File.Move(string, string, bool)"/> over the target); a missing file yields the defaults and a corrupt or
/// unreadable file yields the defaults and is reported through the log callback and <see cref="LastLoadError"/>.
/// </summary>
public sealed class JsonPreferencesStore : IPreferencesStore
{
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private readonly Action<string, Exception?> _log;
    private PreviewPreferences _current = PreviewPreferences.Default;

    /// <summary>Initializes the store.</summary>
    /// <param name="filePath">The JSON file (its folder is created on save).</param>
    /// <param name="log">
    /// Receives warnings (message, exception) such as a corrupt file; defaults to <see cref="Trace.TraceWarning(string)"/>.
    /// The App forwards it to its <c>ILogger</c>.
    /// </param>
    public JsonPreferencesStore(string filePath, Action<string, Exception?>? log = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        FilePath = Path.GetFullPath(filePath);
        _log = log ?? ((message, ex) => Trace.TraceWarning(ex is null ? message : $"{message} {ex}"));
    }

    /// <inheritdoc />
    public event EventHandler<PreviewPreferences>? Changed;

    /// <summary>Gets the default location: <c>%LocalAppData%\PreviewClone\preferences.json</c>.</summary>
    public static string DefaultFilePath
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PreviewClone", "preferences.json");

    /// <summary>Gets the full path of the JSON file.</summary>
    public string FilePath { get; }

    /// <inheritdoc />
    public PreviewPreferences Current => Volatile.Read(ref _current);

    /// <summary>Gets the error of the last load that fell back to defaults, or <see langword="null"/>.</summary>
    public Exception? LastLoadError { get; private set; }

    /// <inheritdoc />
    public Task LoadAsync() => LoadAsync(CancellationToken.None);

    /// <summary>Loads the preferences; a missing or corrupt file yields the defaults.</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when <see cref="Current"/> is updated.</returns>
    public async Task LoadAsync(CancellationToken ct)
    {
        PreviewPreferences loaded;
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            loaded = await ReadFileAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _ioGate.Release();
        }

        SetCurrent(loaded);
    }

    /// <inheritdoc />
    public Task SaveAsync(PreviewPreferences preferences) => SaveAsync(preferences, CancellationToken.None);

    /// <summary>Persists the preferences atomically and makes them current.</summary>
    /// <param name="preferences">The preferences.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A task that completes when the file is replaced.</returns>
    public async Task SaveAsync(PreviewPreferences preferences, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        var sanitized = preferences.Sanitize();
        await _ioGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, $".{Path.GetFileName(FilePath)}.{Guid.NewGuid():N}.tmp");
            try
            {
                var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous | FileOptions.WriteThrough);
                await using (stream.ConfigureAwait(false))
                {
                    await JsonSerializer.SerializeAsync(stream, sanitized, PreferencesJsonContext.Default.PreviewPreferences, ct).ConfigureAwait(false);
                    await stream.FlushAsync(ct).ConfigureAwait(false);
                }

                File.Move(temp, FilePath, overwrite: true);
            }
            catch
            {
                TryDelete(temp);
                throw;
            }
        }
        finally
        {
            _ioGate.Release();
        }

        SetCurrent(sanitized);
    }

    private async Task<PreviewPreferences> ReadFileAsync(CancellationToken ct)
    {
        if (!File.Exists(FilePath))
        {
            LastLoadError = null;
            return PreviewPreferences.Default;
        }

        try
        {
            var stream = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            PreviewPreferences value;
            await using (stream.ConfigureAwait(false))
            {
                value = await StoredJson.ReadAsync(stream, PreferencesJsonContext.Default.PreviewPreferences, PreviewPreferences.Default, ct).ConfigureAwait(false);
            }

            LastLoadError = null;
            return value.Sanitize();
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidOperationException)
        {
            LastLoadError = ex;
            _log($"The preferences file '{FilePath}' could not be read; defaults are used until preferences are saved again.", ex);
            return PreviewPreferences.Default;
        }
    }

    private void SetCurrent(PreviewPreferences value)
    {
        var previous = Interlocked.Exchange(ref _current, value);
        if (!Equals(previous, value))
        {
            Changed?.Invoke(this, value);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort: a stale temporary file is harmless and ignored on load.
        }
        catch (UnauthorizedAccessException)
        {
            // Best effort, as above.
        }
    }
}
