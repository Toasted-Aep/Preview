// Makes every icon of the App from the two original logos (Logo/Preview_Logo_Light.png and Preview_Logo_Dark.png).
//
//   dotnet run --project tools/PreviewClone.LogoGen -- Logo/Preview_Logo_Light.png Logo/Preview_Logo_Dark.png src/PreviewClone.App/Assets src/PreviewClone.App/Package/Images
//
// Assets: AppIcon.ico and AppLogo.png (light), AppIconDark.ico and AppLogoDark.png (dark). Images: the logos of the installer
// package, where Windows itself picks the light or the dark one for the taskbar and Start. The small sizes of the dark logo
// have a fine light edge, because it can hardly be seen on a dark taskbar without one (owner's choice, 2026-12-24).
using System.Buffers.Binary;
using ImageMagick;

if (args.Length < 3)
{
    Console.Error.WriteLine("usage: LogoGen <light logo> <dark logo> <Assets folder> [<package images folder>]");
    return 1;
}

int[] sizes = [16, 20, 24, 30, 32, 36, 40, 48, 60, 64, 72, 80, 96, 128, 256];
var assets = Directory.CreateDirectory(args[2]).FullName;
var light = new Logo(args[0], hasEdge: false);
var dark = new Logo(args[1], hasEdge: true);
foreach (var (logo, suffix) in new[] { (light, ""), (dark, "Dark") })
{
    File.WriteAllBytes(Path.Combine(assets, $"AppIcon{suffix}.ico"), Images.Ico(sizes, logo.Draw));
    File.WriteAllBytes(Path.Combine(assets, $"AppLogo{suffix}.png"), Images.Png(logo.Draw(512), 512));
}

if (args.Length > 3)
{
    // https://learn.microsoft.com/windows/apps/design/style/iconography/app-icon-construction: "altform-unplated" is used on dark
    // backgrounds, "altform-lightunplated" on light ones; the names without them are the fallback, which has to do on both.
    var images = Directory.CreateDirectory(args[3]).FullName;
    foreach (var size in sizes)
    {
        Save(light, $"Square44x44Logo.targetsize-{size}", size, size);
        Save(light, $"Square44x44Logo.targetsize-{size}_altform-lightunplated", size, size);
        Save(dark, $"Square44x44Logo.targetsize-{size}_altform-unplated", size, size);
    }

    foreach (var scale in new[] { 100, 125, 150, 200, 400 })
    {
        Save(light, $"Square44x44Logo.scale-{scale}", 44 * scale / 100, 44 * scale / 100);
        Save(light, $"StoreLogo.scale-{scale}", 50 * scale / 100, 50 * scale / 100);
        Save(light, $"Square150x150Logo.scale-{scale}", 150 * scale / 100, 100 * scale / 100);
    }

    void Save(Logo logo, string name, int size, int content) => File.WriteAllBytes(Path.Combine(images, name + ".png"), Images.Png(Images.Centre(logo.Draw(content), content, size), size));
}

return 0;

/// <summary>One logo, cut out of its picture.</summary>
internal sealed class Logo
{
    private const int LargestEdged = 96;

    private readonly bool _hasEdge;
    private readonly int side;
    private readonly float[] sq;

    public Logo(string file, bool hasEdge)
    {
        _hasEdge = hasEdge;
        int w, h;
        float[] d;
        using (var img = new MagickImage(file))
        {
            w = (int)img.Width;
            h = (int)img.Height;
            img.ColorSpace = ColorSpace.sRGB;
            using var px = img.GetPixels();
            d = px.ToArray()!;
        }

        // 1. Keep only what is connected to the logo: the file has invisible specks (alpha up to 3 %) out to its corners.
        var keep = new bool[w * h]; var stack = new Stack<int>(); var start = h / 2 * w + w / 2; keep[start] = true; stack.Push(start);
        while (stack.Count > 0)
        {
            var i = stack.Pop(); int x = i % w, y = i / w;
            foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
            {
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                var n = (ny * w) + nx;
                if (!keep[n] && d[(n * 4) + 3] > 0.04f * 65535) { keep[n] = true; stack.Push(n); }
            }
        }
        int l = w, r = 0, t = h, b = 0;
        for (var i = 0; i < keep.Length; i++) if (keep[i]) { l = Math.Min(l, i % w); r = Math.Max(r, i % w); t = Math.Min(t, i / w); b = Math.Max(b, i / w); }

        // 2. Premultiplied, centred on a square.
        side = Math.Max(r - l + 1, b - t + 1); int ox = (side - (r - l + 1)) / 2, oy = (side - (b - t + 1)) / 2;
        sq = new float[side * side * 4];
        for (var y = t; y <= b; y++) for (var x = l; x <= r; x++) { var i = (y * w) + x; if (!keep[i]) continue; var o = (((y - t + oy) * side) + x - l + ox) * 4; var a = d[(i * 4) + 3] / 65535f; for (var c = 0; c < 3; c++) sq[o + c] = Math.Clamp(d[(i * 4) + c] / 65535f, 0, 1) * a; sq[o + 3] = a; }

    }

