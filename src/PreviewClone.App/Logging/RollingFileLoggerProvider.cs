using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace PreviewClone.App.Logging;

/// <summary>
/// A small, dependency-free rolling file logger: one file per day (<c>previewclone-yyyyMMdd.log</c>), rolled to
/// <c>-1</c>, <c>-2</c>… when a file exceeds <see cref="MaxFileBytes"/>, keeping the newest <see cref="MaxFiles"/> files.
/// Writes are serialised and flushed per entry so a crash never loses the last lines.
/// </summary>
public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    /// <summary>The size at which the current file is rolled.</summary>
    public const long MaxFileBytes = 4 * 1024 * 1024;

    /// <summary>The number of log files kept.</summary>
    public const int MaxFiles = 14;

    private readonly object _gate = new();
    private readonly string _folder;
    private readonly ConcurrentDictionary<string, FileLogger> _loggers = new(StringComparer.Ordinal);
    private StreamWriter? _writer;
    private string? _currentPath;
    private DateOnly _currentDay;
    private bool _disposed;

    /// <summary>Initializes the provider.</summary>
    /// <param name="folder">The log folder (created on first write).</param>
    /// <param name="minimumLevel">The minimum level written to the file.</param>
    public RollingFileLoggerProvider(string folder, LogLevel minimumLevel = LogLevel.Information)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = folder;
        MinimumLevel = minimumLevel;
    }

    /// <summary>Gets the minimum level written to the file.</summary>
    public LogLevel MinimumLevel { get; }

    /// <summary>Gets the path of the file currently written, or <see langword="null"/> before the first entry.</summary>
    public string? CurrentFilePath
    {
        get
        {
            lock (_gate)
            {
                return _currentPath;
            }
        }
    }

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => _loggers.GetOrAdd(categoryName, name => new FileLogger(this, name));

    /// <summary>Flushes buffered output to disk.</summary>
    public void Flush()
    {
        lock (_gate)
        {
            try
            {
                _writer?.Flush();
            }
            catch (IOException)
            {
                // Logging must never throw.
            }
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            try
            {
                _writer?.Dispose();
            }
            catch (IOException)
            {
                // Best effort.
            }

            _writer = null;
        }
    }

    internal void Write(string category, LogLevel level, EventId eventId, string message, Exception? exception)
    {
        var now = DateTimeOffset.Now;
        var sb = new StringBuilder(128 + message.Length);
        sb.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture))
            .Append(" [").Append(LevelTag(level)).Append("] ")
            .Append(category);
        if (eventId.Id != 0)
        {
            sb.Append('[').Append(eventId.Id.ToString(CultureInfo.InvariantCulture)).Append(']');
        }

        sb.Append(" (T").Append(Environment.CurrentManagedThreadId.ToString(CultureInfo.InvariantCulture)).Append("): ")
            .Append(message);
        if (exception is not null)
        {
            sb.AppendLine().Append(exception);
        }

        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                EnsureWriter(DateOnly.FromDateTime(now.LocalDateTime));
                _writer!.WriteLine(sb.ToString());
                _writer.Flush();
                if (_writer.BaseStream.Length >= MaxFileBytes)
                {
                    RollCurrentFile();
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // A logging failure (disk full, locked file) must never take the app down.
                _writer = null;
                _currentPath = null;
            }
        }
    }

    private static string LevelTag(LogLevel level) => level switch
    {
        LogLevel.Trace => "TRC",
        LogLevel.Debug => "DBG",
        LogLevel.Information => "INF",
        LogLevel.Warning => "WRN",
        LogLevel.Error => "ERR",
        LogLevel.Critical => "CRT",
        _ => "---",
    };

    private void EnsureWriter(DateOnly day)
    {
        if (_writer is not null && day == _currentDay)
        {
            return;
        }

        _writer?.Dispose();
        Directory.CreateDirectory(_folder);
        _currentDay = day;
        _currentPath = Path.Combine(_folder, string.Create(CultureInfo.InvariantCulture, $"previewclone-{day:yyyyMMdd}.log"));
        var stream = new FileStream(_currentPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
        PruneOldFiles();
    }

    private void RollCurrentFile()
    {
        if (_currentPath is null || _writer is null)
        {
            return;
        }

        _writer.Dispose();
        _writer = null;
        var stem = Path.Combine(_folder, Path.GetFileNameWithoutExtension(_currentPath));
        var index = 1;
        string target;
        do
        {
            target = string.Create(CultureInfo.InvariantCulture, $"{stem}-{index++}.log");
        }
        while (File.Exists(target));

        File.Move(_currentPath, target);
        var stream = new FileStream(_currentPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        _writer = new StreamWriter(stream, new UTF8Encoding(false)) { AutoFlush = false };
        PruneOldFiles();
    }

    private void PruneOldFiles()
    {
        try
        {
            var files = new DirectoryInfo(_folder).GetFiles("previewclone-*.log")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(MaxFiles);
            foreach (var file in files)
            {
                if (!string.Equals(file.FullName, _currentPath, StringComparison.OrdinalIgnoreCase))
                {
                    file.Delete();
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Pruning is best effort.
        }
    }

    private sealed class FileLogger(RollingFileLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
            => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None && logLevel >= owner.MinimumLevel;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }

            ArgumentNullException.ThrowIfNull(formatter);
            owner.Write(category, logLevel, eventId, formatter(state, exception), exception);
        }
    }
}
