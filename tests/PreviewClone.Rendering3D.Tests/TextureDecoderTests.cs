using System.Buffers.Binary;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering3D.Internal;
using Vortice.DXGI;

namespace PreviewClone.Rendering3D.Tests;

public sealed class TextureDecoderTests
{
    public static TheoryData<string, byte[], long, long, bool, int> Headers => new()
    {
        { "png", Png(20000, 30000), 20000, 30000, false, 1 },
        { "png16", Png(12, 34, depth: 16), 12, 34, true, 1 },
        { "jpeg", [0xFF, 0xD8, 0xFF, 0xE0, 0, 4, 1, 2, 0xFF, 0xFF, 0xC2, 0, 17, 8, 0x01, 0x02, 0x03, 0x04, 3, 0, 0, 0], 0x0304, 0x0102, false, 1 },
        { "gif", [.. "GIF89a"u8, 0x10, 0x27, 0x20, 0x4E, 0, 0], 10000, 20000, false, TextureHeader.Animated },
        { "bmp", [.. "BM"u8, .. new byte[12], 40, 0, 0, 0, 8, 0, 0, 0, 0xF0, 0xFF, 0xFF, 0xFF, 0, 0], 8, 16, false, 1 },
        { "webp-x", [.. "RIFF\0\0\0\0WEBPVP8X"u8, 10, 0, 0, 0, 2, 0, 0, 0, 0xFF, 0x3F, 0, 0xFF, 0x1F, 0], 16384, 8192, false, TextureHeader.Animated },
        { "exr", Exr(-1, -2, 4094, 2045), 4096, 2048, true, 1 },
        { "hdr", Encoding.ASCII.GetBytes("#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n\n-Y 512 +X 1024\n"), 1024, 512, true, 1 },
        { "tiff", Tiff((300, 200), (640, 480)), 640, 480, false, 2 },
        { "avif", [0, 0, 0, 16, .. "ftypavif"u8, 0, 0, 0, 0, 0, 0, 0, 20, .. "ispe"u8, 0, 0, 0, 0, 0, 0, 0x40, 0, 0, 0, 0x20, 0], 16384, 8192, true, 1 },
    };

    [Theory]
    [MemberData(nameof(Headers))]
    public void Header_ReportsTheDeclaredSizeWithoutDecoding(string name, byte[] data, long width, long height, bool deep, int frames)
    {
        var header = TextureHeader.TryRead(data);

        Assert.True(header is not null, name);
        Assert.Equal(new TextureHeader(width, height, deep, frames), header.Value);
        for (var length = 0; length < data.Length; length++)
        {
            _ = TextureHeader.TryRead(data.AsSpan(0, length)); // truncated files never throw
        }
    }

    [Fact]
    public async Task OversizedImages_AreRefusedBeforeACodecRuns()
    {
        var codecs = new CountingCodecs();
        var decoder = new TextureDecoder(codecs, NullLogger.Instance);

        Assert.Null(await decoder.Start(Encoded("bomb", Png(65535, 65535)), true));
        Assert.Null(await decoder.Start(Encoded("overflow", Png(uint.MaxValue, uint.MaxValue)), true));
        Assert.Null(await decoder.Start(Encoded("animation", [.. "GIF89a"u8, 1, 0, 1, 0, 0, 0]), true));

        Assert.Equal(0, codecs.Calls);
        Assert.Equal(0, decoder.DecodedBytes);
    }

