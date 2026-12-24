using System.Globalization;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;
using Windows.Foundation;
using Windows.UI;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>A font: its name, its letters and one sentence in several sizes, drawn with DirectWrite from the file itself.</summary>
internal sealed class FontSpecimenView : QuickLookViewer
{
    private const double SheetWidth = 820;
    private readonly Specimen _view;
    private readonly IReadOnlyList<FontDescription> _fonts;
    private readonly CanvasFontSet _set;
    private readonly string? _temporary;
    private readonly ComboBox? _picker;

    private FontSpecimenView(IReadOnlyList<FontDescription> fonts, CanvasFontSet set, string file, string? temporary)
    {
        _fonts = fonts;
        _temporary = temporary;
        _set = set;
        _view = new Specimen(file);
        if (fonts.Count > 1 && _set.Fonts.Count == fonts.Count)
        {
            _picker = new ComboBox { ItemsSource = fonts.Select(f => f.FullName).ToArray(), SelectedIndex = 0, MinWidth = 160, VerticalAlignment = VerticalAlignment.Center };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(_picker, "Font");
            _picker.SelectionChanged += (_, _) => UiThread.Guard(() => Show(_picker.SelectedIndex));
        }

        Show(0);
    }

    /// <inheritdoc />
    public override FrameworkElement Element => _view;

    /// <inheritdoc />
    public override SizeD NaturalSize => new(SheetWidth, 700);

    /// <inheritdoc />
    public override IReadOnlyList<FrameworkElement> TitleBarControls => _picker is null ? [] : [_picker];

    /// <inheritdoc />
    public override string Detail => $"Font {_view.Font.FullName} weight {_view.Font.Weight} glyphs {_view.Font.Glyphs} family {_view.Family} faces {_fonts.Count}";

    /// <summary>Opens a font.</summary>
    /// <param name="path">The path.</param>
    /// <param name="folder">A folder for unpacked web fonts.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer.</returns>
    public static async Task<FontSpecimenView> OpenAsync(string path, string folder, CancellationToken ct)
    {
        var data = await FontReader.LoadAsync(path, ct);
        var fonts = await Task.Run(() => FontReader.Describe(data, ct), ct);
        string? temporary = null;
        if (Path.GetExtension(path).StartsWith(".woff", StringComparison.OrdinalIgnoreCase))
        {
            // DirectWrite reads a font from a file, and a web font has to be unpacked for it.
            Directory.CreateDirectory(folder);
            temporary = Path.Combine(folder, $"font-{Guid.NewGuid():N}.otf");
        }

        try
        {
            if (temporary is not null)
            {
                await File.WriteAllBytesAsync(temporary, data, ct);
            }

            // DirectWrite needs 50 ms for some fonts, too long for the thread that shows the window.
            var set = await Task.Run(() => Load(temporary ?? path), CancellationToken.None);
            if (ct.IsCancellationRequested)
            {
                set.Dispose();
                ct.ThrowIfCancellationRequested();
            }

            var viewer = new FontSpecimenView(fonts, set, temporary ?? path, temporary);
            try
            {
                // Laying out the letters is slow too: every size loads the font again.
                await Task.Run(() => viewer._view.Prepare(SheetWidth), CancellationToken.None);
                ct.ThrowIfCancellationRequested();
                return viewer;
            }
            catch
            {
                viewer.Dispose();
                throw;
            }
        }
        catch
        {
            Delete(temporary);
            throw;
        }
    }

    /// <inheritdoc />
    public override void ZoomIn() => _view.Zoom(1.15);

    /// <inheritdoc />
    public override void ZoomOut() => _view.Zoom(1 / 1.15);

