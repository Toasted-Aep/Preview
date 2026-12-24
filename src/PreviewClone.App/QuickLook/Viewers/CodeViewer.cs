using Microsoft.UI.Xaml;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Text, source code and data.</summary>
internal sealed class CodeViewer : QuickLookViewer
{
    private readonly CodeView _view;
    private readonly TextFile _file;

    /// <summary>Initializes a new instance of the <see cref="CodeViewer"/> class.</summary>
    /// <param name="file">The text.</param>
    /// <param name="name">The name of the file: it says the language.</param>
    public CodeViewer(TextFile file, string name)
    {
        _file = file;
        _view = new CodeView(LinesOf(file), CodeHighlighter.For(name));
    }

    /// <summary>Returns the lines as they are shown: very long ones divided, and with a note when the file goes on.</summary>
    /// <param name="file">The text.</param>
    /// <returns>The lines.</returns>
    public static IReadOnlyList<string> LinesOf(TextFile file)
    {
        var lines = file.WithShortLines().Lines;
        return file.IsCut ? [.. lines, "…", "This file is longer than the preview."] : lines;
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _view;

    /// <inheritdoc />
    public override SizeD NaturalSize => _view.NaturalSize;

    /// <inheritdoc />
    public override string Detail => $"Text {_file.Lines.Count} lines {_view.RowCount} rows {_file.Encoding}";

    /// <inheritdoc />
    public override void ZoomIn() => _view.Zoom(1.15);

    /// <inheritdoc />
    public override void ZoomOut() => _view.Zoom(1 / 1.15);

    /// <inheritdoc />
    public override void ZoomToFit() => _view.Zoom(0);

    /// <inheritdoc />
    public override bool Copy() => _view.CopySelection();

    /// <summary>Selects everything and returns it, for automated checks.</summary>
    /// <returns>The text.</returns>
    public string SelectAllText()
    {
        _view.SelectAll();
        return _view.GetSelectedText();
    }

    /// <inheritdoc />
    protected override void Dispose(bool disposing) => _view.Dispose();
}
