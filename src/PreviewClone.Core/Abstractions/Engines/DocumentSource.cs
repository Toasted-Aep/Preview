using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Abstractions.Engines;

/// <summary>Where a document's content comes from.</summary>
public abstract record DocumentSource
{
    /// <summary>Gets a display name for the content (file name or name hint).</summary>
    public abstract string DisplayName { get; }

    /// <summary>Gets the extension of <see cref="DisplayName"/> (lower-case, with a leading dot), or empty.</summary>
    public string Extension => Path.GetExtension(DisplayName).ToLowerInvariant();
}

/// <summary>A file on disk.</summary>
/// <param name="Path">The full file path.</param>
public sealed record FileDocumentSource(string Path) : DocumentSource
{
    /// <summary>Gets the full file path.</summary>
    public string Path { get; init; } = string.IsNullOrWhiteSpace(Path) ? throw new ArgumentException("The path must not be empty.", nameof(Path)) : Path;

    /// <inheritdoc />
    public override string DisplayName => System.IO.Path.GetFileName(Path);
}

/// <summary>A stream (owned by the caller; the engine reads it during <c>OpenAsync</c> and may copy it).</summary>
/// <param name="Stream">The readable content stream.</param>
/// <param name="NameHint">A file name hint used for format detection and display (e.g. <c>Pasted.png</c>).</param>
public sealed record StreamDocumentSource(Stream Stream, string NameHint) : DocumentSource
{
    /// <summary>Gets the readable content stream.</summary>
    public Stream Stream { get; init; } = Stream ?? throw new ArgumentNullException(nameof(Stream));

    /// <inheritdoc />
    public override string DisplayName => NameHint;
}

/// <summary>An in-memory bitmap (New from Clipboard, screenshots).</summary>
/// <param name="Bitmap">The pixels.</param>
/// <param name="NameHint">The display name of the new document.</param>
public sealed record BitmapDocumentSource(ImageFrameBuffer Bitmap, string NameHint) : DocumentSource
{
    /// <summary>Gets the pixels.</summary>
    public ImageFrameBuffer Bitmap { get; init; } = Bitmap ?? throw new ArgumentNullException(nameof(Bitmap));

    /// <inheritdoc />
    public override string DisplayName => NameHint;
}
