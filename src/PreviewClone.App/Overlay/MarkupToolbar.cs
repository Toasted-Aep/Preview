using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.App.Helpers;
using PreviewClone.App.Signatures;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.App.Overlay;

/// <summary>
/// The Markup row (VISUAL-SPEC §7): tools, signatures, stroke, fill, line and text pickers, and the tools for pictures. The full
/// window and Quick Look both have one.
/// </summary>
internal sealed class MarkupToolbar
{
    private static readonly ColorRgba[] Palette =
    [
        ColorRgba.Black, new(0x8E, 0x8E, 0x93, 255), ColorRgba.White, ColorRgba.MarkupRed, new(0xFF, 0x95, 0x00, 255), new(0xFF, 0xCC, 0x00, 255), new(0x34, 0xC7, 0x59, 255),
        new(0x00, 0xC7, 0xBE, 255), new(0x00, 0x7A, 0xFF, 255), new(0x58, 0x56, 0xD6, 255), new(0xAF, 0x52, 0xDE, 255), new(0xFF, 0x2D, 0x55, 255), new(0xA2, 0x84, 0x5E, 255), new(0x1D, 0x1D, 0x1F, 255),
    ];

    private readonly ShellViewModel _shell;
    private readonly List<(ToggleButton Button, MarkupTool Tool)> _toolButtons = [];
    private readonly bool _hasPageCommands;
    private Ellipse? _strokeSwatch;
    private Ellipse? _fillSwatch;

    /// <summary>Initializes a new instance of the <see cref="MarkupToolbar"/> class.</summary>
    /// <param name="shell">The documents of the window.</param>
    /// <param name="signatures">The Sign menu.</param>
    /// <param name="hasPageCommands">Whether Crop and Rotate are also there for PDFs. The full window has them elsewhere.</param>
    public MarkupToolbar(ShellViewModel shell, SignatureMenu signatures, bool hasPageCommands = false)
    {
        _shell = shell;
        _hasPageCommands = hasPageCommands;
        Build(signatures);
        Sync(shell.Markup.ToolState);
    }

    /// <summary>Gets the row.</summary>
    public StackPanel Panel { get; } = new() { Orientation = Orientation.Horizontal, Padding = new Thickness(4, 0, 4, 0) };

    private static FontFamily IconFont => (FontFamily)Application.Current.Resources["ShellIconFontFamily"];

