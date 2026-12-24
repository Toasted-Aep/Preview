namespace PreviewClone.Core.Abstractions.Preferences;

/// <summary>Loads and saves <see cref="PreviewPreferences"/>.</summary>
public interface IPreferencesStore
{
    /// <summary>Gets the current preferences (<see cref="PreviewPreferences.Default"/> until loaded).</summary>
    PreviewPreferences Current { get; }

    /// <summary>Raised after <see cref="Current"/> changed (load or save), with the new value.</summary>
    event EventHandler<PreviewPreferences>? Changed;

    /// <summary>Loads the preferences; a missing or corrupt store yields the defaults.</summary>
    /// <returns>A task that completes when <see cref="Current"/> is updated.</returns>
    Task LoadAsync();

    /// <summary>Persists the preferences and makes them current.</summary>
    /// <param name="preferences">The preferences.</param>
    /// <returns>A task that completes when the preferences are stored.</returns>
    Task SaveAsync(PreviewPreferences preferences);
}
