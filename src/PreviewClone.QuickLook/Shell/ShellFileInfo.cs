using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.Shell;

namespace PreviewClone.QuickLook.Shell;

/// <summary>A small picture of a file, as Windows shows it.</summary>
/// <param name="Width">The width in pixels.</param>
/// <param name="Height">The height in pixels.</param>
/// <param name="Pixels">BGRA with premultiplied alpha, top row first.</param>
public sealed record ShellPicture(int Width, int Height, byte[] Pixels);

/// <summary>What Windows knows about a file: its icon, its kind and the program that opens it.</summary>
public static unsafe partial class ShellFileInfo
{
    /// <summary>Returns the picture of the content (a thumbnail), or the icon. Call it on a pool thread: thumbnails can take long.</summary>
    /// <param name="path">The file.</param>
    /// <param name="size">The longest side in pixels.</param>
    /// <param name="iconOnly">Whether to return the icon even if there is a thumbnail.</param>
    /// <param name="cachedOnly">Whether to return only what is there at once.</param>
    /// <returns>The picture, or <see langword="null"/>.</returns>
    public static ShellPicture? GetPicture(string path, int size, bool iconOnly = false, bool cachedOnly = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        HBITMAP bitmap = default;
        try
        {
            if (PInvoke.SHCreateItemFromParsingName<IShellItemImageFactory>(path, null, out var factory).Failed)
            {
                return null;
            }

            var flags = SIIGBF.SIIGBF_RESIZETOFIT | SIIGBF.SIIGBF_BIGGERSIZEOK
                | (iconOnly ? SIIGBF.SIIGBF_ICONONLY : cachedOnly ? SIIGBF.SIIGBF_THUMBNAILONLY | SIIGBF.SIIGBF_INCACHEONLY : 0);
            factory.GetImage(new SIZE(size, size), flags, &bitmap);
            return ToPicture(bitmap);
        }
        catch (Exception ex) when (ex is COMException or IOException or UnauthorizedAccessException or ArgumentException or InvalidCastException)
        {
            return null; // no thumbnail in the cache, or a broken one
        }
        finally
        {
            if (!bitmap.IsNull)
            {
                PInvoke.DeleteObject(bitmap);
            }
        }
    }

    /// <summary>Returns the name of a file's kind, for example "PNG File", in the language of Windows.</summary>
    /// <param name="path">The file.</param>
    /// <returns>The kind.</returns>
    public static string GetKind(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        const uint TypeName = 0x400;
        var info = default(FileInfoResult);
        return SHGetFileInfo(path, 0, &info, (uint)sizeof(FileInfoResult), TypeName) == 0 ? string.Empty : new string(info.TypeName);
    }

    /// <summary>Returns the name of the program that opens a file, for example "Notepad".</summary>
    /// <param name="path">The file.</param>
    /// <returns>The name, or <see langword="null"/> when Windows would ask.</returns>
    public static string? GetDefaultProgram(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (Directory.Exists(path))
        {
            return "File Explorer";
        }

        var extension = Path.GetExtension(path);
        if (extension.Length < 2)
        {
            return null;
        }

        var name = Query(ASSOCSTR.ASSOCSTR_FRIENDLYAPPNAME);
        var executable = Query(ASSOCSTR.ASSOCSTR_EXECUTABLE);

        // Without a program for the extension, Windows names the one that asks: "Pick an app" (OpenWith.exe).
        return string.IsNullOrWhiteSpace(name) || string.Equals(Path.GetFileName(executable), "OpenWith.exe", StringComparison.OrdinalIgnoreCase) ? null : name;

        string? Query(ASSOCSTR what)
        {
            Span<char> buffer = stackalloc char[1024];
            var length = (uint)buffer.Length;
            fixed (char* e = extension)
            fixed (char* b = buffer)
            {
                return PInvoke.AssocQueryString(ASSOCF.ASSOCF_INIT_IGNOREUNKNOWN, what, e, null, b, &length).Succeeded ? new string(b, 0, (int)Math.Max(1, length) - 1) : null;
            }
        }
    }

    // CsWin32 generates it only for one processor, because the structure has another layout on 32-bit Windows.
    [LibraryImport("shell32.dll", EntryPoint = "SHGetFileInfoW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint SHGetFileInfo(string path, uint attributes, FileInfoResult* info, uint size, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoResult
    {
        public nint Icon;
        public int IconIndex;
        public uint Attributes;
        public fixed char DisplayName[260];
        public fixed char TypeName[80];
    }

    private static ShellPicture? ToPicture(HBITMAP bitmap)
    {
        BITMAP info;
        if (PInvoke.GetObject((HGDIOBJ)(nint)bitmap, sizeof(BITMAP), &info) == 0 || info.bmWidth <= 0 || info.bmHeight == 0)
        {
            return null;
        }

        var width = info.bmWidth;
        var height = Math.Abs(info.bmHeight);
        var pixels = new byte[checked(width * height * 4)];
        var header = new BITMAPINFO { bmiHeader = new BITMAPINFOHEADER { biSize = (uint)sizeof(BITMAPINFOHEADER), biWidth = width, biHeight = -height, biPlanes = 1, biBitCount = 32 } };
        var screen = PInvoke.GetDC(default);
        try
        {
            fixed (byte* p = pixels)
            {
                if (PInvoke.GetDIBits(screen, bitmap, 0, (uint)height, p, &header, DIB_USAGE.DIB_RGB_COLORS) == 0)
                {
                    return null;
                }
            }
        }
        finally
        {
            _ = PInvoke.ReleaseDC(default, screen);
        }

        // Pictures without transparency can come with an empty alpha channel.
        var hasAlpha = false;
        for (var i = 3; i < pixels.Length && !hasAlpha; i += 4)
        {
            hasAlpha = pixels[i] != 0;
        }

        for (var i = 3; i < pixels.Length && !hasAlpha; i += 4)
        {
            pixels[i] = 255;
        }

        return new ShellPicture(width, height, pixels);
    }
}
