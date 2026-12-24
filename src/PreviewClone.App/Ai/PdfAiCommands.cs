using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Documents;

namespace PreviewClone.App.Ai;

/// <summary>
/// Remove Background on a PDF image object (M3-DESIGN §4): replaces the object's pixels with the cut-out and writes the alpha
/// as an <c>/SMask</c> through <see cref="IPdfImageObjectEditor"/>; one undoable structural edit (undo restores the snapshot,
/// redo replaces again).
/// </summary>
internal sealed class PdfImageReplaceCommand : DocumentCommand
{
    private readonly IPdfImageObjectEditor _editor;
    private readonly IPdfDocumentHandle _handle;
    private readonly PdfImageObjectRef _image;
    private readonly ImageFrameBuffer _pixels;
    private readonly Action _changed;
    private PdfImageObjectSnapshot? _snapshot;

    /// <summary>Initializes a new instance of the <see cref="PdfImageReplaceCommand"/> class.</summary>
    /// <param name="editor">The image-object editor.</param>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="image">The image object.</param>
    /// <param name="pixels">The replacement pixels with alpha.</param>
    /// <param name="changed">Called after every change (re-render, text-layer invalidation).</param>
    public PdfImageReplaceCommand(IPdfImageObjectEditor editor, IPdfDocumentHandle handle, PdfImageObjectRef image, ImageFrameBuffer pixels, Action changed)
        : base("Remove Background", CommandCategory.Structural)
    {
        _editor = editor ?? throw new ArgumentNullException(nameof(editor));
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _image = image;
        _pixels = pixels ?? throw new ArgumentNullException(nameof(pixels));
        _changed = changed ?? throw new ArgumentNullException(nameof(changed));
    }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        _snapshot = await _editor.ReplaceImageAsync(_handle, _image, _pixels, ct).ConfigureAwait(true);
        _changed();
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
    {
        if (_snapshot is { } snapshot)
        {
            await _editor.RestoreImageAsync(_handle, snapshot, ct).ConfigureAwait(true);
            _snapshot = null;
            _changed();
        }
    }
}

/// <summary>
/// Sets the alt text of a tagged PDF's figure (M3-DESIGN §5: <c>/Alt</c> on the <c>Figure</c> structure element owning the
/// image's MCID) through <see cref="IPdfAltTextService"/>; undo writes the previous text back.
/// </summary>
internal sealed class PdfAltTextCommand : DocumentCommand
{
    private readonly IPdfAltTextService _service;
    private readonly IPdfDocumentHandle _handle;
    private readonly PdfImageObjectRef _image;
    private readonly string? _previous;
    private readonly string? _value;

    /// <summary>Initializes a new instance of the <see cref="PdfAltTextCommand"/> class.</summary>
    /// <param name="service">The alt-text service.</param>
    /// <param name="handle">The PDF handle.</param>
    /// <param name="image">The image object.</param>
    /// <param name="previous">The current alt text.</param>
    /// <param name="value">The new alt text (<see langword="null"/> removes it).</param>
    public PdfAltTextCommand(IPdfAltTextService service, IPdfDocumentHandle handle, PdfImageObjectRef image, string? previous, string? value)
        : base("Alt Text", CommandCategory.Metadata)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _handle = handle ?? throw new ArgumentNullException(nameof(handle));
        _image = image;
        _previous = previous;
        _value = value;
    }

    /// <summary>Gets the outcome of the last write.</summary>
    public PdfAltTextResult Result { get; private set; }

    /// <inheritdoc />
    public override async ValueTask ExecuteAsync(CancellationToken ct)
    {
        Result = await _service.SetFigureAltTextAsync(_handle, _image, _value, ct).ConfigureAwait(true);
        if (Result != PdfAltTextResult.Written)
        {
            throw new InvalidOperationException(Result == PdfAltTextResult.NotTagged
                ? "Alt text needs a tagged PDF; this document has no structure tree."
                : "This image is not marked as a figure in the document structure, so it can’t carry alt text.");
        }
    }

    /// <inheritdoc />
    public override async ValueTask UndoAsync(CancellationToken ct)
        => await _service.SetFigureAltTextAsync(_handle, _image, _previous, ct).ConfigureAwait(true);
}
