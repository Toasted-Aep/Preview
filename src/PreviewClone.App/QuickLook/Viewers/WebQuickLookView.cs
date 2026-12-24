using System.Globalization;
using System.Xml;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using PreviewClone.App.Helpers;
using PreviewClone.Core.Geometry;
using PreviewClone.QuickLook.Content;
using Windows.System;

namespace PreviewClone.App.QuickLook.Viewers;

/// <summary>
/// Web pages and SVG drawings. No script runs, and nothing is loaded from the internet or from a server: looking at a file must not
/// tell anybody that it was looked at.
/// </summary>
internal sealed class WebQuickLookView : QuickLookViewer
{
    private const string Origin = "https://preview.invalid/"; // a name that can never exist
    private const int LargestSvg = 20 * 1024 * 1024;
    private static CoreWebView2Environment? s_environment;
    private readonly WebView2 _web = new() { DefaultBackgroundColor = Microsoft.UI.Colors.White };
    private readonly SizeD _size;
    private readonly bool _isDrawing;
    private int _blocked;
    private string _state = "loading";

    private WebQuickLookView(SizeD size, bool isDrawing) => (_size, _isDrawing) = (size, isDrawing);

    /// <inheritdoc />
    public override FrameworkElement Element => _web;

    /// <inheritdoc />
    public override SizeD NaturalSize => _size;

    /// <inheritdoc />
    public override bool KeepsShape => _isDrawing;

    /// <inheritdoc />
    public override string Detail => $"Web {_state}, {_blocked} requests refused";

    /// <summary>Opens a page or a drawing.</summary>
    /// <param name="path">The path.</param>
    /// <param name="data">The folder for the browser's own files.</param>
    /// <param name="attach">Puts the browser into the window: it only starts there.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The viewer.</returns>
    public static async Task<WebQuickLookView> OpenAsync(string path, string data, Action<FrameworkElement> attach, CancellationToken ct)
    {
        var isDrawing = Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase);
        var viewer = new WebQuickLookView(isDrawing ? await Task.Run(() => ReadSvgSize(path), ct) : new SizeD(1000, 740), isDrawing);
        try
        {
            attach(viewer._web);

            // Even a request that is not caught below ends at an address where nothing listens.
            s_environment ??= await CoreWebView2Environment.CreateWithOptionsAsync(null, data, new CoreWebView2EnvironmentOptions
            {
                AdditionalBrowserArguments = "--proxy-server=http://127.0.0.1:9 --proxy-bypass-list=<-loopback> --disable-background-networking --disable-component-update --disable-sync --no-first-run --no-pings",
                AreBrowserExtensionsEnabled = false,
            });
            await viewer._web.EnsureCoreWebView2Async(s_environment);
            ct.ThrowIfCancellationRequested();
            viewer.Start(path, isDrawing);
            return viewer;
        }
        catch
        {
            viewer.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public override void ZoomIn() => Zoom(1.2);

    /// <inheritdoc />
    public override void ZoomOut() => Zoom(1 / 1.2);

    /// <inheritdoc />
    public override void ZoomToFit() => Zoom(0);

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        (_web.Parent as Panel)?.Children.Remove(_web);
        _web.Close(); // ends its processes
    }

    /// <summary>Reads the size of a drawing from its first element.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The size, or an empty one.</returns>
    internal static SizeD ReadSvgSize(string path)
    {
        try
        {
            using var reader = XmlReader.Create(path, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore, XmlResolver = null });
            reader.MoveToContent();
            var box = (reader.GetAttribute("viewBox") ?? string.Empty).Split([' ', ','], StringSplitOptions.RemoveEmptyEntries);
            var width = Length(reader.GetAttribute("width"));
            var height = Length(reader.GetAttribute("height"));
            if (box.Length == 4 && Length(box[2]) is > 0 and var w && Length(box[3]) is > 0 and var h)
            {
                (width, height) = (width, height) switch
                {
                    ( > 0, > 0) => (width, height),
                    ( > 0, _) => (width, width * h / w),
                    (_, > 0) => (height * w / h, height),
                    _ => (w, h),
                };
            }

            // Icons of a few pixels are drawings, too, and are looked at larger.
            var factor = width > 0 && height > 0 ? Math.Max(1, 420 / Math.Max(width, height)) : 0;
            return factor > 0 ? new SizeD(width * factor, height * factor) : new SizeD(600, 600);
        }
        catch (Exception ex) when (ex is XmlException or IOException or UnauthorizedAccessException)
        {
            return new SizeD(600, 600);
        }

