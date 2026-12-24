using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;

namespace PreviewClone.Vision.Models;

/// <summary>
/// Downloads, verifies and deletes catalog models (M3-DESIGN §2). Downloads need <see cref="AiDownloadConsent.Granted"/>
/// (stored in the preferences store, asked once by the App), resume with HTTP range requests into
/// <c>&lt;model&gt;.partial</c>, are verified with SHA-256 and moved atomically to <see cref="ModelPath"/>; a verification
/// marker next to the file makes later state checks cheap. An installed file whose size or marker no longer matches reports
/// <see cref="ModelInstallState.Corrupt"/>, and the next download re-verifies or replaces it. Network errors never crash:
/// they surface as exceptions from <see cref="DownloadAsync"/> and through <see cref="GetLastError"/>.
/// </summary>
public sealed class ModelManager : IModelManager, IDisposable
{
    private const string PartialSuffix = ".partial";
    private const string MarkerSuffix = ".verified";
    private const int MaxAttempts = 4;

    private readonly ModelCatalog _catalog;
    private readonly VisionOptions _options;
    private readonly IPreferencesStore? _preferences;
    private readonly ILogger _logger;
    private readonly HttpClient _http;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Task> _downloads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _lastErrors = new(StringComparer.OrdinalIgnoreCase);
    private AiDownloadConsent _consent;
    private bool _disposed;