    private void Build(SignatureMenu signatures)
    {
        var panel = Panel;

        ToggleButton Tool(MarkupTool tool, string tip, UIElement icon)
        {
            var button = new ToggleButton { Style = (Style)Application.Current.Resources["CapsuleToggleButtonStyle"], Content = icon };
            ToolTipService.SetToolTip(button, tip);
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
            button.Click += (_, _) => _shell.Markup.SelectTool(tool);
            _toolButtons.Add((button, tool));
            panel.Children.Add(button);
            return button;
        }

        Tool(MarkupTool.TextSelection, "Text Selection", PathGlyph("M7,2 L13,2 L13,3.5 L10.75,3.5 L10.75,16.5 L13,16.5 L13,18 L7,18 L7,16.5 L9.25,16.5 L9.25,3.5 L7,3.5 Z"));
        Tool(MarkupTool.RectangularSelection, "Rectangular Selection", PathGlyph("F0 M1,3 L5,3 L5,4.5 L2.5,4.5 L2.5,7 L1,7 Z M7,3 L13,3 L13,4.5 L7,4.5 Z M15,3 L19,3 L19,7 L17.5,7 L17.5,4.5 L15,4.5 Z M1,9 L2.5,9 L2.5,11 L1,11 Z M17.5,9 L19,9 L19,11 L17.5,11 Z M1,13 L2.5,13 L2.5,15.5 L5,15.5 L5,17 L1,17 Z M7,15.5 L13,15.5 L13,17 L7,17 Z M17.5,13 L19,13 L19,17 L15,17 L15,15.5 L17.5,15.5 Z"));
        Tool(MarkupTool.RedactionSelection, "Redaction", PathGlyph("M1,6 L19,6 L19,14 L1,14 Z"));
        Tool(MarkupTool.Sketch, "Sketch", Glyph(""));
        Tool(MarkupTool.Draw, "Draw", Glyph(""));
        var shapes = Tool(MarkupTool.Shape, "Shapes", PathGlyph("F0 M1,1 L9,1 L9,9 L1,9 Z M2.5,2.5 L2.5,7.5 L7.5,7.5 L7.5,2.5 Z M10,14.5 A4.5,4.5 0 1 1 19,14.5 A4.5,4.5 0 1 1 10,14.5 Z M11.5,14.5 A3,3 0 1 1 17.5,14.5 A3,3 0 1 1 11.5,14.5 Z"));
        shapes.Click += (_, _) =>
        {
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
            foreach (var shape in Enum.GetValues<MarkupShape>())
            {
                var s = shape;
                menu.Items.Add(Radio(SplitWords(s.ToString()), "shape", _shell.Markup.ToolState.Shape == s, () => _shell.Markup.SelectShape(s)));
            }

            menu.ShowAt(shapes);
        };
        Tool(MarkupTool.TextBox, "Text Box", Glyph(""));
        Tool(MarkupTool.HighlightMask, "Highlight Mask", Glyph(""));
        Tool(MarkupTool.Loupe, "Loupe", Glyph(""));
        Tool(MarkupTool.StickyNote, "Note", Glyph(""));
        panel.Children.Add(signatures.Button); // M3-DESIGN §7
        var instantAlpha = Tool(MarkupTool.InstantAlpha, "Instant Alpha", Glyph(""));
        instantAlpha.Tag = "image";

        panel.Children.Add(new Border { Width = 1, Height = 18, Margin = new Thickness(6, 0, 6, 0) }.WithBrush("SidebarSeparatorBrush"));

        _strokeSwatch = new Ellipse { Width = 16, Height = 16, StrokeThickness = 2.5, Stroke = new SolidColorBrush(_shell.Markup.ToolState.StrokeColor.ToColor()) };
        var stroke = PickerButton("Stroke Colour", _strokeSwatch);
        stroke.Click += (_, _) => ShowColorFlyout(stroke, allowNone: false, signatures.OnStrokeColorPicked, null);
        panel.Children.Add(stroke);

        var fillSwatch = new Ellipse { Width = 16, Height = 16, StrokeThickness = 1, Fill = null };
        fillSwatch.FollowTheme(() => fillSwatch.Stroke = ThemeResources.Brush(fillSwatch, "SecondaryTextBrush"));
        _fillSwatch = fillSwatch;
        var fill = PickerButton("Fill Colour", _fillSwatch);
        fill.Click += (_, _) => ShowColorFlyout(fill, allowNone: true, c => _shell.Markup.SetFillColor(c), () => _shell.Markup.SetFillColor(null));
        panel.Children.Add(fill);

        var line = PickerButton("Line Style", PathGlyph("M2,4 L18,4 L18,5 L2,5 Z M2,9 L18,9 L18,11 L2,11 Z M2,15 L18,15 L18,18 L2,18 Z"));
        line.Click += (_, _) =>
        {
            var menu = new MenuFlyout { Placement = FlyoutPlacementMode.Bottom };
            foreach (var width in new[] { 0.5, 1, 2, 3, 4, 6, 8, 12 })
            {
                var w = width;
                menu.Items.Add(Radio($"{w:0.#} pt", "stroke", Math.Abs(_shell.Markup.ToolState.StrokeWidth - w) < 0.01, () => _shell.Markup.SetStrokeWidth(w)));
            }

            menu.ShowAt(line);
        };
        panel.Children.Add(line);

        var text = PickerButton("Text Style", new TextBlock { Text = "Aa", FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        text.Click += (_, _) => ShowTextStyleFlyout(text);
        panel.Children.Add(text);

        var adjust = PickerButton("Adjust Size…", Glyph(""));
        adjust.Tag = "image";
        adjust.Click += (_, _) => Run(_shell.AdjustSizeCommand);
        panel.Children.Add(adjust);
        var crop = PickerButton("Crop (Ctrl+K)", Glyph(""));
        crop.Tag = _hasPageCommands ? null : "image";
        crop.Click += (_, _) => Run(_shell.CropCommand);
        panel.Children.Add(crop);
        var rotate = PickerButton("Rotate Left (Ctrl+L)", Glyph(""));
        rotate.Tag = _hasPageCommands ? null : "image";
        rotate.Click += (_, _) => Run(_shell.RotateCommand);
        panel.Children.Add(rotate);

        void ApplyKind()
        {
            foreach (var child in panel.Children.OfType<FrameworkElement>().Where(c => Equals(c.Tag, "image")))
            {
                child.Visibility = _shell.IsImage ? Visibility.Visible : Visibility.Collapsed;
            }
        }

        ApplyKind();
        _shell.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ShellViewModel.IsImage))
            {
                ApplyKind();
            }
        };
        _shell.Markup.ToolStateChanged += (_, state) => Sync(state);
    }

    private void Sync(MarkupToolState state)
    {
        foreach (var (button, tool) in _toolButtons)
        {
            button.IsChecked = state.Tool == tool;
        }

        if (_strokeSwatch is not null)
        {
            _strokeSwatch.Stroke = new SolidColorBrush(state.StrokeColor.ToColor());
        }

        if (_fillSwatch is not null)
        {
            _fillSwatch.Fill = state.FillColor is { } fill ? new SolidColorBrush(fill.ToColor()) : null;
        }
    }

    private void ShowColorFlyout(FrameworkElement target, bool allowNone, Action<ColorRgba> pick, Action? none)
    {
        var flyout = new Flyout { Placement = FlyoutPlacementMode.Bottom };
        var root = new StackPanel { Spacing = 8 };
        var grid = new Grid { RowSpacing = 6, ColumnSpacing = 6 };
        for (var i = 0; i < 7; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        grid.RowDefinitions.Add(new RowDefinition());
        grid.RowDefinitions.Add(new RowDefinition());
        for (var i = 0; i < Palette.Length; i++)
        {
            var color = Palette[i];
            var swatch = new Button
            {
                Width = 24,
                Height = 24,
                Padding = new Thickness(0),
                CornerRadius = new CornerRadius(12),
                Background = new SolidColorBrush(color.ToColor()),
                BorderThickness = new Thickness(1),
                BorderBrush = ThemeResources.Brush(target, "CapsuleSolidStrokeBrush"),
            };
            ToolTipService.SetToolTip(swatch, color.ToHex());
            swatch.Click += (_, _) =>
            {
                pick(color);
                flyout.Hide();
            };
            Grid.SetRow(swatch, i / 7);
            Grid.SetColumn(swatch, i % 7);
            grid.Children.Add(swatch);
        }

        root.Children.Add(grid);
        if (allowNone && none is not null)
        {
            var noFill = new Button { Content = "No Fill", HorizontalAlignment = HorizontalAlignment.Stretch };
            noFill.Click += (_, _) =>
            {
                none();
                flyout.Hide();
            };
            root.Children.Add(noFill);
        }

        var picker = new ColorPicker { IsAlphaEnabled = true, IsMoreButtonVisible = false, Visibility = Visibility.Collapsed, ColorSpectrumShape = ColorSpectrumShape.Ring };
        var more = new HyperlinkButton { Content = "More Colours…" };
        more.Click += (_, _) => picker.Visibility = Visibility.Visible;
        picker.ColorChanged += (_, args) => pick(args.NewColor.ToColorRgba());
        root.Children.Add(more);
        root.Children.Add(picker);
        flyout.Content = root;
        flyout.ShowAt(target);
    }

    private void ShowTextStyleFlyout(FrameworkElement target)
    {
        var state = _shell.Markup.ToolState;
        var fonts = new ComboBox { Header = "Font", Width = 220, ItemsSource = new[] { "Segoe UI", "Segoe UI Variable Text", "Arial", "Calibri", "Cambria", "Consolas", "Georgia", "Times New Roman", "Verdana" } };
        fonts.SelectedItem = state.FontFamily;
        if (fonts.SelectedIndex < 0)
        {
            fonts.SelectedIndex = 0;
        }

        var size = new NumberBox { Header = "Size", Value = state.FontSize, Minimum = 4, Maximum = 288, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline, Width = 220 };
        var color = state.TextColor;
        var swatches = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var c in Palette.Take(7))
        {
            var captured = c;
            var swatch = new Button { Width = 22, Height = 22, Padding = new Thickness(0), CornerRadius = new CornerRadius(11), Background = new SolidColorBrush(c.ToColor()) };
            swatch.Click += (_, _) =>
            {
                color = captured;
                Apply();
            };
            swatches.Children.Add(swatch);
        }

        void Apply() => _shell.Markup.SetFont(fonts.SelectedItem as string ?? "Segoe UI", double.IsFinite(size.Value) ? size.Value : 14, color);
        fonts.SelectionChanged += (_, _) => Apply();
        size.ValueChanged += (_, _) => Apply();
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(fonts);
        panel.Children.Add(size);
        panel.Children.Add(swatches);
        new Flyout { Content = panel, Placement = FlyoutPlacementMode.Bottom }.ShowAt(target);
    }

    private static Button PickerButton(string tip, UIElement content)
    {
        var button = new Button { Style = (Style)Application.Current.Resources["CapsuleButtonStyle"], Content = content };
        ToolTipService.SetToolTip(button, tip);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
        return button;
    }

    private static RadioMenuFlyoutItem Radio(string text, string group, bool isChecked, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = isChecked, IsEnabled = enabled };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }

        item.Click += (_, _) => action();
        return item;
    }

    private static void Run(System.Windows.Input.ICommand command)
    {
        if (command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private static FontIcon Glyph(string glyph) => new() { Glyph = glyph, FontSize = 16, FontFamily = IconFont };

    private static Viewbox PathGlyph(string data)
        => new()
        {
            Width = 17,
            Height = 17,
            Child = new PathIcon { Width = 20, Height = 20, Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data) },
        };

    private static string SplitWords(string pascal)
        => string.Concat(pascal.Select((c, i) => i > 0 && char.IsUpper(c) ? " " + c : c.ToString()));
}
