using PreviewClone.Core.Abstractions.Preferences;

namespace PreviewClone.Vision.Tests.TestSupport;

/// <summary>An in-memory preferences store.</summary>
internal sealed class FakePreferencesStore(PreviewPreferences? initial = null) : IPreferencesStore
{
    public PreviewPreferences Current { get; private set; } = initial ?? PreviewPreferences.Default;

    public int SaveCount { get; private set; }

    public event EventHandler<PreviewPreferences>? Changed;

    public Task LoadAsync() => Task.CompletedTask;

    public Task SaveAsync(PreviewPreferences preferences)
    {
        Current = preferences;
        SaveCount++;
        Changed?.Invoke(this, preferences);
        return Task.CompletedTask;
    }
}