    /// <summary>Creates a model manager.</summary>
    /// <param name="catalog">The catalog.</param>
    /// <param name="options">The Vision options (model directory, HTTP handler).</param>
    /// <param name="preferences">The preferences store holding the consent (optional; without it consent is kept in memory).</param>
    /// <param name="logger">The logger.</param>
    public ModelManager(ModelCatalog catalog, VisionOptions options, IPreferencesStore? preferences = null, ILogger<ModelManager>? logger = null)
    {
        _catalog = catalog ?? throw new ArgumentNullException(nameof(catalog));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _preferences = preferences;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        var handler = options.HttpMessageHandlerFactory?.Invoke() ?? new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(15),
            AutomaticDecompression = DecompressionMethods.None,
        };
        _http = new HttpClient(handler, disposeHandler: true) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("PreviewClone-ModelManager/1.0");
        _consent = preferences?.Current.AiDownloadConsent ?? AiDownloadConsent.Unknown;
        if (_preferences is not null)
        {
            _preferences.Changed += OnPreferencesChanged;
        }
    }

    /// <inheritdoc />
    public event EventHandler<ModelStateChangedEventArgs>? StateChanged;

    /// <summary>Raised when the download consent changes.</summary>
    public event EventHandler? ConsentChanged;

    /// <summary>Gets the catalog.</summary>
    public ModelCatalog Catalog => _catalog;

    /// <summary>Gets the current download consent.</summary>
    public AiDownloadConsent Consent => _preferences?.Current.AiDownloadConsent ?? _consent;

    /// <summary>Records the user's answer to the one-time consent sheet (persisted through the preferences store).</summary>
    /// <param name="consent">The answer.</param>
    /// <returns>A task that completes when the answer is stored.</returns>
    public async Task SetConsentAsync(AiDownloadConsent consent)
    {
        if (!Enum.IsDefined(consent))
        {
            throw new ArgumentOutOfRangeException(nameof(consent), consent, "Unknown consent value.");
        }

        var changed = Consent != consent;
        _consent = consent;
        if (_preferences is not null)
        {
            await _preferences.SaveAsync(_preferences.Current with { AiDownloadConsent = consent }).ConfigureAwait(false);
        }

        if (changed)
        {
            ConsentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<ModelDescriptor> GetModels() => _catalog.Entries.Select(e => e.Descriptor).ToArray();

    /// <inheritdoc />
    public ModelInstallState GetState(string modelId)
    {
        var model = Require(modelId);
        lock (_gate)
        {
            if (_downloads.ContainsKey(model.Id))
            {
                return ModelInstallState.Downloading;
            }
        }

        return GetFileState(model);
    }

    /// <summary>Returns a user-facing description of the last failed download of a model, or <see langword="null"/>.</summary>
    /// <param name="modelId">The model id.</param>
    /// <returns>The message.</returns>
    public string? GetLastError(string modelId)
    {
        lock (_gate)
        {
            return _lastErrors.GetValueOrDefault(modelId);
        }
    }

    /// <inheritdoc />
    public string ModelPath(string modelId)
    {
        var model = Require(modelId);
        var name = Path.GetFileName(Uri.UnescapeDataString(model.Uri.AbsolutePath));
        if (string.IsNullOrEmpty(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !name.EndsWith(".onnx", StringComparison.OrdinalIgnoreCase))
        {
            name = "model.onnx";
        }

        return Path.Combine(_options.ModelsDirectory, model.Id, name);
    }

    /// <inheritdoc />
    public Task DownloadAsync(string modelId, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var model = Require(modelId);
        if (Consent != AiDownloadConsent.Granted)
        {
            throw new InvalidOperationException("Model downloads need the user's consent (AiDownloadConsent.Granted).");
        }

        Task task;
        lock (_gate)
        {
            if (!_downloads.TryGetValue(model.Id, out task!))
            {
                task = RunDownloadAsync(model, progress, ct);
                _downloads[model.Id] = task;
                _lastErrors.Remove(model.Id);
            }
            else
            {
                return task.WaitAsync(ct);
            }
        }

        return task;
    }

    /// <inheritdoc />
    public void Delete(string modelId)
    {
        var model = Require(modelId);
        lock (_gate)
        {
            if (_downloads.ContainsKey(model.Id))
            {
                throw new InvalidOperationException($"Model '{model.Id}' is downloading; cancel the download first.");
            }

            _lastErrors.Remove(model.Id);
        }

        var path = ModelPath(model.Id);
        foreach (var file in new[] { path, path + PartialSuffix, path + MarkerSuffix })
        {
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }

        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory) && !Directory.EnumerateFileSystemEntries(directory).Any())
        {
            Directory.Delete(directory);
        }

        Raise(model.Id, ModelInstallState.NotInstalled);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_preferences is not null)
        {
            _preferences.Changed -= OnPreferencesChanged;
        }

        _http.Dispose();
    }

    private ModelDescriptor Require(string modelId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(modelId);
        return _catalog.Find(modelId)?.Descriptor ?? throw new KeyNotFoundException($"Model '{modelId}' is not in the catalog.");
    }

    private ModelInstallState GetFileState(ModelDescriptor model)
    {
        var path = ModelPath(model.Id);
        var file = new FileInfo(path);
        if (!file.Exists)
        {
            return ModelInstallState.NotInstalled;
        }

        return file.Length == model.SizeBytes && MarkerMatches(model, file) ? ModelInstallState.Installed : ModelInstallState.Corrupt;
    }

    private static bool MarkerMatches(ModelDescriptor model, FileInfo file)
    {
        try
        {
            var marker = file.FullName + MarkerSuffix;
            return File.Exists(marker) && File.ReadAllText(marker).Trim() == MarkerText(model, file);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string MarkerText(ModelDescriptor model, FileInfo file)
        => string.Create(CultureInfo.InvariantCulture, $"{model.Sha256} {file.Length} {file.LastWriteTimeUtc.Ticks}");

    private async Task RunDownloadAsync(ModelDescriptor model, IProgress<double>? progress, CancellationToken ct)
    {
        await Task.Yield();
        Raise(model.Id, ModelInstallState.Downloading);
        var path = ModelPath(model.Id);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            if (File.Exists(path))
            {
                // Corrupt-file recovery: an unverified or changed file is re-hashed and kept only when it matches.
                if (new FileInfo(path).Length == model.SizeBytes && await HashMatchesAsync(path, model.Sha256, ct).ConfigureAwait(false))
                {
                    WriteMarker(model, path);
                    progress?.Report(1);
                    Finish(model.Id, ModelInstallState.Installed);
                    return;
                }

                File.Delete(path);
                File.Delete(path + MarkerSuffix);
            }

            var partial = path + PartialSuffix;
            await FetchAsync(model, partial, progress, ct).ConfigureAwait(false);
            if (!await HashMatchesAsync(partial, model.Sha256, ct).ConfigureAwait(false))
            {
                File.Delete(partial);
                throw new InvalidDataException($"The downloaded model '{model.Name}' failed SHA-256 verification and was discarded.");
            }

            File.Move(partial, path, overwrite: true);
            WriteMarker(model, path);
            progress?.Report(1);
            _logger.LogInformation("Model {ModelId} installed at {Path}", model.Id, path);
            Finish(model.Id, ModelInstallState.Installed);
        }
        catch (OperationCanceledException)
        {
            Finish(model.Id, GetFileState(model));
            throw;
        }
        catch (Exception ex)
        {
            var message = Describe(ex);
            _logger.LogWarning(ex, "Model {ModelId} download failed: {Message}", model.Id, message);
            lock (_gate)
            {
                _lastErrors[model.Id] = message;
            }

            Finish(model.Id, GetFileState(model));
            throw;
        }
    }

    private async Task FetchAsync(ModelDescriptor model, string partial, IProgress<double>? progress, CancellationToken ct)
    {
        var lastReported = -1.0;
        for (var attempt = 1; ; attempt++)
        {
            long existing = File.Exists(partial) ? new FileInfo(partial).Length : 0;
            if (existing > model.SizeBytes)
            {
                File.Delete(partial);
                existing = 0;
            }

            if (existing == model.SizeBytes)
            {
                return;
            }

            var startLength = existing;
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, model.Uri);
                if (existing > 0)
                {
                    request.Headers.Range = new RangeHeaderValue(existing, null);
                }

                using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    // The partial file is complete (or the server cannot resume): verification decides.
                    return;
                }

                response.EnsureSuccessStatusCode();
                var append = existing > 0 && response.StatusCode == HttpStatusCode.PartialContent;
                if (!append)
                {
                    existing = 0;
                }

                await using var body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = new FileStream(partial, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);
                var buffer = new byte[81920];
                int read;
                while ((read = await body.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    existing += read;
                    if (existing > model.SizeBytes)
                    {
                        throw new InvalidDataException($"The server sent more data than the catalog size of '{model.Name}'.");
                    }

                    await file.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    var fraction = (double)existing / model.SizeBytes;
                    if (fraction - lastReported >= 0.005)
                    {
                        lastReported = fraction;
                        progress?.Report(Math.Min(fraction, 0.999));
                    }
                }

                await file.FlushAsync(ct).ConfigureAwait(false);
                if (existing == model.SizeBytes)
                {
                    return;
                }

                throw new IOException("The connection closed before the model was complete.");
            }
            catch (InvalidDataException)
            {
                File.Delete(partial);
                throw;
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException && !ct.IsCancellationRequested && attempt < MaxAttempts
                && (File.Exists(partial) ? new FileInfo(partial).Length : 0) > startLength)
            {
                // The attempt made progress before the stream broke: resume with a range request.
                _logger.LogInformation(ex, "Model {ModelId} download interrupted; resuming (attempt {Attempt})", model.Id, attempt + 1);
            }
        }
    }

    private static async Task<bool> HashMatchesAsync(string path, string expectedSha256, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false);
        return string.Equals(Convert.ToHexStringLower(hash), expectedSha256, StringComparison.Ordinal);
    }

    private static void WriteMarker(ModelDescriptor model, string path)
        => File.WriteAllText(path + MarkerSuffix, MarkerText(model, new FileInfo(path)));

    private static string Describe(Exception ex) => ex switch
    {
        InvalidDataException => ex.Message,
        HttpRequestException { StatusCode: { } status } => $"The download server answered {(int)status} ({status}).",
        HttpRequestException => "The model could not be downloaded: no network connection or the server is unreachable.",
        IOException => $"The model could not be written to disk: {ex.Message}",
        UnauthorizedAccessException => "The model folder is not writable.",
        _ => ex.Message,
    };

    private void Finish(string modelId, ModelInstallState state)
    {
        lock (_gate)
        {
            _downloads.Remove(modelId);
        }

        Raise(modelId, state);
    }

    private void Raise(string modelId, ModelInstallState state) => StateChanged?.Invoke(this, new ModelStateChangedEventArgs(modelId, state));

    private void OnPreferencesChanged(object? sender, PreviewPreferences preferences)
    {
        if (preferences.AiDownloadConsent != _consent)
        {
            _consent = preferences.AiDownloadConsent;
            ConsentChanged?.Invoke(this, EventArgs.Empty);
        }
    }
}
