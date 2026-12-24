using System.Text.Json;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Hosting;
using PreviewClone.Core.Abstractions.Preferences;

namespace PreviewClone.App.Services;

/// <summary>Loads and atomically saves <see cref="ShellState"/> (<c>%LocalAppData%\PreviewClone\shell.json</c>).</summary>
public sealed class ShellStateStore
{
    private readonly string _path;
    private readonly ILogger<ShellStateStore> _logger;
    private readonly SemaphoreSlim _ioGate = new(1, 1);
    private ShellState _current = ShellState.Default;

    /// <summary>Initializes the store.</summary>
    /// <param name="paths">The application paths.</param>
    /// <param name="logger">The logger.</param>
    public ShellStateStore(AppPaths paths, ILogger<ShellStateStore> logger)
    {
        ArgumentNullException.ThrowIfNull(paths);
        _path = paths.ShellStateFile;
        _logger = logger;
    }

    /// <summary>Raised after <see cref="Current"/> changed.</summary>
    public event EventHandler? Changed;

    /// <summary>Gets the current state.</summary>
    public ShellState Current => Volatile.Read(ref _current);

    /// <summary>Loads the state; a missing or corrupt file yields the defaults.</summary>
    /// <returns>A task that completes when loaded.</returns>
    public async Task LoadAsync()
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (!File.Exists(_path))
            {
                return;
            }

            var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                var loaded = await StoredJson.ReadAsync(stream, ShellStateJsonContext.Default.ShellState, ShellState.Default).ConfigureAwait(false);
                Volatile.Write(ref _current, Sanitize(loaded));
            }
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "The shell state file {Path} could not be read; defaults are used.", _path);
        }
        finally
        {
            _ioGate.Release();
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies <paramref name="update"/> to the current state and saves it in the background.</summary>
    /// <param name="update">The state transformation.</param>
    public void Update(Func<ShellState, ShellState> update)
    {
        ArgumentNullException.ThrowIfNull(update);
        ShellState next;
        ShellState previous;
        do
        {
            previous = Volatile.Read(ref _current);
            next = Sanitize(update(previous));
        }
        while (!ReferenceEquals(Interlocked.CompareExchange(ref _current, next, previous), previous));

        Changed?.Invoke(this, EventArgs.Empty);
        _ = SaveAsync(next);
    }

    /// <summary>Remembers the page last viewed in a PDF.</summary>
    /// <param name="path">The file path.</param>
    /// <param name="pageIndex">The zero-based page index.</param>
    public void RememberPage(string path, int pageIndex)
    {
        if (string.IsNullOrWhiteSpace(path) || pageIndex < 0)
        {
            return;
        }

        var key = Path.GetFullPath(path);
        if (Current.LastViewedPages.TryGetValue(key, out var existing) && existing == pageIndex)
        {
            return;
        }

        Update(s =>
        {
            var pages = new Dictionary<string, int>(s.LastViewedPages, StringComparer.OrdinalIgnoreCase) { [key] = pageIndex };
            var recent = new List<string>(s.RecentPaths.Count + 1) { key };
            recent.AddRange(s.RecentPaths.Where(p => !string.Equals(p, key, StringComparison.OrdinalIgnoreCase)));
            return s with { LastViewedPages = pages, RecentPaths = recent };
        });
    }

    /// <summary>Returns the page last viewed in a PDF, or <see langword="null"/>.</summary>
    /// <param name="path">The file path.</param>
    /// <returns>The zero-based page index.</returns>
    public int? GetRememberedPage(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var key = Path.GetFullPath(path);
        foreach (var pair in Current.LastViewedPages)
        {
            if (string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Value;
            }
        }

        return null;
    }

    private static ShellState Sanitize(ShellState state)
    {
        var recent = state.RecentPaths.Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(ShellState.MaxRememberedPages)
            .ToArray();
        var keep = new HashSet<string>(recent, StringComparer.OrdinalIgnoreCase);
        var pages = state.LastViewedPages
            .Where(p => keep.Contains(p.Key) && p.Value >= 0)
            .ToDictionary(p => p.Key, p => p.Value, StringComparer.OrdinalIgnoreCase);
        var items = state.ToolbarItems.Where(Enum.IsDefined).Distinct().ToArray();
        var width = double.IsFinite(state.SidebarWidth) ? Math.Clamp(state.SidebarWidth, 160, 480) : ShellState.Default.SidebarWidth;
        return state with { RecentPaths = recent, LastViewedPages = pages, ToolbarItems = items, SidebarWidth = width };
    }

    private async Task SaveAsync(ShellState state)
    {
        await _ioGate.WaitAsync().ConfigureAwait(false);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (!ReferenceEquals(state, Volatile.Read(ref _current)))
            {
                return; // A newer state superseded this one; its own save writes the file.
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
            await using (stream.ConfigureAwait(false))
            {
                await JsonSerializer.SerializeAsync(stream, state, ShellStateJsonContext.Default.ShellState).ConfigureAwait(false);
            }

            File.Move(temp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _logger.LogWarning(ex, "The shell state could not be saved to {Path}.", _path);
            try
            {
                File.Delete(temp);
            }
            catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
            {
                // Ignore: a stale temp file is harmless.
            }
        }
        finally
        {
            _ioGate.Release();
        }
    }
}
