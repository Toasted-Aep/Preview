using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>Markdown as the author means it, and its source.</summary>
internal sealed class MarkdownQuickLookView : QuickLookViewer
{
    private readonly FlowDocument _document;
    private readonly TextFile _source;
    private readonly Grid _root = new();
    private readonly SectionList _rendered = new() { ContentPadding = new Thickness(32, 14, 32, 32) };
    private readonly GlassCapsule _switch;
    private readonly ToggleButton _show;
    private readonly ToggleButton _raw;
    private CodeView? _code;
    private double _scale = 1;

    private MarkdownQuickLookView(FlowDocument document, TextFile source)
    {
        _document = document;
        _source = source;
        _root.Children.Add(_rendered);
        _root.ActualThemeChanged += (_, _) => UiThread.Guard(Render);
        _show = Tab("Rendered", isChecked: true);
        _raw = Tab("Raw", isChecked: false);
        _switch = QuickLookPeekWindow.Capsule(_show, _raw);
        Render();
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _root;

    /// <inheritdoc />
    public override SizeD NaturalSize => new(860, 680);

    /// <inheritdoc />
    public override IReadOnlyList<FrameworkElement> TitleBarControls => [_switch];

    /// <inheritdoc />
    public override string Detail => $"Markdown {(_raw.IsChecked == true ? "raw" : "rendered")} {_document.Blocks.Count} blocks, {_rendered.Count} sections, {_rendered.RealizedCount} made";

    /// <summary>Opens a file.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer.</returns>
    public static async Task<MarkdownQuickLookView> OpenAsync(string path, CancellationToken ct)
    {
        var source = await TextFileReader.ReadAsync(path, ct, maximumBytes: 8 * 1024 * 1024) ?? throw new InvalidDataException("This is not a text file.");
        var document = await Task.Run(() => MarkdownReader.Read(string.Join('\n', source.Lines), Path.GetDirectoryName(path)), ct);
        return new MarkdownQuickLookView(document, source);
    }

    /// <inheritdoc />
    public override void ZoomIn() => Zoom(1.15);

    /// <inheritdoc />
    public override void ZoomOut() => Zoom(1 / 1.15);

    /// <inheritdoc />
    public override void ZoomToFit() => Zoom(0);

    /// <inheritdoc />
    public override bool Copy() => _raw.IsChecked == true ? _code?.CopySelection() == true : _rendered.CopySelection();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _rendered.Close();
        _code?.Dispose();
    }

    private ToggleButton Tab(string name, bool isChecked)
    {
        var tab = new ToggleButton { Style = (Style)Application.Current.Resources["CapsuleToggleButtonStyle"], Width = double.NaN, IsChecked = isChecked, Content = new TextBlock { Text = name, FontSize = 12.5, Margin = new Thickness(14, 0, 14, 0) } };
        AutomationProperties.SetName(tab, name);
        tab.Click += (_, _) => UiThread.Guard(() => ShowSource(ReferenceEquals(tab, _raw)));
        return tab;
    }

    private void ShowSource(bool isRaw)
    {
        (_show.IsChecked, _raw.IsChecked) = (!isRaw, isRaw);
        if (isRaw && _code is null)
        {
            _code = new CodeView(CodeViewer.LinesOf(_source), CodeHighlighter.Plain);
            _root.Children.Add(_code);
        }

        _rendered.Show(!isRaw);
        if (_code is not null)
        {
            _code.Visibility = Ui.Visible(isRaw);
        }

        OnChanged();
    }

    private void Render() => _rendered.SetSections(new FlowRenderer(isPaper: false, ThemeResources.IsDark(_root), _scale).CreateSections(_source.IsCut ? [.. _document.Blocks, new FlowParagraph([new FlowRun("This file is longer than the preview.") { IsItalic = true }])] : _document.Blocks));

    /// <summary>Makes the text larger by a factor; 0 for the usual size. Both views have a size of their own.</summary>
    private void Zoom(double factor)
    {
        if (_raw.IsChecked == true)
        {
            _code?.Zoom(factor);
            return;
        }

        _scale = factor == 0 ? 1 : Math.Clamp(_scale * factor, 0.6, 3);
        Render();
    }
}
