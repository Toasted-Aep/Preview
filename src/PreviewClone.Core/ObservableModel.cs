using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace PreviewClone.Core;

/// <summary>
/// Minimal <see cref="INotifyPropertyChanged"/> base class for Core models (session, documents, view state).
/// Core references no MVVM toolkit; the App binds to these models directly or wraps them in view models.
/// </summary>
/// <remarks>
/// Change notifications are raised synchronously on the thread that performed the mutation. Mutations of
/// UI-bound models must therefore happen on the UI thread (engines hand results back to the App, which applies them).
/// </remarks>
public abstract class ObservableModel : INotifyPropertyChanged
{
    /// <inheritdoc />
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Raises <see cref="PropertyChanged"/> for <paramref name="propertyName"/>.</summary>
    /// <param name="propertyName">The changed property; an empty string or <see langword="null"/> means "all properties".</param>
    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => OnPropertyChanged(new PropertyChangedEventArgs(propertyName));

    /// <summary>Raises <see cref="PropertyChanged"/> with prepared event arguments.</summary>
    /// <param name="e">The event arguments.</param>
    protected virtual void OnPropertyChanged(PropertyChangedEventArgs e)
        => PropertyChanged?.Invoke(this, e);

    /// <summary>
    /// Assigns <paramref name="value"/> to <paramref name="field"/> and raises <see cref="PropertyChanged"/> when the
    /// value actually changed (compared with <see cref="EqualityComparer{T}.Default"/>).
    /// </summary>
    /// <typeparam name="T">The property type.</typeparam>
    /// <param name="field">The backing field.</param>
    /// <param name="value">The new value.</param>
    /// <param name="propertyName">The property name (supplied by the compiler).</param>
    /// <returns><see langword="true"/> when the value changed.</returns>
    protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    /// <summary>
    /// Assigns <paramref name="value"/> to <paramref name="field"/>, raises <see cref="PropertyChanged"/> and then invokes
    /// <paramref name="onChanged"/> when the value actually changed.
    /// </summary>
    /// <typeparam name="T">The property type.</typeparam>
    /// <param name="field">The backing field.</param>
    /// <param name="value">The new value.</param>
    /// <param name="onChanged">Callback invoked after the notification, receiving the previous value.</param>
    /// <param name="propertyName">The property name (supplied by the compiler).</param>
    /// <returns><see langword="true"/> when the value changed.</returns>
    protected bool SetProperty<T>(ref T field, T value, Action<T> onChanged, [CallerMemberName] string? propertyName = null)
    {
        ArgumentNullException.ThrowIfNull(onChanged);
        var previous = field;
        if (!SetProperty(ref field, value, propertyName))
        {
            return false;
        }

        onChanged(previous);
        return true;
    }
}
