using PreviewClone.Core.Documents;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace PreviewClone.App.Services;

/// <summary>Reads a bitmap from the clipboard (bitmap data, or the first image file) as an <see cref="ImageFrameBuffer"/>.</summary>
internal static class ClipboardImageReader
{
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".heic", ".webp", ".ico", ".jxr"];

    /// <summary>Returns whether the clipboard currently holds something New from Clipboard can use.</summary>
    /// <returns><see langword="true"/> when bitmap data or files are present.</returns>
    public static bool HasImage()
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.Bitmap) || content.Contains(StandardDataFormats.StorageItems);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads the clipboard bitmap (BGRA8 premultiplied, or straight RGBA16 for a 16-bit picture; EXIF-normalised, sRGB).</summary>
    /// <returns>The bitmap, or <see langword="null"/> when the clipboard holds no image.</returns>
    public static async Task<ImageFrameBuffer?> TryReadAsync()
    {
        var content = Clipboard.GetContent();
        if (content.Contains(StandardDataFormats.Bitmap))
        {
            var reference = await content.GetBitmapAsync();
            using var stream = await reference.OpenReadAsync();
            return await DecodeAsync(stream);
        }

        if (content.Contains(StandardDataFormats.StorageItems))
        {
            var items = await content.GetStorageItemsAsync();
            foreach (var file in items.OfType<StorageFile>())
            {
                if (ImageExtensions.Contains(Path.GetExtension(file.Name), StringComparer.OrdinalIgnoreCase))
                {
                    using var stream = await file.OpenReadAsync();
                    return await DecodeAsync(stream);
                }
            }
        }

        return null;
    }

    private static async Task<ImageFrameBuffer> DecodeAsync(IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var isWide = decoder.BitmapPixelFormat == BitmapPixelFormat.Rgba16;
        var data = await decoder.GetPixelDataAsync(
            isWide ? BitmapPixelFormat.Rgba16 : BitmapPixelFormat.Bgra8,
            isWide ? BitmapAlphaMode.Straight : BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.RespectExifOrientation,
            ColorManagementMode.ColorManageToSRgb);
        var pixels = data.DetachPixelData();
        var width = (int)decoder.OrientedPixelWidth;
        var height = (int)decoder.OrientedPixelHeight;
        var dpiX = decoder.DpiX > 0 ? decoder.DpiX : ImageFrameBuffer.DefaultDpi;
        var dpiY = decoder.DpiY > 0 ? decoder.DpiY : ImageFrameBuffer.DefaultDpi;
        return isWide
            ? new ImageFrameBuffer(width, height, width * 8, PixelFormatKind.Rgba16Straight, pixels, dpiX, dpiY)
            : new ImageFrameBuffer(width, height, width * 4, PixelFormatKind.Bgra8Premultiplied, pixels, dpiX, dpiY);
    }
}