    /// <summary>Draws the logo.</summary>
    /// <param name="size">The size in pixels.</param>
    /// <returns>RGBA, not premultiplied.</returns>
    public byte[] Draw(int size)
    {
        var sharpness = size <= 32 ? 0.75 : 0.5;
        if (!_hasEdge || size > LargestEdged)
        {
            return Images.ToRgba(Resize(size, size <= 48 ? 0 : 0.01, sharpness));
        }

        // The shape of the logo in a light colour, moved by the width of the edge in twelve directions, behind the logo.
        var width = Math.Max(0.7, size / 48.0 * 1.1);
        var logo = Resize(size, width / size, sharpness);
        var result = new float[logo.Length];
        float[] colour = [0.80f, 0.86f, 0.94f];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var open = 1.0;
                for (var k = 0; k < 12; k++)
                {
                    open *= 1 - (0.30 * Alpha(x - (width * Math.Cos(k * Math.PI / 6)), y - (width * Math.Sin(k * Math.PI / 6))));
                }

                var i = ((y * size) + x) * 4;
                var behind = (float)(1 - open) * (1 - logo[i + 3]);
                result[i] = logo[i] + (behind * colour[0]);
                result[i + 1] = logo[i + 1] + (behind * colour[1]);
                result[i + 2] = logo[i + 2] + (behind * colour[2]);
                result[i + 3] = logo[i + 3] + behind;
            }
        }

        return Images.ToRgba(result);

        double Alpha(double x, double y)
        {
            int x0 = (int)Math.Floor(x), y0 = (int)Math.Floor(y);
            double fx = x - x0, fy = y - y0;
            return ((At(x0, y0) * (1 - fx)) + (At(x0 + 1, y0) * fx)) * (1 - fy) + (((At(x0, y0 + 1) * (1 - fx)) + (At(x0 + 1, y0 + 1) * fx)) * fy);
        }

        double At(int x, int y) => x < 0 || y < 0 || x >= size || y >= size ? 0 : logo[(((y * size) + x) * 4) + 3];
    }

    // 3. Separable Mitchell-type filter on premultiplied pixels, in the encoded values: a linear-light average would wash out the dark lens ring.
    private static double Kernel(double x, double B, double C) { x = Math.Abs(x); return x < 1 ? (((12 - (9 * B) - (6 * C)) * x * x * x) + ((-18 + (12 * B) + (6 * C)) * x * x) + 6 - (2 * B)) / 6 : x < 2 ? (((-B - (6 * C)) * x * x * x) + (((6 * B) + (30 * C)) * x * x) + (((-12 * B) - (48 * C)) * x) + (8 * B) + (24 * C)) / 6 : 0; }

    private float[] Resize(int size, double margin, double C)
    {
        var inner = size * (1 - (2 * margin)); var scale = side / inner; var offset = size * margin;
        var weights = new (int First, float[] W)[size];
        for (var i = 0; i < size; i++)
        {
            var centre = ((i + 0.5 - offset) * scale) - 0.5; int first = (int)Math.Floor(centre - (2 * scale)), last = (int)Math.Ceiling(centre + (2 * scale));
            var ws = new float[last - first + 1]; double sum = 0; for (var k = 0; k < ws.Length; k++) { var v = Kernel((first + k - centre) / scale, 1 - (2 * C), C); ws[k] = (float)v; sum += v; }
            for (var k = 0; k < ws.Length; k++) ws[k] /= (float)sum;
            weights[i] = (first, ws);
        }
        var mid = new float[size * side * 4]; var res = new float[size * size * 4];
        Parallel.For(0, side, y => { for (var x = 0; x < size; x++) { var (f, ws) = weights[x]; for (var k = 0; k < ws.Length; k++) { var s = f + k; if (s < 0 || s >= side) continue; for (var c = 0; c < 4; c++) mid[(((y * size) + x) * 4) + c] += ws[k] * sq[(((y * side) + s) * 4) + c]; } } });
        Parallel.For(0, size, y => { var (f, ws) = weights[y]; for (var k = 0; k < ws.Length; k++) { var s = f + k; if (s < 0 || s >= side) continue; for (var x = 0; x < size * 4; x++) res[(y * size * 4) + x] += ws[k] * mid[(s * size * 4) + x]; } });
        for (var i = 0; i < res.Length; i += 4) { var a = res[i + 3] = Math.Clamp(res[i + 3], 0, 1); for (var c = 0; c < 3; c++) res[i + c] = Math.Clamp(res[i + c], 0, a); }
        return res;
    }
}

