using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Tests.M3;

public sealed class PreferencesM3Tests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "PreviewClone.Core.Tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_directory))
            {
                Directory.Delete(_directory, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup of the per-test temp folder.
        }
    }

    [Fact]
    public void Defaults_MatchTheDesign()
    {
        var d = PreviewPreferences.Default;

        Assert.Equal(AiDownloadConsent.Unknown, d.AiDownloadConsent);
        Assert.True(d.LiveTextEnabled);
        Assert.Null(d.SignatureSyncFolder);
        Assert.Null(d.PreferredOcrLanguage);
        Assert.False(d.IsAutoSaveDefault);
    }

    [Fact]
    public async Task M3Fields_RoundTripThroughTheJsonStore()
    {
        var path = Path.Combine(_directory, "preferences.json");
        var saved = PreviewPreferences.Default with
        {
            DefaultSaveBehavior = PersistenceMode.AutoSaveWithLocalSnapshots,
            AiDownloadConsent = AiDownloadConsent.Granted,
            SignatureSyncFolder = @"C:\Sync\Signatures",
            LiveTextEnabled = false,
            PreferredOcrLanguage = "de-DE",
        };
        await new JsonPreferencesStore(path).SaveAsync(saved, TestSupport.Ct);

        var store = new JsonPreferencesStore(path);
        await store.LoadAsync(TestSupport.Ct);

        Assert.Equal(saved, store.Current);
        Assert.True(store.Current.IsAutoSaveDefault);
    }

    [Fact]
    public void Sanitize_CoercesInvalidM3Values()
    {
        var sanitized = (PreviewPreferences.Default with
        {
            DefaultSaveBehavior = PersistenceMode.ReadOnly,
            AiDownloadConsent = (AiDownloadConsent)42,
            SignatureSyncFolder = "   ",
            PreferredOcrLanguage = " fr-FR ",
        }).Sanitize();

        Assert.Equal(PersistenceMode.ExplicitSave, sanitized.DefaultSaveBehavior);
        Assert.Equal(AiDownloadConsent.Unknown, sanitized.AiDownloadConsent);
        Assert.Null(sanitized.SignatureSyncFolder);
        Assert.Equal("fr-FR", sanitized.PreferredOcrLanguage);
    }
}
