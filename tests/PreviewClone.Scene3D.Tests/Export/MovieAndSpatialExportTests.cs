using System.Numerics;
using System.Text;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Rendering;
using PreviewClone.Rendering3D;
using PreviewClone.Scene3D.Export;
using PreviewClone.Scene3D.Export.Heif;
using PreviewClone.Scene3D.Export.MediaFoundation;
using Windows.Win32;

namespace PreviewClone.Scene3D.Tests.Export;

/// <summary>Movie (MP4/MOV through Media Foundation), spatial HEIC and real-renderer exports (M4-DESIGN §9).</summary>
public sealed class MovieAndSpatialExportTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static void RequireEncoder(Guid subtype, string what)
    {
        if (MediaFoundationCodecs.FindVideoEncoders(subtype).Count == 0)
        {
            Assert.Skip($"No Media Foundation {what} encoder on this machine.");
        }
    }

    [Fact]
    public async Task Mp4Export_ReadsBackThroughMediaFoundation_WithFrameCountSizeAndColours()
    {
        RequireEncoder(MfNative.MFVideoFormat_H264, "H.264");
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var factory = new FakeRendererFactory();
        var service = ExportTestSupport.CreateService(factory, engine);
        var output = temp.File("clip.mp4");

        // Stage: 0…10 at 10 time codes per second = 1 s; at the stage rate that is 11 frames.
        var result = await service.ExportMovieAsync(session, output, new Scene3DMovieExportOptions(Scene3DMovieContainer.Mp4, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 160, 120)), null, Ct);

        Assert.Equal(11, result.FrameCount);
        Assert.False(string.IsNullOrWhiteSpace(result.EncoderName));
        Assert.NotEqual(QuickTimeBranding.Brand, QuickTimeBranding.ReadMajorBrand(output));
        var probe = MediaFoundationVideoReader.Probe(output, decodeFrames: 1);
        Assert.True(probe.IsH264);
        Assert.Equal((160, 120, 11), (probe.Width, probe.Height, probe.FrameCount));
        Assert.Equal(10, probe.FramesPerSecond, 1);
        var first = probe.DecodedFrames[0];
        ExportTestSupport.AssertColor(first, 80, 20, FakeRenderer.TopColor(factory.Created[0].Requests[0]), 16);
        ExportTestSupport.AssertColor(first, 80, 100, FakeRenderer.Bottom, 16);
    }

    [Fact]
    public async Task MovExport_IsQuickTimeBranded_AndMediaFoundationReadsTheSameStream()
    {
        RequireEncoder(MfNative.MFVideoFormat_H264, "H.264");
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var service = ExportTestSupport.CreateService(new FakeRendererFactory(), engine);
        var output = temp.File("clip.mov");
        var options = new Scene3DMovieExportOptions(Scene3DMovieContainer.Mov, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 128, 96))
        {
            StartTimeCode = 0,
            EndTimeCode = 5,
            FramesPerSecond = 24,
        };

        var result = await service.ExportMovieAsync(session, output, options, null, Ct);

        // 0…5 time codes = 0.5 s at 24 fps → floor(12) + 1 frames.
        Assert.Equal(13, result.FrameCount);
        Assert.Equal(QuickTimeBranding.Brand, QuickTimeBranding.ReadMajorBrand(output));
        var probe = MediaFoundationVideoReader.Probe(output, decodeFrames: 1);
        Assert.True(probe.IsH264);
        Assert.Equal((128, 96, 13), (probe.Width, probe.Height, probe.FrameCount));
        Assert.Equal(24, probe.FramesPerSecond, 1);
        Assert.Single(probe.DecodedFrames);
    }

    [Fact]
    public async Task MovieExport_OddSizeIsMadeEven_AndCancellationLeavesNoFile()
    {
        RequireEncoder(MfNative.MFVideoFormat_H264, "H.264");
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var factory = new FakeRendererFactory
        {
            OnCreate = r => r.BeforeRender = (request, _) =>
            {
                if (r.Requests.Count == 3)
                {
                    cts.Cancel();
                }

                return Task.CompletedTask;
            },
        };
        var service = ExportTestSupport.CreateService(factory, engine);
        var options = new Scene3DMovieExportOptions(Scene3DMovieContainer.Mp4, new Scene3DRenderSettings(ExportTestSupport.FrontCamera(), 101, 77));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.ExportMovieAsync(session, temp.File("m/cancel.mp4"), options, null, cts.Token));

        Assert.Empty(Directory.GetFiles(temp.File("m")));
        Assert.Equal(101, factory.Created[0].Requests[0].Width);
        Assert.True(factory.Created[0].IsDisposed);
    }

    [Fact]
    public async Task SpatialPhoto_WritesAStereoHeif_WithTheDocumentedBoxesAndXmp_AndBothEyesDecode()
    {
        RequireEncoder(MfNative.MFVideoFormat_HEVC, "HEVC");
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var factory = new FakeRendererFactory();
        var service = ExportTestSupport.CreateService(factory, engine);
        Assert.True(service.GetAvailability(Scene3DExportTarget.SpatialPhoto, session).IsAvailable);
        var render = Scene3DRenderSettings.FromSceneCamera(session.Snapshot, "/World/Stereo", session.TimeCode);
        var output = temp.File("spatial.heic");

        var result = await service.ExportSpatialPhotoAsync(session, output, new Scene3DSpatialPhotoExportOptions(render), null, Ct);

        // Eyes: left first, half the IPD (63 mm at 0.01 m/unit = 6.3 units) apart along the camera's right axis.
        var requests = factory.Created[0].Requests;
        Assert.Equal(2, requests.Count);
        Assert.Equal((128, 96), (requests[0].Width, requests[0].Height));
        Assert.Equal(-6.3f, requests[0].Camera.Position.X - requests[1].Camera.Position.X, 3);
        Assert.NotEqual(FakeRenderer.TopColor(requests[0]), FakeRenderer.TopColor(requests[1]));

        var bytes = await File.ReadAllBytesAsync(output, Ct);
        var heif = HeifFileReader.Read(bytes);
        Assert.Equal("heic", heif.MajorBrand);
        Assert.Equal(["mif1", "heic"], heif.CompatibleBrands);
        Assert.Equal("pict", heif.Handler);
        Assert.Equal(HeifStereoWriter.LeftItemId, heif.PrimaryItemId);
        Assert.Equal(["hvc1", "hvc1", "mime"], heif.Items.Select(i => i.Type).ToArray());
        var ster = Assert.Single(heif.Groups);
        Assert.Equal("ster", ster.Type);
        Assert.Equal([HeifStereoWriter.LeftItemId, HeifStereoWriter.RightItemId], ster.EntityIds);
        Assert.Contains(heif.References, r => r.Type == "cdsc" && r.From == HeifStereoWriter.XmpItemId);
        foreach (var id in new[] { HeifStereoWriter.LeftItemId, HeifStereoWriter.RightItemId })
        {
            Assert.NotNull(heif.GetProperty(id, "hvcC"));
            var ispe = heif.GetProperty(id, "ispe")!;
            Assert.Equal((128u, 96u), (IsoBmff.U32(ispe.Payload, 4), IsoBmff.U32(ispe.Payload, 8)));
            Assert.Equal("nclx", Encoding.ASCII.GetString(heif.GetProperty(id, "colr")!.Payload, 0, 4));
            Assert.NotNull(heif.GetProperty(id, "pixi"));
            Assert.True(heif.Associations[id][0].Essential);
        }

        var xmp = Encoding.UTF8.GetString(heif.ReadItemData(bytes, HeifStereoWriter.XmpItemId));
        Assert.Contains(SpatialPhotoMetadata.Namespace, xmp, StringComparison.Ordinal);
        Assert.Contains("previewClone:BaselineMeters=\"0.063\"", xmp, StringComparison.Ordinal);
        Assert.Contains("previewClone:CameraPath=\"/World/Stereo\"", xmp, StringComparison.Ordinal);
        Assert.DoesNotContain("apple", Encoding.ASCII.GetString(bytes), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(2, result.FrameCount);

        if (!HevcFrameDecoder.IsAvailable(out var reason))
        {
            Assert.Skip("Structure verified; decoding skipped: " + reason);
        }

        for (var eye = 0; eye < 2; eye++)
        {
            var id = eye == 0 ? HeifStereoWriter.LeftItemId : HeifStereoWriter.RightItemId;
            var configuration = HevcDecoderConfiguration.Parse(heif.GetProperty(id, "hvcC")!.Payload);
            var decoded = HevcFrameDecoder.Decode(configuration, heif.ReadItemData(bytes, id), 128, 96);
            ExportTestSupport.AssertColor(decoded, 64, 20, FakeRenderer.TopColor(requests[eye]), 20);
            ExportTestSupport.AssertColor(decoded, 64, 76, FakeRenderer.Bottom, 20);
        }
    }

    [Fact]
    public async Task SpatialPhoto_FromAStandardCamera_IsRefused_AndAvailabilityExplainsWhy()
    {
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp, ExportTestSupport.SceneUsda.Replace("custom bool previewClone:immersive = true", "custom bool previewClone:immersive = false", StringComparison.Ordinal));
        using var _ = engine;
        await using var __ = document;
        var service = ExportTestSupport.CreateService(new FakeRendererFactory(), engine);
        var render = Scene3DRenderSettings.FromSceneCamera(session.Snapshot, "/World/Cam", session.TimeCode);

        var availability = service.GetAvailability(Scene3DExportTarget.SpatialPhoto, session);

        Assert.False(availability.IsAvailable);
        Assert.Contains(MediaFoundationCodecs.FindVideoEncoders(MfNative.MFVideoFormat_HEVC).Count == 0 ? "HEVC encoder" : "Immersive camera", availability.Reason, StringComparison.Ordinal);
        await Assert.ThrowsAnyAsync<Exception>(() => service.ExportSpatialPhotoAsync(session, temp.File("x.heic"), new Scene3DSpatialPhotoExportOptions(render), null, Ct));
        Assert.False(File.Exists(temp.File("x.heic")));
    }

    [Fact]
    public void HeifWriter_RoundTripsThroughTheReader_AndMovesInBandParameterSetsIntoHvcC()
    {
        // A synthetic configuration with only a VPS; the "sample" carries an AUD, SPS, PPS and a slice in-band.
        byte[] vps = [0x40, 0x01, 0x0C], sps = [0x42, 0x01, 0x01], pps = [0x44, 0x01, 0xC1], aud = [0x46, 0x01, 0x50], slice = [0x26, 0x01, 0xAF, 0x09];
        var hvcc = new List<byte> { 1, 0x01, 0x60, 0, 0, 0, 0x90, 0, 0, 0, 0, 0, 0x5D, 0xF0, 0, 0xFC, 0xFD, 0xF8, 0xF8, 0, 0, 0x0F, 1, 0xA0, 0, 1, 0, 3 };
        hvcc.AddRange(vps);
        var configuration = HevcDecoderConfiguration.Parse(hvcc.ToArray());
        var sample = new List<byte>();
        foreach (var unit in new[] { aud, sps, pps, slice })
        {
            sample.AddRange([0, 0, 0, (byte)unit.Length]);
            sample.AddRange(unit);
        }

        var (prepared, data) = configuration.PrepareImageItem(sample.ToArray());

        Assert.Equal([0, 0, 0, 4, .. slice], data);
        Assert.Equal(sps, Assert.Single(prepared.GetUnits(HevcDecoderConfiguration.SpsType)));
        Assert.Equal(pps, Assert.Single(prepared.GetUnits(HevcDecoderConfiguration.PpsType)));
        var reparsed = HevcDecoderConfiguration.Parse(prepared.ToBytes());
        Assert.Equal(4, reparsed.LengthSize);
        Assert.Equal([0, 0, 0, 1, .. vps, 0, 0, 0, 1, .. sps, 0, 0, 0, 1, .. pps, 0, 0, 0, 1, .. slice], reparsed.ToAnnexB(data));

        var item = new HeifCodedImage(prepared, data);
        var xmp = new SpatialPhotoMetadata(64, 32, 0.063, 1.2, 60, 33, 55.4, 30, 34, 16, "/Cam").ToXmp();
        var file = HeifStereoWriter.Write(item, item with { Data = [0, 0, 0, 1, 0x26] }, 64, 32, xmp);
        var heif = HeifFileReader.Read(file);

        Assert.Equal(data, heif.ReadItemData(file, HeifStereoWriter.LeftItemId));
        Assert.Equal([0, 0, 0, 1, 0x26], heif.ReadItemData(file, HeifStereoWriter.RightItemId));
        Assert.Equal(xmp, heif.ReadItemData(file, HeifStereoWriter.XmpItemId));
        Assert.Equal("application/rdf+xml", heif.Items[2].ContentType);
        Assert.Equal(HeifStereoWriter.StereoGroupId, heif.Groups[0].GroupId);
    }

    [Fact]
    public void IsoBmffParsers_RejectTruncatedAndGarbledInput()
    {
        var item = new HeifCodedImage(HevcDecoderConfiguration.Parse([1, 0x01, 0x60, 0, 0, 0, 0x90, 0, 0, 0, 0, 0, 0x5D, 0xF0, 0, 0xFC, 0xFD, 0xF8, 0xF8, 0, 0, 0x0F, 0]), [0, 0, 0, 1, 0x26]);
        var file = HeifStereoWriter.Write(item, item, 16, 16, [(byte)'x']);
        var random = new Random(1234);
        var rejected = 0;
        for (var i = 0; i < 300; i++)
        {
            var mutated = (byte[])file.Clone();
            if (i % 3 == 0)
            {
                Array.Resize(ref mutated, random.Next(0, file.Length));
            }
            else
            {
                for (var j = 0; j < 4; j++)
                {
                    mutated[random.Next(mutated.Length)] = (byte)random.Next(256);
                }
            }

            try
            {
                var heif = HeifFileReader.Read(mutated);
                foreach (var location in heif.Locations.Keys)
                {
                    _ = heif.ReadItemData(mutated, location);
                }
            }
            catch (InvalidDataException)
            {
                rejected++;
            }
        }

        Assert.True(rejected > 50, $"Only {rejected} of 300 mutations were rejected.");
        Assert.Throws<InvalidDataException>(() => Mp4HevcExtractor.Extract([0, 0, 0, 8, (byte)'f', (byte)'r', (byte)'e', (byte)'e']));
        Assert.Throws<InvalidDataException>(() => HevcDecoderConfiguration.Parse([1, 2, 3]));
    }

    [Fact]
    public void Nv12Conversion_RoundTripsColoursWithinLimitedRangePrecision()
    {
        var frame = ImageFrameBuffer.Create(8, 4, PixelFormatKind.Bgra8Straight);
        (byte R, byte G, byte B)[] colours = [(255, 0, 0), (0, 255, 0), (0, 0, 255), (128, 128, 128)];
        for (var y = 0; y < 4; y++)
        {
            for (var x = 0; x < 8; x++)
            {
                var c = colours[x / 2];
                frame.GetPixel(x, y)[0] = c.B;
                frame.GetPixel(x, y)[1] = c.G;
                frame.GetPixel(x, y)[2] = c.R;
                frame.GetPixel(x, y)[3] = 255;
            }
        }

        var nv12 = new byte[Nv12Converter.GetSize(8, 4)];
        Nv12Converter.FromBgra(frame, 8, 4, nv12);
        var back = Nv12Converter.ToBgra(nv12, 8, 32, 8, 4);

        for (var i = 0; i < colours.Length; i++)
        {
            ExportTestSupport.AssertColor(back, i * 2, 1, colours[i], 3);
        }

        Assert.InRange(nv12[6], 125, 127); // grey 128: Y = 16 + 128 × 219 / 255 ≈ 126 (limited range)
        Assert.InRange(nv12[(8 * 4) + 6], 127, 129); // grey has neutral chroma
    }

    [Fact]
    public async Task PngExport_WithTheRealD3D12RendererOnWarp_DrawsTheScene()
    {
        D3D12DeviceProvider provider;
        try
        {
            provider = new D3D12DeviceProvider(new D3D12DeviceOptions { ForceWarp = true });
            GC.KeepAlive(provider.SharedDevice);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Assert.Skip("Direct3D 12 on WARP is not available: " + ex.Message);
            return;
        }

        using var ___ = provider;
        using var temp = new TempDirectory();
        var (engine, document, session) = await ExportTestSupport.OpenSceneAsync(temp);
        using var _ = engine;
        await using var __ = document;
        var service = new Scene3DExportService(new D3D12Scene3DRendererFactory(provider, ExportTestSupport.Codecs), ExportTestSupport.Codecs, null, engine);
        var render = Scene3DRenderSettings.FromSceneCamera(session.Snapshot, "/World/Cam", 5) with { Width = 96, Height = 64 };
        var output = temp.File("warp.png");

        await service.ExportImageAsync(session, output, new Scene3DImageExportOptions(WellKnownFormatIds.Png, render), null, Ct);

        await using var stream = File.OpenRead(output);
        var frame = ExportTestSupport.ToBgra((await ExportTestSupport.Codecs.DecodeAsync(stream, null, Ct)).Frames[0]);
        Assert.Equal((96, 64), (frame.Width, frame.Height));
        var centre = frame.GetPixel(48, 32).ToArray();
        var corner = frame.GetPixel(2, 2).ToArray();
        var difference = Enumerable.Range(0, 3).Max(i => Math.Abs(centre[i] - corner[i]));
        Assert.True(difference > 8, $"The box at the centre ({string.Join(",", centre)}) must differ from the environment in the corner ({string.Join(",", corner)}).");
    }
}