/// <summary>Writes picture files.</summary>
internal static class Images
{
    public static byte[] Centre(byte[] rgba, int content, int size)
    {
        if (content == size)
        {
            return rgba;
        }

        var result = new byte[size * size * 4];
        var offset = (size - content) / 2;
        for (var y = 0; y < content; y++)
        {
            Array.Copy(rgba, y * content * 4, result, (((y + offset) * size) + offset) * 4, content * 4);
        }

        return result;
    }

    public static byte[] ToRgba(float[] p) { var o = new byte[p.Length]; for (var i = 0; i < p.Length; i += 4) { var a = p[i + 3]; if (a < 1 / 510f) continue; for (var c = 0; c < 3; c++) o[i + c] = (byte)Math.Round(Math.Clamp(p[i + c] / a, 0, 1) * 255); o[i + 3] = (byte)Math.Round(a * 255); } return o; }
    public static byte[] Png(byte[] rgba, int size) { using var m = new MagickImage(rgba, new PixelReadSettings((uint)size, (uint)size, StorageType.Char, PixelMapping.RGBA)); m.ColorSpace = ColorSpace.sRGB; m.Strip(); m.Settings.SetDefine(MagickFormat.Png, "compression-level", "9"); return m.ToByteArray(MagickFormat.Png32); }
    // 32-bit BMP entry with its AND mask, which older parts of Windows still read.
    private static byte[] Dib(byte[] rgba, int s) { var mask = (s + 31) / 32 * 4; var o = new byte[40 + (s * s * 4) + (mask * s)]; BinaryPrimitives.WriteInt32LittleEndian(o, 40); BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(4), s); BinaryPrimitives.WriteInt32LittleEndian(o.AsSpan(8), s * 2); o[12] = 1; o[14] = 32; for (var y = 0; y < s; y++) for (var x = 0; x < s; x++) { var i = ((y * s) + x) * 4; var q = 40 + ((((s - 1 - y) * s) + x) * 4); o[q] = rgba[i + 2]; o[q + 1] = rgba[i + 1]; o[q + 2] = rgba[i]; o[q + 3] = rgba[i + 3]; if (rgba[i + 3] < 128) o[40 + (s * s * 4) + ((s - 1 - y) * mask) + (x / 8)] |= (byte)(0x80 >> (x % 8)); } return o; }


    public static byte[] Ico(int[] sizes, Func<int, byte[]> draw)
    {
        var blobs = sizes.Select(s => s > 64 ? Png(draw(s), s) : Dib(draw(s), s)).ToArray();
        using var f = new MemoryStream();
        var bw = new BinaryWriter(f);
        bw.Write((short)0);
        bw.Write((short)1);
        bw.Write((short)sizes.Length);
        var at = 6 + (16 * sizes.Length);
        for (var i = 0; i < sizes.Length; i++)
        {
            bw.Write((byte)(sizes[i] % 256));
            bw.Write((byte)(sizes[i] % 256));
            bw.Write((short)0);
            bw.Write((short)1);
            bw.Write((short)32);
            bw.Write(blobs[i].Length);
            bw.Write(at);
            at += blobs[i].Length;
        }

        foreach (var x in blobs)
        {
            bw.Write(x);
        }

        return f.ToArray();
    }
}
