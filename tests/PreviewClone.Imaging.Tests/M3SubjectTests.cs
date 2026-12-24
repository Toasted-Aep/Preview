using System.Buffers.Binary;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Color;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Imaging.Commands;
using PreviewClone.Imaging.Subject;
using PreviewClone.Imaging.Tests.TestSupport;
using PreviewClone.Imaging.Transforms;

namespace PreviewClone.Imaging.Tests;

/// <summary>Milestone 3: Remove Background (mask → alpha, undo, guardrail, HDR, gain map) and Copy Subject.</summary>
public sealed class M3SubjectTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static PreviewDocument CreateDocument(string formatId, ImageFrameBuffer frame)
        => new(new ImageDocState([frame]) { SourceFormatId = formatId }, null);

    private static ImageEditService CreateEditService() => new(new ImageTransformService(), new AlphaGuardrail(Fixtures.Registry));

    /// <summary>A mask keeping the left half (x &lt; width / 2), with one 50 % column at the boundary.</summary>
    private static AlphaMask LeftHalf(int width, int height)
    {
        var alpha = new byte[width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                alpha[(y * width) + x] = x < (width / 2) - 1 ? (byte)255 : x == (width / 2) - 1 ? (byte)128 : (byte)0;
            }
        }

        return new AlphaMask(width, height, alpha, VisionTier.CpuFallback);
    }

    [Fact]
    public async Task Remove_background_applies_premultiplied_alpha_and_undo_restores_exact_pixels()
    {
        var frame = Fixtures.Gradient(12, 8);
        await using var document = CreateDocument(WellKnownFormatIds.Png, frame);
        var state = document.GetPayload<ImageDocState>();
        var original = frame.Clone();

        var result = CreateEditService().CreateRemoveBackground(document, LeftHalf(12, 8));
        Assert.False(result.RequiresConversionToPng);
        await document.UndoStack.ExecuteAsync(result.Command!, Ct);

        var edited = state.Frames[0];
        Assert.Equal(PixelFormatKind.Bgra8Premultiplied, edited.Format);
        Assert.True(state.SourceHasAlpha);
        Assert.Equal(255, Fixtures.Pixel(edited, 1, 3).A);
        Assert.Equal(Fixtures.Pixel(original, 1, 3), Fixtures.Pixel(edited, 1, 3));
        Assert.Equal((0, 0, 0, 0), Fixtures.Pixel(edited, 10, 3));

        // The half-covered column is premultiplied: every channel is at most its alpha.
        var half = Fixtures.Pixel(edited, 5, 3);
        Assert.InRange(half.A, 127, 129);
        Assert.True(half.B <= half.A && half.G <= half.A && half.R <= half.A);

        await document.UndoStack.UndoAsync(Ct);
        Assert.Same(frame, state.Frames[0]);
        Assert.True(original.ContentEquals(state.Frames[0]));
        Assert.Equal("Remove Background", result.Command!.Description);
    }

    [Fact]
    public void Apply_mask_reestimates_soft_edge_colours_so_the_old_background_does_not_fringe()
    {
        // A teal disc composited over light grey with an 8 px soft edge; the mask is that same coverage.
        const int Width = 200, Height = 150;
        (int B, int G, int R) fg = (128, 120, 16), bg = (215, 215, 215);
        var frame = ImageFrameBuffer.Create(Width, Height, PixelFormatKind.Bgra8Premultiplied);
        var alpha = new byte[Width * Height];
        for (var y = 0; y < Height; y++)
        {
            var row = frame.GetRow(y);
            for (var x = 0; x < Width; x++)
            {
                var coverage = Math.Clamp(((45 - Math.Sqrt(((x - 100.0) * (x - 100.0)) + ((y - 75.0) * (y - 75.0)))) / 8) + 0.5, 0, 1);
                alpha[(y * Width) + x] = (byte)Math.Round(coverage * 255);
                row[x * 4] = (byte)Math.Round((coverage * fg.B) + ((1 - coverage) * bg.B));
                row[(x * 4) + 1] = (byte)Math.Round((coverage * fg.G) + ((1 - coverage) * bg.G));
                row[(x * 4) + 2] = (byte)Math.Round((coverage * fg.R) + ((1 - coverage) * bg.R));
                row[(x * 4) + 3] = 255;
            }
        }

        var result = SubjectCutout.ApplyMask(frame, new AlphaMask(Width, Height, alpha, VisionTier.CpuFallback));

        double estimated = 0, naive = 0;
        var count = 0;
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var m = alpha[(y * Width) + x];
                if (m is < 64 or 255)
                {
                    continue;
                }

                var px = Fixtures.Pixel(result, x, y);
                var source = Fixtures.Pixel(frame, x, y);
                Assert.Equal(m, px.A);
                Assert.True(px.B <= px.A && px.G <= px.A && px.R <= px.A);
                estimated += (Math.Abs((px.B * 255.0 / px.A) - fg.B) + Math.Abs((px.G * 255.0 / px.A) - fg.G) + Math.Abs((px.R * 255.0 / px.A) - fg.R)) / 3;
                naive += (Math.Abs(source.B - fg.B) + Math.Abs(source.G - fg.G) + Math.Abs(source.R - fg.R)) / 3.0;
                count++;
            }
        }

        Assert.True(count > 200, $"only {count} soft-edge pixels");
        Assert.True(naive / count > 30, $"fixture edge is not contaminated ({naive / count:F1})");
        Assert.True(estimated / count < 12, $"soft-edge colour error {estimated / count:F1} (unestimated {naive / count:F1})");

        // Fully covered and fully cleared pixels are untouched by the estimate.
        Assert.Equal(Fixtures.Pixel(frame, 100, 75), Fixtures.Pixel(result, 100, 75));
        Assert.Equal((0, 0, 0, 0), Fixtures.Pixel(result, 2, 2));
    }

    [Fact]
    public async Task Remove_background_on_jpeg_needs_the_callers_convert_decision_and_is_one_undo_step()
    {
        await using var document = CreateDocument(WellKnownFormatIds.Jpeg, Fixtures.Gradient(12, 8));
        var state = document.GetPayload<ImageDocState>();
        var service = CreateEditService();

        var blocked = service.CreateRemoveBackground(document, LeftHalf(12, 8));
        Assert.True(blocked.RequiresConversionToPng);
        Assert.Null(blocked.Command);
        Assert.False(document.CanUndo);

        var converted = service.CreateRemoveBackground(document, LeftHalf(12, 8), convertToPngIfRequired: true);
        await document.UndoStack.ExecuteAsync(converted.Command!, Ct);
        Assert.Equal(WellKnownFormatIds.Png, state.SourceFormatId);
        Assert.Equal(0, Fixtures.Pixel(state.Frames[0], 11, 0).A);

        await document.UndoStack.UndoAsync(Ct);
        Assert.Equal(WellKnownFormatIds.Jpeg, state.SourceFormatId);
        Assert.False(state.SourceHasAlpha);
        Assert.False(document.CanUndo);
    }

    [Fact]
    public async Task Remove_background_keeps_fp16_for_hdr_frames_and_scales_every_channel()
    {
        var frame = ImageFrameBuffer.Create(4, 2, PixelFormatKind.Rgba16Float);
        for (var y = 0; y < 2; y++)
        {
            var row = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, Half>(frame.GetRow(y));
            for (var x = 0; x < 4; x++)
            {
                row[(x * 4) + 0] = (Half)4.0f; // HDR red (4x SDR white)
                row[(x * 4) + 1] = (Half)0.5f;
                row[(x * 4) + 2] = (Half)0.25f;
                row[(x * 4) + 3] = (Half)1.0f;
            }
        }

        await using var document = CreateDocument(WellKnownFormatIds.Tiff, frame);
        var state = document.GetPayload<ImageDocState>();
        state.IsHdrContent = true;
        state.PeakHeadroom = 4;
        var mask = new AlphaMask(4, 2, [255, 128, 0, 0, 255, 128, 0, 0], VisionTier.CpuFallback);

        await document.UndoStack.ExecuteAsync(CreateEditService().CreateRemoveBackground(document, mask).Command!, Ct);

        var edited = state.Frames[0];
        Assert.Equal(PixelFormatKind.Rgba16Float, edited.Format);
        var px = Fixtures.PixelLinear(edited, 1, 0);
        Assert.Equal(4.0f * 128 / 255, px.R, 2);
        Assert.Equal(128 / 255f, px.A, 2);
        Assert.Equal(4.0f, Fixtures.PixelLinear(edited, 0, 1).R, 3);
        Assert.Equal(0f, Fixtures.PixelLinear(edited, 3, 1).A);
        Assert.True(state.IsHdrContent);
        Assert.Equal(4, state.PeakHeadroom);
    }

    [Fact]
    public async Task Remove_background_drops_the_gain_map_and_undo_brings_it_back()
    {
        await using var document = CreateDocument(WellKnownFormatIds.Png, Fixtures.Gradient(8, 8));
        var state = document.GetPayload<ImageDocState>();
        var gainMap = new GainMapImage(ImageFrameBuffer.Create(4, 4, PixelFormatKind.Gray8), new GainMapMetadata(new GainMapChannel(0, 2, 1.0, 0.015625, 0.015625), 0, 2));
        state.GainMap = gainMap;
        state.IsHdrContent = true;
        state.PeakHeadroom = 3;

        await document.UndoStack.ExecuteAsync(CreateEditService().CreateRemoveBackground(document, LeftHalf(8, 8)).Command!, Ct);
        Assert.Null(state.GainMap);
        Assert.False(state.IsHdrContent);
        Assert.Equal(1, state.PeakHeadroom);

        await document.UndoStack.UndoAsync(Ct);
        Assert.Same(gainMap, state.GainMap);
        Assert.True(state.IsHdrContent);
        Assert.Equal(3, state.PeakHeadroom);
    }

    [Fact]
    public async Task Remove_background_async_runs_the_vision_service_only_after_the_guardrail()
    {
        var vision = new FakeVision(LeftHalf(12, 8));
        await using var jpeg = CreateDocument(WellKnownFormatIds.Jpeg, Fixtures.Gradient(12, 8));
        var service = CreateEditService();

        var blocked = await service.CreateRemoveBackgroundAsync(jpeg, vision, ct: Ct);
        Assert.True(blocked.RequiresConversionToPng);
        Assert.Equal(0, vision.ForegroundCalls);

        await using var png = CreateDocument(WellKnownFormatIds.Png, Fixtures.Gradient(24, 16));
        var allowed = await service.CreateRemoveBackgroundAsync(png, vision, ct: Ct);
        Assert.Equal(1, vision.ForegroundCalls);
        await png.UndoStack.ExecuteAsync(allowed.Command!, Ct);

        // The 12 x 8 mask was resampled to the 24 x 16 frame.
        var frame = png.GetPayload<ImageDocState>().Frames[0];
        Assert.Equal(255, Fixtures.Pixel(frame, 2, 8).A);
        Assert.Equal(0, Fixtures.Pixel(frame, 22, 8).A);
    }

    [Fact]
    public async Task Copy_subject_produces_a_cropped_png_with_alpha_and_both_dibs()
    {
        var frame = Fixtures.Gradient(20, 10);
        var alpha = new byte[20 * 10];
        for (var y = 2; y < 8; y++)
        {
            for (var x = 4; x < 12; x++)
            {
                alpha[(y * 20) + x] = (byte)(x == 4 ? 100 : 255);
            }
        }

        var vision = new FakeVision(new AlphaMask(20, 10, alpha, VisionTier.CpuFallback));
        var data = await SubjectCutout.CopySubjectAsync(vision, frame, new PointD(8, 5), Fixtures.Registry, Ct);

        Assert.Equal(1, vision.ObjectCalls);
        Assert.Equal(new PointD(8, 5), vision.LastPrompt!.Points[0]);
        Assert.Equal(new PixelRect(4, 2, 8, 6), data.SourceBounds);

        var decoded = await Fixtures.DecodeAsync(data.Png, "png");
        var png = decoded.Frames[0];
        Assert.Equal((8, 6), (png.Width, png.Height));
        Assert.True(Fixtures.Pixel(png, 0, 0).A is > 90 and < 110);
        Assert.Equal(255, Fixtures.Pixel(png, 5, 3).A);

        // CF_DIB: BITMAPINFOHEADER, 32 bpp, bottom-up, opaque over white.
        Assert.Equal(SubjectCutout.BitmapInfoHeaderSize, BinaryPrimitives.ReadInt32LittleEndian(data.Dib));
        Assert.Equal(8, BinaryPrimitives.ReadInt32LittleEndian(data.Dib.AsSpan(4)));
        Assert.Equal(6, BinaryPrimitives.ReadInt32LittleEndian(data.Dib.AsSpan(8)));
        Assert.Equal(32, BinaryPrimitives.ReadUInt16LittleEndian(data.Dib.AsSpan(14)));
        Assert.Equal(40 + (8 * 6 * 4), data.Dib.Length);
        Assert.All(Enumerable.Range(0, 8 * 6), i => Assert.Equal(255, data.Dib[40 + (i * 4) + 3]));

        // CF_DIBV5: BI_BITFIELDS with an alpha mask; the partially covered column keeps its alpha.
        Assert.Equal(SubjectCutout.BitmapV5HeaderSize, BinaryPrimitives.ReadInt32LittleEndian(data.DibV5));
        Assert.Equal(3u, BinaryPrimitives.ReadUInt32LittleEndian(data.DibV5.AsSpan(16)));
        Assert.Equal(0xFF000000u, BinaryPrimitives.ReadUInt32LittleEndian(data.DibV5.AsSpan(52)));
        var bottomLeftAlpha = data.DibV5[SubjectCutout.BitmapV5HeaderSize + 3];
        Assert.InRange(bottomLeftAlpha, 90, 110);
    }

    [Fact]
    public async Task Copy_subject_without_a_point_uses_the_full_foreground_and_rejects_empty_masks()
    {
        var vision = new FakeVision(AlphaMask.Filled(6, 4, 0));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SubjectCutout.CopySubjectAsync(vision, Fixtures.Gradient(6, 4), null, Fixtures.Registry, Ct));
        Assert.Equal(1, vision.ForegroundCalls);
        Assert.Equal(0, vision.ObjectCalls);
    }

    private sealed class FakeVision(AlphaMask mask) : IVisionService
    {
        public int ForegroundCalls { get; private set; }

        public int ObjectCalls { get; private set; }

        public ObjectPrompt? LastPrompt { get; private set; }

        public Task<VisionReadiness> GetReadinessAsync(VisionCapability capability, CancellationToken ct = default)
            => Task.FromResult(new VisionReadiness(capability, VisionTier.CpuFallback, true, null));

        public Task<VisionReadiness> EnsureReadyAsync(VisionCapability capability, IProgress<double>? progress = null, CancellationToken ct = default)
            => GetReadinessAsync(capability, ct);

        public Task<AlphaMask> ExtractForegroundAsync(ImageFrameBuffer image, ForegroundOptions options, CancellationToken ct = default)
        {
            ForegroundCalls++;
            return Task.FromResult(mask);
        }

        public Task<AlphaMask> ExtractObjectAsync(ImageFrameBuffer image, ObjectPrompt prompt, CancellationToken ct = default)
        {
            ObjectCalls++;
            LastPrompt = prompt;
            return Task.FromResult(mask);
        }
    }
}
