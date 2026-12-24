using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning.Tests;

/// <summary>A unique temporary directory deleted on dispose.</summary>
internal sealed class TestDirectory : IDisposable
{
    private static readonly UTF8Encoding NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public TestDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "PreviewClone.Versioning.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path);
    }

    public string Path { get; }

    public string StoreRoot => System.IO.Path.Combine(Path, "store");

    public string File(string name) => System.IO.Path.Combine(Path, name);

    /// <summary>Writes a file with the given text (UTF-8) and returns its path.</summary>
    public string Write(string name, string content)
    {
        var path = File(name);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content, NoBom);
        return path;
    }

    /// <summary>Overwrites <paramref name="path"/> the way the Export layer saves: temporary sibling + File.Replace (new file id).</summary>
    public static void ReplaceAtomically(string path, string content)
    {
        var temp = path + ".tmp-save";
        System.IO.File.WriteAllText(temp, content, NoBom);
        System.IO.File.Replace(temp, path, null, ignoreMetadataErrors: true);
    }

    public SqliteVersionStore CreateStore(TimeProvider? time = null, long maxSnapshotBytes = 512L * 1024 * 1024)
        => new(new VersionStoreOptions { RootDirectory = StoreRoot, OrphanGracePeriod = TimeSpan.Zero, MaxSnapshotFileBytes = maxSnapshotBytes }, new NtfsFileIdentityService(), time);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: the OS temp cleanup removes leftovers.
        }
    }
}

/// <summary>Helpers shared by the tests.</summary>
internal static class TestData
{
    public static string Sha256(string content) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    public static async Task<string> ReadAllAsync(IVersionStore store, VersionId id)
    {
        using var stream = await store.OpenReadAsync(id);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return await reader.ReadToEndAsync();
    }

    public static PreviewDocument Pdf(string? path) => new(new PdfDocState(), path);

    public static int BlobFileCount(SqliteVersionStore store)
        => Directory.Exists(store.BlobDirectory) ? Directory.GetFiles(store.BlobDirectory, "*.br", SearchOption.AllDirectories).Length : 0;
}