        static double Length(string? text)
        {
            var number = (text ?? string.Empty).Trim().TrimEnd('p', 'x', 't', 'm', 'c', 'i', 'n', 'e');
            return !(text ?? string.Empty).Contains('%', StringComparison.Ordinal) && double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value is > 0 and < 100_000 ? value : 0;
        }
    }

    private void Start(string path, bool isDrawing)
    {
        var core = _web.CoreWebView2;
        var settings = core.Settings;
        settings.IsScriptEnabled = false;
        settings.AreDevToolsEnabled = false;
        settings.AreDefaultScriptDialogsEnabled = false;
        settings.AreHostObjectsAllowed = false;
        settings.IsWebMessageEnabled = false;
        settings.IsStatusBarEnabled = false;
        settings.IsPasswordAutosaveEnabled = false;
        settings.IsGeneralAutofillEnabled = false;
        settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsBuiltInErrorPageEnabled = false;
        var folder = Path.GetDirectoryName(path)!;
        core.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All, CoreWebView2WebResourceRequestSourceKinds.All);
        core.WebResourceRequested += (_, e) => UiThread.Guard(() => Answer(e, path, folder, isDrawing));
        core.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            Follow(e.Uri, e.IsUserInitiated);
        };
        core.DownloadStarting += (_, e) => e.Cancel = true;
        core.PermissionRequested += (_, e) => e.State = CoreWebView2PermissionState.Deny;
        core.NavigationStarting += (_, e) =>
        {
            if (!e.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase))
            {
                e.Cancel = true;
                Follow(e.Uri, e.IsUserInitiated);
            }
        };
        core.NavigationCompleted += (_, e) =>
        {
            _state = e.IsSuccess ? "shown" : e.WebErrorStatus.ToString();
            OnChanged();
        };
        core.Navigate(Origin + (isDrawing ? "drawing" : Uri.EscapeDataString(Path.GetFileName(path))));
    }

    /// <summary>Gives the page its own files, and nothing else.</summary>
    private void Answer(CoreWebView2WebResourceRequestedEventArgs e, string path, string folder, bool isDrawing)
    {
        var environment = _web.CoreWebView2.Environment;
        if (e.Request.Uri.StartsWith(Origin, StringComparison.OrdinalIgnoreCase) && Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri))
        {
            var name = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
            if (isDrawing && name == "drawing")
            {
                // Inside an img element a drawing can neither run scripts nor load anything.
                Reply("<!DOCTYPE html><style>html,body{margin:0;height:100%;background:#fff}img{width:100%;height:100%;object-fit:contain;display:block}</style><img src=\"file.svg\" alt=\"\">"u8.ToArray(), "text/html");
                return;
            }

            var file = isDrawing && name == "file.svg" ? path : Path.GetFullPath(name.Replace('/', Path.DirectorySeparatorChar), folder);
            if (FolderBoundary.Contains(file, folder) && File.Exists(file) && new FileInfo(file).Length <= (isDrawing ? LargestSvg : 200 * 1024 * 1024))
            {
                Reply(File.ReadAllBytes(file), TypeOf(file));
                return;
            }
        }
        else if (e.Request.Uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase) || e.Request.Uri.StartsWith("blob:", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _blocked++;
        e.Response = environment.CreateWebResourceResponse(null, 403, "Forbidden", string.Empty);

        void Reply(byte[] data, string type)
            => e.Response = environment.CreateWebResourceResponse(new MemoryStream(data).AsRandomAccessStream(), 200, "OK", $"Content-Type: {type}\r\nContent-Security-Policy: script-src 'none'; form-action 'none'; frame-src 'none'; object-src 'none'");
    }

    /// <summary>A click on a link opens the browser of the user.</summary>
    private static void Follow(string address, bool isClick)
    {
        if (isClick && Uri.TryCreate(address, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeMailto))
        {
            _ = Launcher.LaunchUriAsync(uri);
        }
    }

    private void Zoom(double factor)
    {
        if (_web.CoreWebView2 is not null)
        {
            // WebView2 for XAML has no zoom of its own; the page is scaled as a whole.
            _scale = factor == 0 ? 1 : Math.Clamp(_scale * factor, 0.3, 5);
            _web.RenderTransform = new Microsoft.UI.Xaml.Media.ScaleTransform { ScaleX = _scale, ScaleY = _scale };
        }
    }

    private double _scale = 1;

    private static string TypeOf(string file) => Path.GetExtension(file).ToUpperInvariant() switch
    {
        ".HTML" or ".HTM" => "text/html",
        ".XHTML" => "application/xhtml+xml",
        ".CSS" => "text/css",
        ".SVG" => "image/svg+xml",
        ".PNG" => "image/png",
        ".JPG" or ".JPEG" => "image/jpeg",
        ".GIF" => "image/gif",
        ".WEBP" => "image/webp",
        ".AVIF" => "image/avif",
        ".ICO" => "image/x-icon",
        ".WOFF" => "font/woff",
        ".WOFF2" => "font/woff2",
        ".TTF" => "font/ttf",
        ".OTF" => "font/otf",
        _ => "application/octet-stream",
    };
}
