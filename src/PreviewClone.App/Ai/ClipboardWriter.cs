using PreviewClone.Core.Documents;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace PreviewClone.App.Ai;

/// <summary>
/// Writes Live Text and Copy Subject results to the Windows clipboard (UI thread): plain text, or an image as PNG with alpha
/// (the registered "PNG" format that keeps transparency) plus the standard bitmap format, which Windows also offers as
/// <c>CF_DIB</c>/<c>CF_DIBV5</c> (DeviceIndependentBitmap) to applications that read classic bitmaps.
/// </summary>
internal static class ClipboardWriter
{
    /// <summary>
    /// Gets or sets the folder that receives clipboard writes instead of the Windows clipboard (test switch
    /// <c>--clipboard-capture</c>): text goes to <c>clipboard.txt</c>, images to <c>clipboard.png</c> (the exact PNG with alpha
    /// that would be placed on the clipboard). <see langword="null"/> (default) uses the real clipboard.
    /// </summary>
    public static string? CaptureFolder { get; set; }

    /// <summary>Copies text.</summary>
    /// <param name="text">The text.</param>
    public static void SetText(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (CaptureFolder is { } folder)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "clipboard.txt"), text);
            return;
        }

        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetText(text);
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    /// <summary>Copies an image with alpha.</summary>
    /// <param name="image">The image (any <see cref="PixelFormatKind"/>; 16-bit pixels keep their depth, HDR is clipped to SDR).</param>
    /// <returns>A task that completes when the clipboard holds the image.</returns>
    public static async Task SetImageAsync(ImageFrameBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var png = await EncodePngAsync(image).ConfigureAwait(true);
        if (CaptureFolder is { } folder)
        {
            Directory.CreateDirectory(folder);
            await using var file = File.Create(Path.Combine(folder, "clipboard.png"));
            await png.AsStreamForRead().CopyToAsync(file).ConfigureAwait(true);
            return;
        }

        var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        package.SetBitmap(RandomAccessStreamReference.CreateFromStream(png));
        package.SetData("PNG", png.CloneStream());
        Clipboard.SetContent(package);
        Clipboard.Flush();
    }

    /// <summary>Encodes an image as a PNG with straight alpha.</summary>
    /// <param name="image">The image.</param>
    /// <returns>The PNG stream, positioned at 0.</returns>
    public static async Task<InMemoryRandomAccessStream> EncodePngAsync(ImageFrameBuffer image)
    {
        ArgumentNullException.ThrowIfNull(image);
        var isWide = image.Format == PixelFormatKind.Rgba16Straight && image.Stride == image.RowBytes;
        var straight = isWide ? image.Pixels : ToStraightBgra(image);
        try
        {
            var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(isWide ? BitmapPixelFormat.Rgba16 : BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)image.Width, (uint)image.Height, image.DpiX, image.DpiY, straight);
            await encoder.FlushAsync();
            stream.Seek(0);
            return stream;
        }
        catch (OutOfMemoryException ex)
        {
            // The encoder copies the pixels; the callers report every exception but this one.
            throw ImageTooLargeException.NotEnoughMemory(ex);
        }
    }

    /// <summary>Returns tightly packed straight-alpha BGRA8 pixels.</summary>
    /// <param name="image">The image.</param>
    /// <returns>The pixels.</returns>
    internal static byte[] ToStraightBgra(ImageFrameBuffer image)
    {
        var source = image.Format == PixelFormatKind.Bgra8Straight ? image : Imaging.FrameBufferConversions.ToBgra8Premultiplied(image);
        var premultiplied = source.Format == PixelFormatKind.Bgra8Premultiplied;
        var result = ImageFrameBuffer.Create(image.Width, image.Height, PixelFormatKind.Bgra8Straight).Pixels;
        for (var y = 0; y < image.Height; y++)
        {
            var row = source.GetRowReadOnly(y);
            var o = y * image.Width * 4;
            for (var x = 0; x < image.Width; x++, o += 4)
            {
                var i = x * 4;
                var a = row[i + 3];
                if (premultiplied && a is > 0 and < 255)
                {
                    result[o] = (byte)Math.Min(255, ((row[i] * 255) + (a / 2)) / a);
                    result[o + 1] = (byte)Math.Min(255, ((row[i + 1] * 255) + (a / 2)) / a);
                    result[o + 2] = (byte)Math.Min(255, ((row[i + 2] * 255) + (a / 2)) / a);
                }
                else if (a == 0)
                {
                    result[o] = result[o + 1] = result[o + 2] = 0;
                }
                else
                {
                    result[o] = row[i];
                    result[o + 1] = row[i + 1];
                    result[o + 2] = row[i + 2];
                }

                result[o + 3] = a;
            }
        }

        return result;
    }
}
