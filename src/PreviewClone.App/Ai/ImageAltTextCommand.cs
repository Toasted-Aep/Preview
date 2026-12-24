using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Ai;

/// <summary>
/// Sets the alt text of an image document (M3-DESIGN §5, Inspector › General › Alt Text). The value lives in
/// <see cref="DocumentMetadata.AltText"/> and is written into the file on the next save (XMP
/// <c>Iptc4xmpCore:AltTextAccessibility</c> through the Metadata writer, see the persistence service); undo restores the
/// previous value. Consecutive edits within two seconds merge into one undo step.
/// </summary>
internal sealed class ImageAltTextCommand : DocumentCommand
{
    private static readonly TimeSpan MergeWindow = TimeSpan.FromSeconds(2);
    private readonly PreviewDocument _document;
    private readonly string? _previous;
    private string? _value;
    private DateTime _executedUtc;

    /// <summary>Initializes a new instance of the <see cref="ImageAltTextCommand"/> class.</summary>
    /// <param name="document">The image document.</param>
    /// <param name="value">The new alt text, or <see langword="null"/> to remove it.</param>
    public ImageAltTextCommand(PreviewDocument document, string? value)
        : base("Alt Text", CommandCategory.Metadata)
    {
        _document = document ?? throw new ArgumentNullException(nameof(document));
        _previous = document.Metadata.AltText;
        _value = Normalize(value);
    }

    /// <summary>Gets the alt text this command sets.</summary>
    public string? Value => _value;

    /// <inheritdoc />
    public override ValueTask ExecuteAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _executedUtc = DateTime.UtcNow;
        Apply(_value);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override ValueTask UndoAsync(CancellationToken ct)
    {
        Apply(_previous);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public override bool TryMergeWith(IDocumentCommand next)
    {
        if (next is not ImageAltTextCommand other || !ReferenceEquals(other._document, _document) || other._executedUtc - _executedUtc > MergeWindow)
        {
            return false;
        }

        _value = other._value;
        _executedUtc = other._executedUtc;
        return true;
    }

    private void Apply(string? value)
    {
        // DocumentMetadata is observed by the Inspector: change it on the UI thread.
        if (Helpers.UiThread.HasAccess)
        {
            _document.Metadata.AltText = value;
        }
        else
        {
            Helpers.UiThread.Post(() => _document.Metadata.AltText = value);
        }
    }

    /// <summary>Trims an alt text; blank text becomes <see langword="null"/>.</summary>
    /// <param name="value">The text.</param>
    /// <returns>The normalized text.</returns>
    public static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
