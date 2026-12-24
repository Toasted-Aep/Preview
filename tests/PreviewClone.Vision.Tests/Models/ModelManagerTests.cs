using System.Security.Cryptography;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Vision.Models;
using PreviewClone.Vision.Tests.TestSupport;

namespace PreviewClone.Vision.Tests.Models;

/// <summary>Model catalog and download manager against an in-process HTTP listener on localhost.</summary>
public sealed class ModelManagerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "PreviewCloneVisionTests", Guid.NewGuid().ToString("N"));
    private readonly byte[] _content = CreateContent(300_000);

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public void EmbeddedCatalog_IsValidAndOnlyPermissivelyLicensed()
    {
        var catalog = ModelCatalog.LoadEmbedded();

        Assert.Empty(catalog.Rejected);
        Assert.NotEmpty(catalog.Entries);
        Assert.All(catalog.Entries, e =>
        {
            Assert.True(ModelDescriptor.IsPermissiveLicence(e.Descriptor.Licence));
            Assert.Equal(Uri.UriSchemeHttps, e.Descriptor.Uri.Scheme);
            Assert.DoesNotContain("rmbg", e.Descriptor.Id, StringComparison.OrdinalIgnoreCase);
        });
        Assert.NotNull(catalog.FirstWithRole(ModelRole.Cutout));
        Assert.NotNull(catalog.FirstWithRole(ModelRole.SamEncoder));
        Assert.NotNull(catalog.FirstWithRole(ModelRole.SamDecoder));
    }

    [Fact]
    public void Catalog_RejectsNonPermissiveAndMalformedEntries()
    {
        var json = $$"""
            { "models": [
              {{Entry("good", new Uri("https://example.com/good.onnx"), "MIT", Sha(_content), _content.Length)}},
              {{Entry("rmbg-1.4", new Uri("https://example.com/rmbg.onnx"), "CC-BY-NC-4.0", Sha(_content), _content.Length)}},
              {{Entry("plain-http", new Uri("http://example.com/x.onnx"), "MIT", Sha(_content), _content.Length)}},
              {{Entry("bad-hash", new Uri("https://example.com/y.onnx"), "MIT", "abc", _content.Length)}}
            ] }
            """;

        var catalog = ModelCatalog.Parse(json);

        Assert.Equal(["good"], catalog.Entries.Select(e => e.Descriptor.Id));
        Assert.Equal(3, catalog.Rejected.Count);
        Assert.Throws<InvalidDataException>(() => ModelCatalog.Parse("{ \"nope\": 1 }"));
    }

    [Fact]
    public async Task Download_VerifiesMovesAndReportsProgressAndStates()
    {
        using var server = new LocalModelServer(_content);
        using var manager = CreateManager(server.ModelUri, Sha(_content), AiDownloadConsent.Granted);
        var states = new List<ModelInstallState>();
        manager.StateChanged += (_, e) => states.Add(e.State);
        var progress = new SynchronousProgress();

        Assert.Equal(ModelInstallState.NotInstalled, manager.GetState("test-model"));
        await manager.DownloadAsync("test-model", progress, TestContext.Current.CancellationToken);

        Assert.Equal(ModelInstallState.Installed, manager.GetState("test-model"));
        Assert.Equal(_content, await File.ReadAllBytesAsync(manager.ModelPath("test-model"), TestContext.Current.CancellationToken));
        Assert.False(File.Exists(manager.ModelPath("test-model") + ".partial"));
        Assert.Equal([ModelInstallState.Downloading, ModelInstallState.Installed], states);
        Assert.Equal(1.0, progress.Values[^1]);
        Assert.True(progress.Values.SequenceEqual(progress.Values.Order()), "progress must be monotonic");
    }

    [Fact]
    public async Task Download_InterruptedResponse_ResumesWithARangeRequest()
    {
        using var server = new LocalModelServer(_content) { AbortFirstResponseAfter = 120_000 };
        using var manager = CreateManager(server.ModelUri, Sha(_content), AiDownloadConsent.Granted);

        await manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken);

        Assert.Equal(ModelInstallState.Installed, manager.GetState("test-model"));
        var ranges = server.RangeHeaders.ToArray();
        Assert.Null(ranges[0]);
        Assert.Contains(ranges.Skip(1), r => r is not null && r.StartsWith("bytes=", StringComparison.Ordinal) && r != "bytes=0-");
    }

    [Fact]
    public async Task Download_BadHash_IsRejectedAndNothingIsInstalled()
    {
        using var server = new LocalModelServer(_content);
        using var manager = CreateManager(server.ModelUri, new string('0', 64), AiDownloadConsent.Granted);

        await Assert.ThrowsAsync<InvalidDataException>(() => manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken));

        Assert.Equal(ModelInstallState.NotInstalled, manager.GetState("test-model"));
        Assert.False(File.Exists(manager.ModelPath("test-model")));
        Assert.False(File.Exists(manager.ModelPath("test-model") + ".partial"));
        Assert.Contains("SHA-256", manager.GetLastError("test-model"));
    }

    [Fact]
    public async Task Download_Cancelled_KeepsThePartialFileAndTheNextDownloadResumes()
    {
        using var server = new LocalModelServer(_content) { ChunkDelay = TimeSpan.FromMilliseconds(15) };
        using var manager = CreateManager(server.ModelUri, Sha(_content), AiDownloadConsent.Granted);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var partial = manager.ModelPath("test-model") + ".partial";
        var progress = new SynchronousProgress(v =>
        {
            if (v > 0.2)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.DownloadAsync("test-model", progress, cts.Token));
        Assert.True(File.Exists(partial) && new FileInfo(partial).Length > 0, "the partial file is kept");
        Assert.Equal(ModelInstallState.NotInstalled, manager.GetState("test-model"));

        server.ChunkDelay = TimeSpan.Zero;
        await manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken);

        Assert.Equal(ModelInstallState.Installed, manager.GetState("test-model"));
        Assert.Contains(server.RangeHeaders, r => r is not null && r != "bytes=0-");
    }

    [Fact]
    public async Task Download_Offline_FailsWithANetworkReasonAndNeverCrashes()
    {
        var deadUri = new Uri($"http://localhost:{LocalModelServer.FreePort()}/models/test-model.onnx");
        using var manager = CreateManager(deadUri, Sha(_content), AiDownloadConsent.Granted);

        await Assert.ThrowsAsync<HttpRequestException>(() => manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken));

        Assert.Equal(ModelInstallState.NotInstalled, manager.GetState("test-model"));
        Assert.Contains("network", manager.GetLastError("test-model"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Consent_IsRequiredAndPersistedThroughThePreferencesStore()
    {
        using var server = new LocalModelServer(_content);
        var store = new FakePreferencesStore();
        using var manager = new ModelManager(Catalog(server.ModelUri, Sha(_content)), new VisionOptions { ModelsDirectory = _root }, store);
        var consentEvents = 0;
        manager.ConsentChanged += (_, _) => consentEvents++;

        Assert.Throws<InvalidOperationException>(() => { _ = manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken); });
        await manager.SetConsentAsync(AiDownloadConsent.Declined);
        Assert.Throws<InvalidOperationException>(() => { _ = manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken); });
        await manager.SetConsentAsync(AiDownloadConsent.Granted);
        await manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken);

        Assert.Equal(AiDownloadConsent.Granted, store.Current.AiDownloadConsent);
        Assert.Equal(2, consentEvents);
        Assert.Throws<KeyNotFoundException>(() => manager.GetState("missing"));
    }

    [Fact]
    public async Task CorruptInstall_IsDetectedRecoveredAndDeletable()
    {
        using var server = new LocalModelServer(_content);
        using var manager = CreateManager(server.ModelUri, Sha(_content), AiDownloadConsent.Granted);
        await manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken);
        var path = manager.ModelPath("test-model");

        await File.WriteAllBytesAsync(path, CreateContent(_content.Length, seed: 99), TestContext.Current.CancellationToken);
        Assert.Equal(ModelInstallState.Corrupt, manager.GetState("test-model"));

        await manager.DownloadAsync("test-model", null, TestContext.Current.CancellationToken);
        Assert.Equal(ModelInstallState.Installed, manager.GetState("test-model"));
        Assert.Equal(_content, await File.ReadAllBytesAsync(path, TestContext.Current.CancellationToken));

        manager.Delete("test-model");
        Assert.Equal(ModelInstallState.NotInstalled, manager.GetState("test-model"));
        Assert.False(File.Exists(path));
    }

    private ModelManager CreateManager(Uri uri, string sha, AiDownloadConsent consent)
        => new(Catalog(uri, sha), new VisionOptions { ModelsDirectory = _root }, new FakePreferencesStore(PreviewPreferences.Default with { AiDownloadConsent = consent }));

    private ModelCatalog Catalog(Uri uri, string sha) => ModelCatalog.Parse($"{{ \"models\": [ {Entry("test-model", uri, "Apache-2.0", sha, _content.Length)} ] }}");

    private static string Entry(string id, Uri uri, string licence, string sha, long size) => $$"""
        { "id": "{{id}}", "name": "Test {{id}}", "capability": "ForegroundExtraction", "role": "Cutout", "licence": "{{licence}}",
          "uri": "{{uri}}", "sizeBytes": {{size}}, "sha256": "{{sha}}",
          "input": { "width": 32, "height": 32, "mean": [0.5, 0.5, 0.5], "std": [0.5, 0.5, 0.5] } }
        """;

    private static string Sha(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static byte[] CreateContent(int length, int seed = 1)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        return bytes;
    }

    private sealed class SynchronousProgress(Action<double>? onReport = null) : IProgress<double>
    {
        public List<double> Values { get; } = [];

        public void Report(double value)
        {
            lock (Values)
            {
                Values.Add(value);
            }

            onReport?.Invoke(value);
        }
    }
}