    [Fact]
    public async Task ManyLargeTextures_AreDecodedAFewAtATime_WithinTheWorkingMemory()
    {
        // 8192 × 4096 needs half of the working memory: 16 of them started together are decoded in pairs at most.
        var codecs = new CountingCodecs { Delay = TimeSpan.FromMilliseconds(20) };
        var decoder = new TextureDecoder(codecs, NullLogger.Instance, SceneBudget.Default with { MaxDecodedTextureBytes = 1L << 40 });

        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => decoder.Start(Encoded("t" + i, Png(8192, 4096)), false)));

        Assert.Equal(16, codecs.Calls);
        Assert.InRange(codecs.Peak, 1, 2);
    }

    [Fact]
    public async Task Budget_IsReservedFirst_ReducesTextures_AndIsGivenBack()
    {
        var full = MipBytes(1024);
        var decoder = new TextureDecoder(new CountingCodecs(), NullLogger.Instance, SceneBudget.Default with { MaxDecodedTextureBytes = full + (full / 2) });

        var first = await decoder.Start(Encoded("a", Png(1024, 1024)), true);
        var second = await decoder.Start(Encoded("b", Png(1024, 1024)), true);

        Assert.Equal((1024, 1024, 11), (first!.Width, first.Height, first.Mips.Count));
        Assert.Equal((512, 512, 10), (second!.Width, second.Height, second.Mips.Count));
        Assert.Equal(first.ByteSize + second.ByteSize, decoder.DecodedBytes);

        decoder.Retain(new HashSet<(string, bool)> { ("a", true) });
        Assert.Equal(first.ByteSize, decoder.DecodedBytes);
    }

    [Fact]
    public async Task OutOfMemory_AndBrokenFiles_SkipTheTextureOnly()
    {
        var decoder = new TextureDecoder(new CountingCodecs { Failure = new OutOfMemoryException() }, NullLogger.Instance);

        Assert.Null(await decoder.Start(Encoded("oom", Png(64, 64)), true));

        Assert.Equal(0, decoder.DecodedBytes);
    }

    [Theory]
    [InlineData(PixelFormatKind.Bgra8Straight)]
    [InlineData(PixelFormatKind.Bgra8Premultiplied)]
    [InlineData(PixelFormatKind.Gray8)]
    public void Convert_KeepsCodeValues_AndAveragesLightInTheMips(PixelFormatKind format)
    {
        var frame = ImageFrameBuffer.Create(4, 2, format);
        for (var x = 0; x < 4; x++)
        {
            // Columns black, white, black, white (opaque).
            frame.GetRow(0).Slice(x * frame.Format.BytesPerPixel(), frame.Format.BytesPerPixel()).Fill((byte)(x % 2 * 255));
            frame.GetRow(1).Slice(x * frame.Format.BytesPerPixel(), frame.Format.BytesPerPixel()).Fill((byte)(x % 2 * 255));
            if (format != PixelFormatKind.Gray8)
            {
                frame.GetRow(0)[(x * 4) + 3] = frame.GetRow(1)[(x * 4) + 3] = 255;
            }
        }

        var decoder = new TextureDecoder(null, NullLogger.Instance);
        var srgb = decoder.Convert(frame, srgb: true, hasAlpha: false);
        var raw = decoder.Convert(frame, srgb: false, hasAlpha: false);

        Assert.Equal((Format.R8G8B8A8_UNorm_SRgb, Format.R8G8B8A8_UNorm), (srgb.Format, raw.Format));
        Assert.Equal([32, 8, 4], srgb.Mips.Select(m => m.Length));
        Assert.Equal(srgb.Mips[0], raw.Mips[0]);
        Assert.Equal([0, 0, 0, 255, 255, 255, 255, 255], srgb.Mips[0][..8]);
        Assert.Equal(188, srgb.Mips[1][0]); // linear 0.5
        Assert.Equal(128, raw.Mips[1][0]);
        Assert.Equal(255, raw.Mips[2][3]);
    }

    private static long MipBytes(int size)
    {
        long total = 0;
        for (; size > 0; size /= 2)
        {
            total += (long)size * size * 4;
        }

        return total;
    }

    private static SceneTexture Encoded(string key, byte[] bytes) => new(key, key, () => bytes);

    private static byte[] Png(uint width, uint height, byte depth = 8)
    {
        var data = new byte[33];
        ((ReadOnlySpan<byte>)[0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, (byte)'I', (byte)'H', (byte)'D', (byte)'R']).CopyTo(data);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(16), width);
        BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(20), height);
        data[24] = depth;
        data[25] = 6;
        return data;
    }

    private static byte[] Exr(int xMin, int yMin, int xMax, int yMax)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(20000630);
        writer.Write(2);
        writer.Write("compression\0compression\0"u8);
        writer.Write(1);
        writer.Write((byte)0);
        writer.Write("dataWindow\0box2i\0"u8);
        writer.Write(16);
        writer.Write(xMin);
        writer.Write(yMin);
        writer.Write(xMax);
        writer.Write(yMax);
        writer.Write((byte)0);
        return stream.ToArray();
    }

    private static byte[] Tiff(params (int Width, int Height)[] pages)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write("II*\0"u8);
        writer.Write(8);
        for (var i = 0; i < pages.Length; i++)
        {
            writer.Write((ushort)2);
            foreach (var (tag, value) in new[] { (256, pages[i].Width), (257, pages[i].Height) })
            {
                writer.Write((ushort)tag);
                writer.Write((ushort)4);
                writer.Write(1);
                writer.Write(value);
            }

            writer.Write(i + 1 < pages.Length ? (int)stream.Position + 4 : 0);
        }

        return stream.ToArray();
    }

    /// <summary>Returns a frame of the size in the PNG header and records how many decodes overlap (large frames are faked small).</summary>
    private sealed class CountingCodecs : IImageCodecRegistry
    {
        private static readonly ImageFormatDescriptor s_png = new("png", "PNG", [".png"], CodecTier.Standard, true, false, true, false, false, [8], false);
        private int _calls;
        private int _running;
        private int _peak;

        public TimeSpan Delay { get; init; }

        public Exception? Failure { get; init; }

        public int Calls => _calls;

        public int Peak => _peak;

        public IReadOnlyList<ImageFormatDescriptor> Formats => [s_png];

        public ImageFormatDescriptor? FindByExtension(string extension) => s_png;

        public ImageFormatDescriptor? Sniff(ReadOnlySpan<byte> header) => s_png;

        public async Task<DecodedImage> DecodeAsync(Stream stream, string? formatHint, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            var running = Interlocked.Increment(ref _running);
            InterlockedMax(ref _peak, running);
            try
            {
                if (Failure is not null)
                {
                    throw Failure;
                }

                await Task.Delay(Delay, ct);
                var data = new byte[33];
                await stream.ReadExactlyAsync(data, ct);
                var width = Math.Min(1024, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(16)));
                var height = Math.Min(1024, BinaryPrimitives.ReadInt32BigEndian(data.AsSpan(20)));
                return new DecodedImage([ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Straight)], s_png, ExifOrientation.Normal, true, false, 1.0, ColorProfileInfo.Srgb);
            }
            finally
            {
                Interlocked.Decrement(ref _running);
            }
        }

        public Task EncodeAsync(IReadOnlyList<ImageFrameBuffer> frames, Stream output, ImageEncodeOptions options, CancellationToken ct) => throw new NotSupportedException();

        private static void InterlockedMax(ref int target, int value)
        {
            for (var current = Volatile.Read(ref target); current < value;)
            {
                var seen = Interlocked.CompareExchange(ref target, value, current);
                if (seen == current)
                {
                    return;
                }

                current = seen;
            }
        }
    }
}
