using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using Vortice.DXGI;

namespace PreviewClone.Rendering3D.Internal;

/// <summary>A decoded material texture with its full mip chain (straight alpha).</summary>
/// <param name="Width">The width of mip 0.</param>
/// <param name="Height">The height of mip 0.</param>
/// <param name="Format">The GPU format (RGBA8 UNorm, RGBA8 sRGB or RGBA16F).</param>
/// <param name="Mips">The tightly packed mip levels.</param>
/// <param name="HasAlpha">Whether the source image has an alpha channel.</param>
internal sealed record DecodedTexture(int Width, int Height, Format Format, IReadOnlyList<byte[]> Mips, bool HasAlpha)
{
    private static readonly float[] s_srgbToLinear = [.. Enumerable.Range(0, 256).Select(static i => SrgbToLinear(i / 255f))];

    public long ByteSize => Mips.Sum(static m => (long)m.Length);

    /// <summary>Gets the linear value of every sRGB code.</summary>
    public static ReadOnlySpan<float> SrgbTable => s_srgbToLinear;

    /// <summary>Reads one texel of a mip level as linear straight RGBA (the value the GPU samples).</summary>
    /// <param name="mip">The mip level, from <see cref="Mips"/>.</param>
    /// <param name="index">The texel index (row-major).</param>
    public Vector4 ReadLinear(byte[] mip, int index)
    {
        if (Format == Format.R16G16B16A16_Float)
        {
            var h = MemoryMarshal.Cast<byte, Half>(mip.AsSpan(index * 8, 8));
            return new Vector4((float)h[0], (float)h[1], (float)h[2], (float)h[3]);
        }

        var b = mip.AsSpan(index * 4, 4);
        return Format == Format.R8G8B8A8_UNorm_SRgb
            ? new Vector4(s_srgbToLinear[b[0]], s_srgbToLinear[b[1]], s_srgbToLinear[b[2]], b[3] / 255f)
            : new Vector4(b[0], b[1], b[2], b[3]) / 255f;
    }

    private static float SrgbToLinear(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
}

/// <summary>
/// Decodes material textures off the render thread through the app's <see cref="IImageCodecRegistry"/> (WIC + Magick):
/// fits them to the texture budget, converts them to straight-alpha RGBA8 (sRGB or linear) or RGBA16F and builds mips.
/// The memory a texture needs is reserved from the size its header declares before a codec runs, and only textures that fit
/// into <see cref="MaxWorkingBytes"/> together are decoded at the same time.
/// </summary>
internal sealed class TextureDecoder
{
    /// <summary>The largest source image (16384 × 16384 pixels, all frames together).</summary>
    public const long MaxSourcePixels = 16384L * 16384L;

    /// <summary>The memory all decodes that run at the same time may use together; a larger texture is decoded alone.</summary>
    public const long MaxWorkingBytes = 1L << 30;

    // Per pixel: the codec's buffer, its output frame, mip 0 and the half-size linear image the smaller mips come from.
    private const int WorkingBytesPerPixel = 16;
    private const int DeepWorkingBytesPerPixel = 40;
    private const int MinReducedDimension = 256;

    private readonly IImageCodecRegistry? _codecs;
    private readonly ILogger _logger;
    private readonly SceneBudget _budget;
    private readonly ConcurrentDictionary<(string Key, bool Srgb), Task<DecodedTexture?>> _entries = new();
    private readonly SemaphoreSlim _throttle = new(Math.Max(1, Environment.ProcessorCount / 2));
    private readonly ByteGate _working = new(MaxWorkingBytes);
    private long _decodedBytes;

    public TextureDecoder(IImageCodecRegistry? codecs, ILogger logger, SceneBudget? budget = null)
    {
        _codecs = codecs;
        _logger = logger;
        _budget = budget ?? SceneBudget.Default;
    }

    /// <summary>Raised on a worker thread when a texture finished decoding.</summary>
    public event EventHandler? Decoded;

