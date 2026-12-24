using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PreviewClone.App.Overlay;
using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.App.ViewModels;

/// <summary>State of the Markup toolbar: the active tool and its stroke/fill/font settings.</summary>
public sealed partial class MarkupViewModel : ObservableObject
{
    private MarkupToolState _toolState = MarkupToolState.Default;

    /// <summary>Initializes a new instance of the <see cref="MarkupViewModel"/> class.</summary>
    public MarkupViewModel()
    {
        SelectToolCommand = new RelayCommand<MarkupTool>(SelectTool);
    }

    /// <summary>Raised when <see cref="ToolState"/> changes (forwarded to the <see cref="IOverlayPresenter"/>).</summary>
    public event EventHandler<MarkupToolState>? ToolStateChanged;

    /// <summary>Gets the command selecting a tool (parameter: <see cref="MarkupTool"/>).</summary>
    public IRelayCommand<MarkupTool> SelectToolCommand { get; }

    /// <summary>Gets the current tool state.</summary>
    public MarkupToolState ToolState
    {
        get => _toolState;
        private set
        {
            if (SetProperty(ref _toolState, value))
            {
                OnPropertyChanged(nameof(ActiveTool));
                ToolStateChanged?.Invoke(this, value);
            }
        }
    }

    /// <summary>Gets the active tool.</summary>
    public MarkupTool ActiveTool => _toolState.Tool;

    /// <summary>Selects <paramref name="tool"/>; selecting the active tool again deselects it.</summary>
    /// <param name="tool">The tool.</param>
    public void SelectTool(MarkupTool tool)
        => ToolState = _toolState with { Tool = _toolState.Tool == tool && tool != MarkupTool.None ? MarkupTool.None : tool };

    /// <summary>Selects the shape tool with <paramref name="shape"/>.</summary>
    /// <param name="shape">The shape.</param>
    public void SelectShape(MarkupShape shape) => ToolState = _toolState with { Tool = MarkupTool.Shape, Shape = shape };

    /// <summary>Sets the stroke colour.</summary>
    /// <param name="color">The colour.</param>
    public void SetStrokeColor(ColorRgba color) => ToolState = _toolState with { StrokeColor = color };

    /// <summary>Sets the fill colour (<see langword="null"/> = no fill).</summary>
    /// <param name="color">The colour.</param>
    public void SetFillColor(ColorRgba? color) => ToolState = _toolState with { FillColor = color };

    /// <summary>Sets the stroke width in points.</summary>
    /// <param name="width">The width.</param>
    public void SetStrokeWidth(double width) => ToolState = _toolState with { StrokeWidth = Math.Clamp(width, 0.5, 48) };

    /// <summary>Sets the text style.</summary>
    /// <param name="family">The font family.</param>
    /// <param name="size">The font size in points.</param>
    /// <param name="color">The text colour.</param>
    public void SetFont(string family, double size, ColorRgba color)
        => ToolState = _toolState with
        {
            FontFamily = string.IsNullOrWhiteSpace(family) ? "Segoe UI" : family,
            FontSize = Math.Clamp(size, 4, 288),
            TextColor = color,
        };

    /// <summary>Sets the text-markup colour and style (Highlight pill and markup).</summary>
    /// <param name="color">The highlight colour.</param>
    /// <param name="style">The style.</param>
    public void SetTextMarkup(ColorRgba color, TextMarkupStyle style)
        => ToolState = _toolState with { HighlightColor = color, TextMarkup = style };

    /// <summary>Sets the author recorded on new annotations.</summary>
    /// <param name="author">The author name.</param>
    public void SetAuthor(string? author) => ToolState = _toolState with { Author = author };
}