/// <summary>A manual clock whose timers fire synchronously inside <see cref="Advance"/>.</summary>
internal sealed class FakeTimeProvider(DateTimeOffset? start = null) : TimeProvider
{
    private readonly Lock _sync = new();
    private readonly List<FakeTimer> _timers = [];
    private DateTimeOffset _now = start ?? new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero);

    public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public int ActiveTimers
    {
        get
        {
            lock (_sync)
            {
                return _timers.Count(t => t.Due is not null);
            }
        }
    }

    public override DateTimeOffset GetUtcNow()
    {
        lock (_sync)
        {
            return _now;
        }
    }

    public override long GetTimestamp() => GetUtcNow().UtcTicks;

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = new FakeTimer(this, callback, state);
        lock (_sync)
        {
            _timers.Add(timer);
        }

        timer.Change(dueTime, period);
        return timer;
    }

    public void Advance(TimeSpan by)
    {
        DateTimeOffset target;
        lock (_sync)
        {
            target = _now + by;
        }

        while (true)
        {
            FakeTimer? next;
            lock (_sync)
            {
                next = _timers.Where(t => t.Due is { } due && due <= target).OrderBy(t => t.Due).FirstOrDefault();
                if (next is null)
                {
                    _now = target;
                    return;
                }

                _now = next.Due!.Value;
                next.Due = next.Period > TimeSpan.Zero ? _now + next.Period : null;
            }

            next.Callback(next.State);
        }
    }

    private sealed class FakeTimer(FakeTimeProvider owner, TimerCallback callback, object? state) : ITimer
    {
        public TimerCallback Callback { get; } = callback;

        public object? State { get; } = state;

        public DateTimeOffset? Due { get; set; }

        public TimeSpan Period { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            lock (owner._sync)
            {
                Due = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;
                Period = period == Timeout.InfiniteTimeSpan ? TimeSpan.Zero : period;
            }

            return true;
        }

        public void Dispose()
        {
            lock (owner._sync)
            {
                owner._timers.Remove(this);
            }
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>A persistence service that writes "saved N" atomically, marks the document saved and logs every call.</summary>
internal sealed class FakePersistenceService(ConcurrentQueue<string>? log = null) : IDocumentPersistenceService
{
    private int _saves;

    public ConcurrentQueue<string> Log { get; } = log ?? new();

    public int SaveCount => Volatile.Read(ref _saves);

    /// <summary>Gets or sets a gate the next saves wait on (null = no wait).</summary>
    public TaskCompletionSource? Gate { get; set; }

    public Exception? Failure { get; set; }

    public Task SaveAsync(PreviewDocument document, CancellationToken ct) => SaveDocumentAsync(document, ct);

    public Task SaveAsAsync(PreviewDocument document, string path, CancellationToken ct) => SaveDocumentAsAsync(document, path, ct);

    public Task RevertAsync(PreviewDocument document, CancellationToken ct)
    {
        Log.Enqueue("inner:revert");
        document.UndoStack.Clear();
        document.UndoStack.MarkSaved();
        return Task.CompletedTask;
    }

    public async Task<DocumentSaveResult> SaveDocumentAsync(PreviewDocument document, CancellationToken ct)
    {
        Log.Enqueue("inner:save");
        if (Gate is { } gate)
        {
            await gate.Task.WaitAsync(ct);
        }

        if (Failure is { } failure)
        {
            throw failure;
        }

        var n = Interlocked.Increment(ref _saves);
        if (document.Payload is PdfDocState { StagedRedactions.Count: > 0 } pdf)
        {
            // Like the real service: the redacted file replaces the original and the staged marks are consumed.
            TestDirectory.ReplaceAtomically(document.FilePath!, "redacted " + n);
            pdf.StagedRedactions.Clear();
            document.UndoStack.MarkSaved();
            return new DocumentSaveResult(document.FilePath!, Written: true, new PreviewClone.Core.Abstractions.Pdf.RedactionReport(1, 1, 0, 0, 0, [], Verified: true), Reloaded: true);
        }

        TestDirectory.ReplaceAtomically(document.FilePath!, "saved " + n);
        document.UndoStack.MarkSaved();
        return new DocumentSaveResult(document.FilePath!, Written: true);
    }

    public Task<DocumentSaveResult> SaveDocumentAsAsync(PreviewDocument document, string path, CancellationToken ct)
    {
        Log.Enqueue("inner:saveas");
        File.WriteAllText(path, "saved as");
        document.FilePath = path;
        document.UndoStack.MarkSaved();
        return Task.FromResult(new DocumentSaveResult(path, Written: true));
    }
}

/// <summary>A tracker that only logs its calls.</summary>
internal sealed class RecordingTracker(ConcurrentQueue<string> log) : IVersionTracker
{
    public Task OnDocumentOpenedAsync(PreviewDocument document, CancellationToken ct = default) => Record("opened");

    public Task OnBeforeSaveAsync(PreviewDocument document, string targetPath, string reason = VersionReasons.BeforeSave, CancellationToken ct = default)
        => Record($"before:{reason}:{Path.GetFileName(targetPath)}");

    public Task OnAfterSaveAsync(PreviewDocument document, string path, CancellationToken ct = default) => Record($"after:{Path.GetFileName(path)}");

    public Task OnBeforeRestoreAsync(PreviewDocument document, CancellationToken ct = default) => Record("before-restore");

    public void OnDocumentClosed(PreviewDocument document) => log.Enqueue("closed");

    public IReadOnlyCollection<VersionId> GetProtectedVersions() => [];

    public async Task<int> PurgeHistoryAsync(PreviewDocument document, string path, CancellationToken ct = default)
    {
        await Record($"purge:{Path.GetFileName(path)}");
        return 0;
    }

    public async Task<int> DeleteAllHistoryAsync(CancellationToken ct = default)
    {
        await Record("delete-all");
        return 0;
    }

    private Task Record(string entry)
    {
        log.Enqueue(entry);
        return Task.CompletedTask;
    }
}