    /// <summary>Gets a value indicating whether textures can be decoded at all.</summary>
    public bool CanDecode => _codecs is not null;

    /// <summary>Gets the bytes of the decoded (and reserved) textures.</summary>
    public long DecodedBytes => Interlocked.Read(ref _decodedBytes);

    /// <summary>Returns the texture when decoded (starting the decode otherwise).</summary>
    public DecodedTexture? TryGet(SceneTexture texture, bool srgb)
    {
        var task = Start(texture, srgb);
        return task.IsCompletedSuccessfully ? task.Result : null;
    }

    public Task<DecodedTexture?> Start(SceneTexture texture, bool srgb)
        => _entries.GetOrAdd((texture.Key, srgb), key => Task.Run(() => DecodeAsync(texture, key.Srgb)));

    /// <summary>Forgets decoded textures that the current scene no longer references.</summary>
    public void Retain(IReadOnlySet<(string Key, bool Srgb)> alive)
    {
        foreach (var key in _entries.Keys)
        {
            if (!alive.Contains(key) && _entries.TryRemove(key, out var task))
            {
                // A decode that still runs gives its share back when it ends.
                _ = task.ContinueWith(
                    t => Interlocked.Add(ref _decodedBytes, -(t.Result?.ByteSize ?? 0)),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnRanToCompletion | TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
        }
    }

    private async Task<DecodedTexture?> DecodeAsync(SceneTexture texture, bool srgb)
    {
        if (_codecs is null)
        {
            _logger.LogWarning("No image codec registry is available; the texture {Texture} is ignored.", texture.DisplayName);
            return null;
        }

        await _throttle.WaitAsync().ConfigureAwait(false);
        long working = 0;
        long reserved = 0;
        try
        {
            var bytes = texture.LoadBytes();
            var header = TextureHeader.TryRead(bytes.Span);
            Plan? plan = null;
            var needed = MaxWorkingBytes; // unknown format or size: decoded alone
            if (header is { } known)
            {
                if (known.Frames == TextureHeader.Animated || known.Width > MaxSourcePixels || known.Height > MaxSourcePixels || known.Width * known.Height > MaxSourcePixels / known.Frames)
                {
                    _logger.LogWarning("Texture {Texture} skipped: an image of {Width} × {Height} pixels and {Frames} frames is too large.", texture.DisplayName, known.Width, known.Height, known.Frames);
                    return null;
                }

                plan = Reserve((int)known.Width, (int)known.Height, known.IsDeep, out reserved);
                if (plan is null)
                {
                    LogOverBudget(texture);
                    return null;
                }

                needed = known.Width * known.Height * known.Frames * (known.IsDeep ? DeepWorkingBytesPerPixel : WorkingBytesPerPixel);
            }

            working = await _working.EnterAsync(needed).ConfigureAwait(false);
            var frame = await DecodeFrameAsync(bytes).ConfigureAwait(false);
            if (frame is not { } decoded)
            {
                return null;
            }

            var image = decoded.Frame;
            if (header is not { } h || h.Width != image.Width || h.Height != image.Height || h.IsDeep != image.Format.IsFloatingPoint())
            {
                // An unrecognised header, a rotated photo, or a codec that chose another depth: plan again with the real frame.
                Interlocked.Add(ref _decodedBytes, -reserved);
                plan = Reserve(image.Width, image.Height, image.Format.IsFloatingPoint(), out reserved);
            }

            if (plan is not { } size)
            {
                LogOverBudget(texture);
                return null;
            }

            var result = Convert(image, srgb, decoded.HasAlpha, size.Width, size.Height);
            Interlocked.Add(ref _decodedBytes, result.ByteSize - reserved);
            reserved = 0;
            return result;
        }
        catch (Exception ex)
        {
            // Including OutOfMemoryException: one texture that does not fit must not end the App.
            _logger.LogWarning(ex, "The texture {Texture} could not be decoded.", texture.DisplayName);
            return null;
        }
        finally
        {
            Interlocked.Add(ref _decodedBytes, -reserved);
            _working.Exit(working);
            _throttle.Release();
            Decoded?.Invoke(this, EventArgs.Empty);
        }
    }

    private async Task<(ImageFrameBuffer Frame, bool HasAlpha)?> DecodeFrameAsync(ReadOnlyMemory<byte> bytes)
    {
        using var stream = MemoryMarshal.TryGetArray(bytes, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(bytes.ToArray(), writable: false);
        var decoded = await _codecs!.DecodeAsync(stream, null, CancellationToken.None).ConfigureAwait(false);
        return decoded.Frames.Count == 0 ? null : (decoded.Frames[0], decoded.HasAlpha);
    }

    private void LogOverBudget(SceneTexture texture)
        => _logger.LogWarning("Texture {Texture} skipped: the textures of this scene already use {Bytes} of {Limit} bytes.", texture.DisplayName, DecodedBytes, _budget.MaxDecodedTextureBytes);

    /// <summary>
    /// Reserves the decoded size of a texture. A texture that does not fit into what is left of the budget is halved until it
    /// does; <see langword="null"/> when even a small version does not fit.
    /// </summary>
    private Plan? Reserve(int width, int height, bool deep, out long reserved)
    {
        var (maxW, maxH) = _budget.FitTexture(width, height);
        while (true)
        {
            var (w, h) = Reduced(width, height, maxW, maxH);
            var bytes = MipBytes(w, h, deep ? 8 : 4);
            if (_budget.CheckTextureBytes(Interlocked.Add(ref _decodedBytes, bytes)) is null)
            {
                reserved = bytes;
                return new Plan(maxW, maxH);
            }

            Interlocked.Add(ref _decodedBytes, -bytes);
            if (Math.Max(w, h) <= MinReducedDimension)
            {
                reserved = 0;
                return null;
            }

            (maxW, maxH) = (Math.Max(1, w / 2), Math.Max(1, h / 2));
        }
    }

    // The size after halving until both sides fit.
    private static (int Width, int Height) Reduced(int width, int height, int maxWidth, int maxHeight)
    {
        while (width > maxWidth || height > maxHeight)
        {
            (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
        }

        return (width, height);
    }

    private static long MipBytes(int width, int height, int bytesPerPixel)
    {
        for (long total = 0; ; (width, height) = (Math.Max(1, width / 2), Math.Max(1, height / 2)))
        {
            total += (long)width * height * bytesPerPixel;
            if (width == 1 && height == 1)
            {
                return total;
            }
        }
    }

    /// <summary>Converts a decoded frame to a GPU texture with mips (exposed for tests).</summary>
    public DecodedTexture Convert(ImageFrameBuffer frame, bool srgb, bool hasAlpha)
    {
        var (fitW, fitH) = _budget.FitTexture(frame.Width, frame.Height);
        return Convert(frame, srgb, hasAlpha, fitW, fitH);
    }

    private static DecodedTexture Convert(ImageFrameBuffer frame, bool srgb, bool hasAlpha, int fitW, int fitH)
    {
        // The 8-bit texture formats below read 16-bit PNG and TIFF textures through their rounded values.
        frame = SixteenBitPixels.ToEightBit(frame);
        var deep = frame.Format.IsFloatingPoint();
        srgb &= !deep;
        var format = deep ? Format.R16G16B16A16_Float : srgb ? Format.R8G8B8A8_UNorm_SRgb : Format.R8G8B8A8_UNorm;
        var (width, height) = Reduced(frame.Width, frame.Height, fitW, fitH);
        var (w, h) = (frame.Width, frame.Height);
        var mips = new List<byte[]>();
        if (w == width && h == height)
        {
            mips.Add(TopMip(frame, srgb, deep));
        }

        // The first reduction reads the frame row by row, so the full-size image never exists as floats.
        Vector4[]? pixels = null;
        while (w > 1 || h > 1)
        {
            var next = pixels is null ? Halve(frame, srgb) : Halve(pixels, w, h);
            (w, h) = (next.Width, next.Height);
            pixels = next.Pixels;
            if (w <= width && h <= height)
            {
                mips.Add(Encode(next.Pixels, srgb, deep));
            }
        }

        return new DecodedTexture(width, height, format, mips, hasAlpha);
    }

    private static byte[] TopMip(ImageFrameBuffer frame, bool srgb, bool deep)
    {
        var stride = frame.Width * (deep ? 8 : 4);
        var result = new byte[checked(stride * frame.Height)];
        Parallel.For(0, frame.Height, () => new Vector4[frame.Width], (y, _, row) =>
        {
            var target = result.AsSpan(y * stride, stride);
            if (deep)
            {
                ReadLinear(frame, y, srgb, row);
                Encode(row, target, srgb, deep);
            }
            else
            {
                for (var x = 0; x < frame.Width; x++)
                {
                    (target[x * 4], target[(x * 4) + 1], target[(x * 4) + 2], target[(x * 4) + 3]) = ReadStraight8(frame, y, x);
                }
            }

            return row;
        }, static _ => { });
        return result;
    }

    // Straight-alpha pixels of one row; colours linearised when sRGB so that mips average light, not code values.
    private static void ReadLinear(ImageFrameBuffer frame, int y, bool srgb, Span<Vector4> target)
    {
        if (!frame.Format.IsFloatingPoint())
        {
            var linear = DecodedTexture.SrgbTable;
            for (var x = 0; x < frame.Width; x++)
            {
                var (r, g, b, a) = ReadStraight8(frame, y, x);
                target[x] = srgb ? new Vector4(linear[r], linear[g], linear[b], a / 255f) : new Vector4(r, g, b, a) / 255f;
            }

            return;
        }

        var row = frame.GetRowReadOnly(y);
        for (var x = 0; x < frame.Width; x++)
        {
            Vector4 p;
            if (frame.Format == PixelFormatKind.Rgba16Float)
            {
                var half = MemoryMarshal.Cast<byte, Half>(row.Slice(x * 8, 8));
                p = new Vector4((float)half[0], (float)half[1], (float)half[2], (float)half[3]);
            }
            else
            {
                p = MemoryMarshal.Read<Vector4>(row.Slice(x * 16, 16));
            }

            target[x] = p.W > 1e-6f ? new Vector4(p.X / p.W, p.Y / p.W, p.Z / p.W, p.W) : new Vector4(0f, 0f, 0f, p.W);
        }
    }

    private static (byte R, byte G, byte B, byte A) ReadStraight8(ImageFrameBuffer frame, int y, int x)
    {
        var row = frame.GetRowReadOnly(y);
        if (frame.Format == PixelFormatKind.Gray8)
        {
            return (row[x], row[x], row[x], 255);
        }

        var p = row.Slice(x * 4, 4);
        var a = p[3];
        return frame.Format == PixelFormatKind.Bgra8Premultiplied && a is > 0 and < 255
            ? (Unpremultiply(p[2], a), Unpremultiply(p[1], a), Unpremultiply(p[0], a), a)
            : (p[2], p[1], p[0], a);

        static byte Unpremultiply(byte c, byte a) => (byte)Math.Min(255, ((c * 255) + (a / 2)) / a);
    }

    private static byte[] Encode(Vector4[] pixels, bool srgb, bool deep)
    {
        var result = new byte[checked(pixels.Length * (deep ? 8 : 4))];
        Encode(pixels, result, srgb, deep);
        return result;
    }

    private static void Encode(ReadOnlySpan<Vector4> pixels, Span<byte> target, bool srgb, bool deep)
    {
        var values = MemoryMarshal.Cast<Vector4, float>(pixels);
        if (deep)
        {
            var half = MemoryMarshal.Cast<byte, Half>(target);
            for (var i = 0; i < values.Length; i++)
            {
                half[i] = (Half)values[i];
            }

            return;
        }

        for (var i = 0; i < values.Length; i++)
        {
            var v = Math.Clamp(values[i], 0f, 1f);
            if (srgb && (i & 3) != 3)
            {
                v = v <= 0.0031308f ? v * 12.92f : (1.055f * MathF.Pow(v, 1f / 2.4f)) - 0.055f;
            }

            target[i] = (byte)MathF.Round(v * 255f);
        }
    }

    private static (Vector4[] Pixels, int Width, int Height) Halve(ImageFrameBuffer frame, bool srgb)
    {
        var (w, h) = (Math.Max(1, frame.Width / 2), Math.Max(1, frame.Height / 2));
        var result = new Vector4[checked(w * h)];
        Parallel.For(0, h, () => (Top: new Vector4[frame.Width], Bottom: new Vector4[frame.Width]), (y, _, rows) =>
        {
            ReadLinear(frame, Math.Min(y * 2, frame.Height - 1), srgb, rows.Top);
            ReadLinear(frame, Math.Min((y * 2) + 1, frame.Height - 1), srgb, rows.Bottom);
            Box(rows.Top, rows.Bottom, result.AsSpan(y * w, w));
            return rows;
        }, static _ => { });
        return (result, w, h);
    }

    private static (Vector4[] Pixels, int Width, int Height) Halve(Vector4[] pixels, int width, int height)
    {
        var (w, h) = (Math.Max(1, width / 2), Math.Max(1, height / 2));
        var result = new Vector4[w * h];
        for (var y = 0; y < h; y++)
        {
            Box(pixels.AsSpan(Math.Min(y * 2, height - 1) * width, width), pixels.AsSpan(Math.Min((y * 2) + 1, height - 1) * width, width), result.AsSpan(y * w, w));
        }

        return (result, w, h);
    }

    private static void Box(ReadOnlySpan<Vector4> top, ReadOnlySpan<Vector4> bottom, Span<Vector4> target)
    {
        for (var x = 0; x < target.Length; x++)
        {
            var (x0, x1) = (Math.Min(x * 2, top.Length - 1), Math.Min((x * 2) + 1, top.Length - 1));
            target[x] = 0.25f * (top[x0] + top[x1] + bottom[x0] + bottom[x1]);
        }
    }

    /// <summary>The largest size a texture may keep.</summary>
    private readonly record struct Plan(int Width, int Height);

    /// <summary>Admits work in order of arrival while its memory fits; one request larger than the capacity runs alone.</summary>
    private sealed class ByteGate(long capacity)
    {
        private readonly Lock _lock = new();
        private readonly Queue<(long Bytes, TaskCompletionSource<long> Ready)> _waiting = new();
        private long _used;

        /// <summary>Waits for a share.</summary>
        /// <param name="bytes">The bytes wanted.</param>
        /// <returns>The bytes to give back with <see cref="Exit"/>.</returns>
        public Task<long> EnterAsync(long bytes)
        {
            bytes = Math.Clamp(bytes, 0, capacity);
            lock (_lock)
            {
                if (_waiting.Count == 0 && _used + bytes <= capacity)
                {
                    _used += bytes;
                    return Task.FromResult(bytes);
                }

                var ready = new TaskCompletionSource<long>(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiting.Enqueue((bytes, ready));
                return ready.Task;
            }
        }

        public void Exit(long bytes)
        {
            lock (_lock)
            {
                _used -= bytes;
                while (_waiting.TryPeek(out var next) && _used + next.Bytes <= capacity)
                {
                    _waiting.Dequeue();
                    _used += next.Bytes;
                    next.Ready.SetResult(next.Bytes);
                }
            }
        }
    }

}