    /// <inheritdoc />
    public override void ZoomToFit() => _view.Zoom(0);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        _view.Dispose();
        _view.End();
        _set.Dispose();
        Delete(_temporary);
    }

    private static CanvasFontSet Load(string file)
    {
        var set = new CanvasFontSet(new Uri(file));
        if (set.Fonts.Count == 0)
        {
            set.Dispose();
            throw new InvalidDataException("Windows cannot read this font.");
        }

        return set;
    }

    private static void Delete(string? file)
    {
        try
        {
            if (file is not null)
            {
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // DirectWrite can still hold it; a later start of the App deletes it.
        }
    }

    /// <summary>Deletes unpacked web fonts that were still in use, or that a crash left behind.</summary>
    /// <param name="folder">The folder for them.</param>
    public static void Sweep(string folder)
    {
        if (!Directory.Exists(folder))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(folder, "font-*.otf").Where(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow.AddHours(-1)))
        {
            Delete(file);
        }
    }

    private void Show(int index)
    {
        var face = _set.Fonts[Math.Clamp(index, 0, _set.Fonts.Count - 1)];
        var names = face.FamilyNames;
        _view.Show(_fonts[Math.Clamp(index, 0, _fonts.Count - 1)], names.TryGetValue("en-us", out var name) ? name : names.Values.FirstOrDefault() ?? _fonts[0].Family, face);
        OnChanged();
    }

    /// <summary>Draws the sheet.</summary>
    private sealed partial class Specimen(string file) : ScrolledCanvas("Font")
    {
        private const float Edge = 36;
        private const string Pangram = "The quick brown fox jumps over the lazy dog.";
        private static readonly float[] s_sizes = [11, 13, 16, 20, 26, 34, 46, 62];
        private readonly Dictionary<(string Text, float Size, float Room, bool IsOwn), CanvasTextLayout> _layouts = [];
        private CanvasTextFormat? _own;
        private CanvasFontFace? _face;
        private double _zoom = 1;
        private double _width;

        public FontDescription Font { get; private set; } = new(string.Empty, string.Empty, string.Empty, 400, false, 0, string.Empty, string.Empty, string.Empty);

        public string Family { get; private set; } = string.Empty;

        public override bool HasSelection => false;

        public void Show(FontDescription font, string family, CanvasFontFace face)
        {
            (Font, Family, _face) = (font, family, face);
            End();
            OnViewportChanged();
            Invalidate();
        }

        public void Zoom(double factor)
        {
            _zoom = factor == 0 ? 1 : Math.Clamp(_zoom * factor, 0.5, 3);
            Forget();
            OnViewportChanged();
            Invalidate();
        }

        /// <summary>Lays out the text for a width. This needs no window, so it can run in the background before the sheet is shown.</summary>
        /// <param name="width">The width.</param>
        public void Prepare(double width) => Paint(null, width, 0, default, default, default);

        /// <summary>Gives back the font.</summary>
        public void End()
        {
            Forget();
            _own?.Dispose();
            _own = null;
        }

        private void Forget()
        {
            foreach (var layout in _layouts.Values)
            {
                layout.Dispose();
            }

            _layouts.Clear();
        }

        public override void SelectAll()
        {
        }

        public override string GetSelectedText() => string.Empty;

        protected override void OnViewportChanged()
        {
            if (Viewport.Width > 0 && _face is not null)
            {
                SetExtent(Viewport.Width, Paint(null, Viewport.Width, 0, default, default, default) + Edge);
            }
        }

        protected override void Draw(CanvasDrawingSession session, Rect viewport)
        {
            if (_face is not null)
            {
                var isDark = ActualTheme == ElementTheme.Dark;
                Paint(
                    session,
                    viewport.Width,
                    (float)viewport.Y,
                    isDark ? Color.FromArgb(255, 0xF2, 0xF2, 0xF5) : Color.FromArgb(255, 0x1D, 0x1D, 0x1F),
                    isDark ? Color.FromArgb(255, 0xA1, 0xA1, 0xA8) : Color.FromArgb(255, 0x6E, 0x6E, 0x73),
                    isDark ? Color.FromArgb(255, 0x48, 0x48, 0x4A) : Color.FromArgb(255, 0xD2, 0xD2, 0xD7));
            }
        }

        protected override void BeginSelection(Point point, int clicks, bool extends)
        {
        }

        protected override void ExtendSelection(Point point)
        {
        }

        /// <summary>Draws the sheet, or only measures it.</summary>
        /// <returns>The height.</returns>
        private double Paint(CanvasDrawingSession? session, double available, float offset, Color text, Color muted, Color line)
        {
            if (available != _width)
            {
                Forget();
                _width = available;
            }

            var width = (float)Math.Max(50, available - (2 * Edge));
            var y = 24f;

            // A symbol font cannot write its own name.
            Write(Font.FullName, 40, width, isOwn: Font.HasLatin, text, wraps: true);
            y += 4;
            var details = new List<string> { Font.Style, string.Create(CultureInfo.CurrentCulture, $"Weight {Font.Weight}"), string.Create(CultureInfo.CurrentCulture, $"{Font.Glyphs:N0} glyphs") };
            if (Font.Version.Length > 0)
            {
                details.Add(Font.Version.Split(';')[0]);
            }

            if (Font.Maker.Length > 0)
            {
                details.Add(Font.Maker);
            }

            Write(string.Join("  ·  ", details), 12.5f, width, isOwn: false, muted, wraps: true);
            Rule();
            if (Font.HasLatin)
            {
                Write("ABCDEFGHIJKLMNOPQRSTUVWXYZ", 32, width, isOwn: true, text, wraps: true);
                Write("abcdefghijklmnopqrstuvwxyz", 32, width, isOwn: true, text, wraps: true);
                Write("0123456789", 32, width, isOwn: true, text, wraps: true);
                Write("!?&@#%$€£¥ .,:;…’“”«» ()[]{} +−×÷=<> /\\|_—*", 24, width, isOwn: true, text, wraps: true);
                Rule();
                foreach (var size in s_sizes)
                {
                    var top = y;
                    Write(size.ToString(CultureInfo.CurrentCulture), 10.5f, 30, isOwn: false, muted, wraps: false);
                    var small = y;
                    y = top;
                    Write(Pangram, size, width - 34, isOwn: true, text, wraps: true, left: 34);
                    y = Math.Max(y, small) + 4;
                }
            }
            else
            {
                Write(string.Join(' ', Font.Sample.EnumerateRunes()), 34, width, isOwn: true, text, wraps: true);
            }

            if (Font.Copyright.Length > 0)
            {
                Rule();
                Write(Font.Copyright.Length > 600 ? Font.Copyright[..600] + "…" : Font.Copyright, 11, width, isOwn: false, muted, wraps: true);
            }

            return y;

            void Rule()
            {
                y += 16;
                session?.DrawLine(Edge, y - offset, Edge + width, y - offset, line);
                y += 16;
            }

            void Write(string content, float size, float room, bool isOwn, Color color, bool wraps, float left = 0)
            {
                var layout = _layouts.TryGetValue((content, size, room, isOwn), out var known) ? known
                    : _layouts[(content, size, room, isOwn)] = CreateLayout(content, size, room, isOwn, wraps);
                var height = (float)layout.LayoutBounds.Height;
                if (session is not null && y - offset < Viewport.Height && y + height > offset)
                {
                    session.DrawTextLayout(layout, Edge + left, y - offset, color);
                }

                y += height;
            }

            CanvasTextLayout CreateLayout(string content, float size, float room, bool isOwn, bool wraps)
            {
                if (!isOwn)
                {
                    using var format = new CanvasTextFormat { FontFamily = Fonts.Text, FontSize = (float)(size * _zoom), WordWrapping = wraps ? CanvasWordWrapping.Wrap : CanvasWordWrapping.NoWrap };
                    return new CanvasTextLayout(CanvasDevice.GetSharedDevice(), content, format, room, 0);
                }

                // Every format loads the font from its file again, so all sizes share one.
                if (_own is null)
                {
                    _own = new CanvasTextFormat { FontFamily = file + "#" + Family, WordWrapping = CanvasWordWrapping.Wrap };
                    if (_face is { } face)
                    {
                        (_own.FontWeight, _own.FontStyle, _own.FontStretch) = (face.Weight, face.Style, face.Stretch);
                    }
                }

                var layout = new CanvasTextLayout(CanvasDevice.GetSharedDevice(), content, _own, room, 0);
                layout.SetFontSize(0, content.Length, (float)(size * _zoom));
                return layout;
            }
        }
    }
}
