using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Scene3D;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Scene3D.Export.Heif;
using PreviewClone.Scene3D.Export.MediaFoundation;
using Windows.Win32;

namespace PreviewClone.Scene3D.Export;

/// <summary>
/// Default <see cref="IScene3DExportService"/> (M4-DESIGN §9). USD goes through the session's native export; rendered
/// targets use an offline renderer from <see cref="IScene3DRendererFactory"/>, the Imaging codecs
/// (<see cref="IImageCodecRegistry"/>), the PDF engine (<see cref="IPdfDocumentFactory"/>) and Media Foundation (H.264/HEVC
/// encoders through <c>IMFSinkWriter</c>; no FFmpeg). Every file is written under a temporary name in the target folder and
/// moved into place when complete, so a failed or cancelled export never leaves a partial file behind.
/// </summary>
public sealed class Scene3DExportService : IScene3DExportService
{
    /// <summary>The reason rendered targets give when no renderer is registered.</summary>
    public const string NoRendererReason = "3D rendering is not available (no 3D renderer is registered).";

    private static readonly string[] s_stillFormats =
    [
        WellKnownFormatIds.Png,
        WellKnownFormatIds.Jpeg,
        WellKnownFormatIds.Heic,
        WellKnownFormatIds.Tiff,
        WellKnownFormatIds.OpenExr,
    ];

    private readonly IScene3DRendererFactory? _renderers;
    private readonly IImageCodecRegistry? _codecs;
    private readonly IPdfDocumentFactory? _pdf;
    private readonly IScene3DEngine? _engine;
    private readonly Scene3DExportServiceOptions _options;
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="Scene3DExportService"/> class.</summary>
    /// <param name="renderers">The renderer factory (rendered targets are unavailable without it).</param>
    /// <param name="codecs">The image codecs (still images and sequences are unavailable without them).</param>
    /// <param name="pdf">The PDF factory (PDF export is unavailable without it).</param>
    /// <param name="engine">The 3D engine (for USD availability), or <see langword="null"/>.</param>
    /// <param name="options">The options, or <see langword="null"/> for <see cref="Scene3DExportServiceOptions.Default"/>.</param>
    /// <param name="logger">Optional logger.</param>
    public Scene3DExportService(
        IScene3DRendererFactory? renderers,
        IImageCodecRegistry? codecs,
        IPdfDocumentFactory? pdf,
        IScene3DEngine? engine = null,
        Scene3DExportServiceOptions? options = null,
        ILogger<Scene3DExportService>? logger = null)
    {
        _renderers = renderers;
        _codecs = codecs;
        _pdf = pdf;
        _engine = engine;
        _options = options ?? Scene3DExportServiceOptions.Default;
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public IReadOnlyList<string> StillImageFormats => s_stillFormats;

    /// <inheritdoc />
    public Scene3DExportAvailability GetAvailability(Scene3DExportTarget target, IScene3DSession? session = null)
    {
        if (target == Scene3DExportTarget.Usd)
        {
            return _engine is { Capabilities.NativeUsdAvailable: false } engine
                ? Scene3DExportAvailability.Unavailable(engine.Capabilities.Reason ?? "USD export needs the x64 3D engine.")
                : Scene3DExportAvailability.Available;
        }

        var renderer = RendererAvailability();
        if (!renderer.IsAvailable)
        {
            return renderer;
        }

        switch (target)
        {
            case Scene3DExportTarget.Image:
            case Scene3DExportTarget.ImageSequence:
                return _codecs is null ? Scene3DExportAvailability.Unavailable("Image encoding is not available (no image codecs are registered).") : Scene3DExportAvailability.Available;
            case Scene3DExportTarget.Movie:
                return MediaFoundationCodecs.FindVideoEncoders(MfNative.MFVideoFormat_H264).Count > 0
                    ? Scene3DExportAvailability.Available
                    : Scene3DExportAvailability.Unavailable("Movie export " + MediaFoundationCodecs.H264EncoderMissingReason + ".");
            case Scene3DExportTarget.Pdf:
                return _pdf is null ? Scene3DExportAvailability.Unavailable("PDF export is not available (the PDF engine is not registered).") : Scene3DExportAvailability.Available;
            case Scene3DExportTarget.SpatialPhoto:
                if (MediaFoundationCodecs.FindVideoEncoders(MfNative.MFVideoFormat_HEVC).Count == 0)
                {
                    return Scene3DExportAvailability.Unavailable("Spatial photo export " + MediaFoundationCodecs.HevcEncoderMissingReason + ".");
                }

                return session is not null && !session.Snapshot.Cameras.Any(static c => c.Kind == CameraKind.Immersive)
                    ? Scene3DExportAvailability.Unavailable("Spatial photo export needs an Immersive camera (add one in the Cameras sidebar).")
                    : Scene3DExportAvailability.Available;
            default:
                throw new ArgumentOutOfRangeException(nameof(target), target, null);
        }
    }

    /// <inheritdoc />
    public Scene3DExportAvailability GetImageFormatAvailability(string formatId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(formatId);
        if (!s_stillFormats.Contains(formatId, StringComparer.Ordinal))
        {
            return Scene3DExportAvailability.Unavailable("3D images export as PNG, JPEG, HEIC, TIFF or OpenEXR.");
        }

        if (_codecs is null)
        {
            return Scene3DExportAvailability.Unavailable("Image encoding is not available (no image codecs are registered).");
        }

        var format = _codecs.Formats.FirstOrDefault(f => string.Equals(f.Id, formatId, StringComparison.Ordinal));
        return format is { CanEncode: true }
            ? Scene3DExportAvailability.Available
            : Scene3DExportAvailability.Unavailable($"{format?.DisplayName ?? formatId.ToUpperInvariant()} encoding is not available on this PC.");
    }

    /// <inheritdoc />
    public string? GetUsdConversionWarning(IScene3DSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        var hasSplats = session is Scene3DSession native ? native.HasGaussianSplats : session.Snapshot.SplatCount > 0;
        var format = session is Scene3DSession typed ? typed.SourceFormat : session.Snapshot.StageInfo.SourceFormat;
        return Scene3DEditPolicy.RequiresNonStandardConversionWarning(format, hasSplats) ? Scene3DEditPolicy.NonStandardSplatConversionWarning : null;
    }

    /// <inheritdoc />
    public async Task<Scene3DExportResult> ExportUsdAsync(IScene3DSession session, string path, UsdExportOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var warnings = new List<string>();
        if (GetUsdConversionWarning(session) is { } warning)
        {
            warnings.Add(warning);
        }

        // Same folder choice as the session's unpack step (the first free "name", "name 2", … next to the file).
        string? folder = null;
        if (options.UnpackToFolder && options.Format == UsdFileFormat.Usdz)
        {
            var directory = Path.GetDirectoryName(full)!;
            var stem = Path.GetFileNameWithoutExtension(full);
            folder = Path.Combine(directory, stem);
            for (var n = 2; Directory.Exists(folder) || File.Exists(folder); n++)
            {
                folder = Path.Combine(directory, $"{stem} {n}");
            }
        }

        await session.ExportUsdAsync(full, options, ct).ConfigureAwait(false);
        if (session is Scene3DSession own)
        {
            warnings.AddRange(own.LastExportWarnings);
        }

        var files = new List<string> { full };
        var bytes = new FileInfo(full).Length;
        if (folder is not null && Directory.Exists(folder))
        {
            files.Add(folder);
            bytes += new DirectoryInfo(folder).EnumerateFiles("*", SearchOption.AllDirectories).Sum(static f => f.Length);
        }

        _logger.LogInformation("Exported USD {Format} to {Path}", options.Format, full);
        return new Scene3DExportResult(full, files, bytes, warnings);
    }

    /// <inheritdoc />
    public async Task<Scene3DExportResult> ExportImageAsync(IScene3DSession session, string path, Scene3DImageExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var full = PrepareOutput(path);
        var warnings = new List<string>();
        var plan = PlanImage(options, warnings);
        await using var context = await CreateContextAsync(session, options.Render).ConfigureAwait(false);
        progress?.Report(new Scene3DExportProgress(0, 1));
        var frame = await context.RenderAsync(options.Render, options.Render.Width, options.Render.Height, options.Render.TimeCode ?? session.TimeCode, plan.PixelFormat, plan.Transparent, null, ct).ConfigureAwait(false);
        await WriteAtomicallyAsync(full, temp => EncodeAsync(frame, temp, options, plan, ct)).ConfigureAwait(false);
        progress?.Report(new Scene3DExportProgress(1, 1));
        return new Scene3DExportResult(full, [full], new FileInfo(full).Length, warnings) { FrameCount = 1 };
    }

    /// <inheritdoc />
    public async Task<Scene3DExportResult> ExportImageSequenceAsync(IScene3DSession session, string path, Scene3DSequenceExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var template = PrepareOutput(path);
        var times = options.GetTimeCodes();
        var files = options.GetFileNames(template);
        ThrowIfSequenceExists(files, options);
        var warnings = new List<string>();
        var image = options.Image;
        var plan = PlanImage(image, warnings);

        // The frames are collected in a new folder next to the sequence (same volume, so placing them is a rename). Nothing
        // outside that folder is touched before the last frame is complete.
        var staging = Path.Combine(Path.GetDirectoryName(template)!, $"~{Path.GetFileNameWithoutExtension(template)}.{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        var keepStaging = false;
        long bytes = 0;
        try
        {
            await using (var context = await CreateContextAsync(session, image.Render).ConfigureAwait(false))
            {
                progress?.Report(new Scene3DExportProgress(0, times.Count));
                for (var i = 0; i < times.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var file = Path.Combine(staging, Path.GetFileName(files[i]));
                    var frame = await context.RenderAsync(image.Render, image.Render.Width, image.Render.Height, times[i], plan.PixelFormat, plan.Transparent, null, ct).ConfigureAwait(false);
                    await EncodeAsync(frame, file, image, plan, ct).ConfigureAwait(false);
                    bytes += new FileInfo(file).Length;
                    progress?.Report(new Scene3DExportProgress(i + 1, times.Count));
                }
            }

            ct.ThrowIfCancellationRequested();
            ThrowIfSequenceExists(files, options);
            PlaceSequence(staging, files, options.OverwriteExisting, ref keepStaging);
        }
        finally
        {
            if (!keepStaging)
            {
                TryDeleteDirectory(staging);
            }
        }

        return new Scene3DExportResult(files[0], files, bytes, warnings) { FrameCount = files.Count };
    }

    private static void ThrowIfSequenceExists(IReadOnlyList<string> files, Scene3DSequenceExportOptions options)
    {
        if (!options.OverwriteExisting && files.Where(Path.Exists).ToArray() is { Length: > 0 } existing)
        {
            throw new Scene3DExportConflictException(existing);
        }
    }

    /// <summary>
    /// Moves the finished frames to their names. A replaced file waits in the staging folder until every frame is in place; a
    /// failure takes the placed frames back and restores the replaced files.
    /// </summary>
    /// <param name="staging">The folder with the finished frames.</param>
    /// <param name="files">The final names.</param>
    /// <param name="overwrite">Whether existing files are replaced.</param>
    /// <param name="keepStaging">Set when a replaced file could not be restored and only exists in the staging folder.</param>
    private static void PlaceSequence(string staging, IReadOnlyList<string> files, bool overwrite, ref bool keepStaging)
    {
        var replaced = Path.Combine(staging, "replaced");
        var undo = new Stack<(string From, string To)>();
        try
        {
            if (overwrite)
            {
                Directory.CreateDirectory(replaced);
            }

            foreach (var file in files)
            {
                var name = Path.GetFileName(file);
                if (overwrite && File.Exists(file))
                {
                    var backup = Path.Combine(replaced, name);
                    File.Move(file, backup);
                    undo.Push((backup, file));
                }

                var frame = Path.Combine(staging, name);
                File.Move(frame, file, overwrite: false);
                undo.Push((file, frame));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            foreach (var (from, to) in undo)
            {
                try
                {
                    File.Move(from, to, overwrite: false);
                }
                catch (Exception restore) when (restore is IOException or UnauthorizedAccessException)
                {
                    keepStaging = true;
                }
            }

            throw keepStaging
                ? new IOException($"The sequence could not be put in place, and some replaced files could not be restored. They are in \"{replaced}\".", ex)
                : new IOException($"The sequence could not be put in place; no file was changed. {ex.Message}", ex);
        }
    }

    /// <inheritdoc />
    public async Task<Scene3DExportResult> ExportMovieAsync(IScene3DSession session, string path, Scene3DMovieExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var full = PrepareOutput(path);
        var warnings = new List<string>();
        var stage = session.Snapshot.StageInfo;
        var timeCodesPerSecond = stage.TimeCodesPerSecond > 0 ? stage.TimeCodesPerSecond : 24.0;
        var start = options.StartTimeCode ?? stage.StartTimeCode;
        var end = options.EndTimeCode ?? Math.Max(stage.EndTimeCode, start);
        if (end < start)
        {
            throw new ArgumentException("The end time code is before the start time code.", nameof(options));
        }

        var fps = options.FramesPerSecond ?? timeCodesPerSecond;
        var frameCount = (long)Math.Floor(((end - start) / timeCodesPerSecond * fps) + 1e-9) + 1;
        if (frameCount > Scene3DMovieExportOptions.MaxFrames)
        {
            throw new ArgumentException($"The movie would have {frameCount:N0} frames; the limit is {Scene3DMovieExportOptions.MaxFrames:N0}.", nameof(options));
        }

        var (width, height) = EvenSize(options.Render, warnings);
        if (options.Render.TransparentBackground)
        {
            warnings.Add("H.264 movies have no transparency; the background is opaque.");
        }

        RequireEncoder(MfNative.MFVideoFormat_H264, MediaFoundationCodecs.H264EncoderMissingReason);
        var settings = new VideoEncodeSettings(width, height, fps, Scene3DMovieExportOptions.ComputeBitrate(width, height, fps, options.Bitrate), Hevc: false, options.PreferHardwareEncoder);
        string? encoder = null;
        await using var context = await CreateContextAsync(session, options.Render).ConfigureAwait(false);
        await WriteAtomicallyAsync(full, async temp =>
        {
            var writer = await Task.Run(() => new Mp4VideoWriter(temp, settings), ct).ConfigureAwait(false);
            try
            {
                encoder = writer.EncoderName;
                progress?.Report(new Scene3DExportProgress(0, (int)frameCount));
                for (var i = 0; i < frameCount; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var time = start + (i * timeCodesPerSecond / fps);
                    var frame = await context.RenderAsync(options.Render, options.Render.Width, options.Render.Height, time, PixelFormatKind.Bgra8Premultiplied, false, null, ct).ConfigureAwait(false);
                    await Task.Run(() => writer.WriteFrame(frame), CancellationToken.None).ConfigureAwait(false);
                    progress?.Report(new Scene3DExportProgress(i + 1, (int)frameCount));
                }

                await Task.Run(writer.Finish, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                writer.Dispose();
            }

            if (options.Container == Scene3DMovieContainer.Mov)
            {
                QuickTimeBranding.Apply(temp);
            }
        }).ConfigureAwait(false);

        _logger.LogInformation("Exported a {Frames}-frame {Container} movie ({Encoder}) to {Path}", frameCount, options.Container, encoder, full);
        return new Scene3DExportResult(full, [full], new FileInfo(full).Length, warnings) { FrameCount = (int)frameCount, EncoderName = encoder };
    }

    /// <inheritdoc />
    public async Task<Scene3DExportResult> ExportPdfAsync(IScene3DSession session, string path, Scene3DPdfExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var pdf = _pdf ?? throw new NotSupportedException("PDF export is not available (the PDF engine is not registered).");
        var full = PrepareOutput(path);
        var warnings = new List<string>();
        if (options.Render.TransparentBackground)
        {
            warnings.Add("The PDF page uses an opaque background.");
        }

        await using var context = await CreateContextAsync(session, options.Render).ConfigureAwait(false);
        progress?.Report(new Scene3DExportProgress(0, 1));
        var frame = await context.RenderAsync(options.Render, options.Render.Width, options.Render.Height, options.Render.TimeCode ?? session.TimeCode, PixelFormatKind.Bgra8Premultiplied, false, null, ct).ConfigureAwait(false);
        await WriteAtomicallyAsync(full, temp => pdf.CreateFromImagesAsync([frame], temp, options.Dpi, ct)).ConfigureAwait(false);
        progress?.Report(new Scene3DExportProgress(1, 1));
        return new Scene3DExportResult(full, [full], new FileInfo(full).Length, warnings) { FrameCount = 1 };
    }

    /// <inheritdoc />
    public async Task<Scene3DExportResult> ExportSpatialPhotoAsync(IScene3DSession session, string path, Scene3DSpatialPhotoExportOptions options, IProgress<Scene3DExportProgress>? progress = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        var render = options.Render;
        var snapshot = session.Snapshot;
        var camera = snapshot.Cameras.FirstOrDefault(c => string.Equals(c.Path, render.CameraPath, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"The scene has no camera at {render.CameraPath}.");
        if (camera.Kind != CameraKind.Immersive)
        {
            throw new InvalidOperationException($"{camera.Path} is not an Immersive camera; spatial photos need one.");
        }

        RequireEncoder(MfNative.MFVideoFormat_HEVC, MediaFoundationCodecs.HevcEncoderMissingReason);
        var full = PrepareOutput(path);
        var warnings = new List<string>();
        var (width, height) = EvenSize(render, warnings);
        if (render.TransparentBackground)
        {
            warnings.Add("Spatial photos use an opaque background.");
        }

        var time = render.TimeCode ?? session.TimeCode;
        await using var context = await CreateContextAsync(session, render).ConfigureAwait(false);

        // Eyes from the Immersive camera: IPD (mm) and convergence (stage units, 0 = focus/target distance).
        var metersPerUnit = snapshot.StageInfo.MetersPerUnit > 0 ? snapshot.StageInfo.MetersPerUnit : 0.01;
        var convergence = camera.ConvergenceDistance > 0 ? (float)camera.ConvergenceDistance : (float?)null;
        var prepared = await context.PrepareAsync(time, ct).ConfigureAwait(false);
        var center = CameraState.FromSceneCamera(camera, prepared.Transforms.GetWorld(camera.Path, time), convergence);
        var aspect = width / (float)height;
        var interocular = StereoCameraRig.MillimetresToStageUnits(camera.IpdMm, metersPerUnit);
        var (left, right) = StereoCameraRig.Compute(center, aspect, interocular, convergence ?? 0f);
        progress?.Report(new Scene3DExportProgress(0, 2));
        var leftFrame = await context.RenderEyeAsync(render, center, left, width, height, time, ct).ConfigureAwait(false);
        progress?.Report(new Scene3DExportProgress(1, 2));
        var rightFrame = await context.RenderEyeAsync(render, center, right, width, height, time, ct).ConfigureAwait(false);

        var bitrate = (uint)Math.Clamp(width * (double)height * (0.25 + (options.Quality * 1.75)), 200_000, 200_000_000);
        var temp = Path.Combine(_options.TempDirectory ?? Path.GetTempPath(), "PreviewClone", "spatial-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        string encoder;
        HeifCodedImage leftItem;
        HeifCodedImage rightItem;
        try
        {
            (leftItem, encoder) = await Task.Run(() => EncodeEye(leftFrame, Path.Combine(temp, "left.mp4"), width, height, bitrate, options.PreferHardwareEncoder), ct).ConfigureAwait(false);
            (rightItem, _) = await Task.Run(() => EncodeEye(rightFrame, Path.Combine(temp, "right.mp4"), width, height, bitrate, options.PreferHardwareEncoder), ct).ConfigureAwait(false);
        }
        finally
        {
            TryDeleteDirectory(temp);
        }

        var convergenceUnits = convergence ?? center.Distance;
        var focal = height / 2.0 / Math.Tan(center.VerticalFovRadians / 2.0);
        var shift = focal * (interocular / 2.0) / convergenceUnits;
        var metadata = new SpatialPhotoMetadata(
            width,
            height,
            camera.IpdMm / 1000.0,
            convergenceUnits * metersPerUnit,
            2.0 * Math.Atan(width / 2.0 / focal) * 180.0 / Math.PI,
            center.VerticalFovRadians * 180.0 / Math.PI,
            focal,
            (width / 2.0) - shift,
            (width / 2.0) + shift,
            height / 2.0,
            camera.Path);
        var heif = HeifStereoWriter.Write(leftItem, rightItem, width, height, metadata.ToXmp());
        var check = HeifFileReader.Read(heif);
        if (check.Groups.FirstOrDefault(g => g.Type == "ster") is not { EntityIds.Count: 2 })
        {
            throw new InvalidDataException("The spatial photo failed its structural self-check.");
        }

        await WriteAtomicallyAsync(full, target => File.WriteAllBytesAsync(target, heif, ct)).ConfigureAwait(false);
        progress?.Report(new Scene3DExportProgress(2, 2));
        _logger.LogInformation("Exported a {Width}x{Height} spatial photo ({Encoder}) to {Path}", width, height, encoder, full);
        return new Scene3DExportResult(full, [full], heif.LongLength, warnings) { FrameCount = 2, EncoderName = encoder };
    }

    private static (HeifCodedImage Item, string Encoder) EncodeEye(ImageFrameBuffer frame, string mp4, int width, int height, uint bitrate, bool hardware)
    {
        string encoder;
        using (var writer = new Mp4VideoWriter(mp4, new VideoEncodeSettings(width, height, 1.0, bitrate, Hevc: true, hardware)))
        {
            encoder = writer.EncoderName;
            writer.WriteFrame(frame);
            writer.Finish();
        }

        var encoded = Mp4HevcExtractor.Extract(File.ReadAllBytes(mp4));
        var (configuration, data) = encoded.Configuration.PrepareImageItem(encoded.Sample);
        return (new HeifCodedImage(configuration, data), encoder);
    }

    private static void RequireEncoder(Guid subtype, string reason)
    {
        if (MediaFoundationCodecs.FindVideoEncoders(subtype).Count == 0)
        {
            throw new NotSupportedException("This export " + reason + ".");
        }
    }

    private static (int Width, int Height) EvenSize(Scene3DRenderSettings render, List<string> warnings)
    {
        var width = Math.Max(2, render.Width & ~1);
        var height = Math.Max(2, render.Height & ~1);
        if (width != render.Width || height != render.Height)
        {
            warnings.Add($"The size was adjusted to {width}×{height} (video needs even dimensions).");
        }

        return (width, height);
    }

    private static string PrepareOutput(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        return full;
    }

    private static async Task WriteAtomicallyAsync(string path, Func<string, Task> write)
    {
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $"~{Path.GetFileNameWithoutExtension(path)}.{Guid.NewGuid():N}{Path.GetExtension(path)}");
        try
        {
            await write(temp).ConfigureAwait(false);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: a locked leftover is not worth failing the export for.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort (temp folder).
        }
    }

    private Scene3DExportAvailability RendererAvailability()
    {
        if (_renderers is null)
        {
            return Scene3DExportAvailability.Unavailable(NoRendererReason);
        }

        return _renderers.IsAvailable(RendererBackend3D.Direct3D12Pbr, out var reason)
            ? Scene3DExportAvailability.Available
            : Scene3DExportAvailability.Unavailable(reason ?? NoRendererReason);
    }

    private ImagePlan PlanImage(Scene3DImageExportOptions options, List<string> warnings)
    {
        var availability = GetImageFormatAvailability(options.FormatId);
        if (!availability.IsAvailable)
        {
            throw new NotSupportedException(availability.Reason);
        }

        var format = _codecs!.Formats.First(f => string.Equals(f.Id, options.FormatId, StringComparison.Ordinal));
        var exr = options.FormatId == WellKnownFormatIds.OpenExr;
        var alphaCapable = options.FormatId is WellKnownFormatIds.Png or WellKnownFormatIds.Tiff or WellKnownFormatIds.OpenExr;
        var transparent = options.Render.TransparentBackground && alphaCapable;
        if (options.Render.TransparentBackground && !alphaCapable)
        {
            warnings.Add($"{format.DisplayName} has no transparency; the background is opaque.");
        }

        var bitDepth = exr ? 16 : format.BitDepths.Contains(options.BitDepth) ? options.BitDepth : 8;
        if (!exr && bitDepth != options.BitDepth)
        {
            warnings.Add($"{format.DisplayName} is written with 8 bits per channel.");
        }

        return new ImagePlan(exr ? PixelFormatKind.Rgba16Float : PixelFormatKind.Bgra8Premultiplied, transparent, bitDepth);
    }

    private async Task EncodeAsync(ImageFrameBuffer frame, string path, Scene3DImageExportOptions options, ImagePlan plan, CancellationToken ct)
    {
        var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await using (stream.ConfigureAwait(false))
        {
            var encode = new ImageEncodeOptions(options.FormatId, options.Quality, plan.Transparent, plan.BitDepth);
            await _codecs!.EncodeAsync([frame], stream, encode, ct).ConfigureAwait(false);
        }
    }

    private async Task<RenderContext> CreateContextAsync(IScene3DSession session, Scene3DRenderSettings render)
    {
        var factory = _renderers ?? throw new NotSupportedException(NoRendererReason);
        if (!factory.IsAvailable(RendererBackend3D.Direct3D12Pbr, out var reason))
        {
            throw new NotSupportedException(reason ?? NoRendererReason);
        }

        // Renderer creation touches the GPU device: keep it off the caller's (UI) thread.
        var renderer = await Task.Run(() => factory.Create(render.Backend)).ConfigureAwait(false);
        try
        {
            _options.ConfigureRenderer?.Invoke(renderer, session);
        }
        catch
        {
            renderer.Dispose();
            throw;
        }

        return new RenderContext(session, renderer);
    }

    private readonly record struct ImagePlan(PixelFormatKind PixelFormat, bool Transparent, int BitDepth);

    /// <summary>One export's offline renderer: uploads the session's snapshot, moves time per frame and restores it.</summary>
    private sealed class RenderContext(IScene3DSession session, IScene3DRenderer renderer) : IAsyncDisposable
    {
        private readonly double _originalTime = session.TimeCode;
        private SceneSnapshot? _uploaded;
        private bool _timeChanged;

        public async Task<ImageFrameBuffer> RenderAsync(Scene3DRenderSettings render, int width, int height, double time, PixelFormatKind format, bool transparent, StereoEyeView? eye, CancellationToken ct)
        {
            var snapshot = await PrepareAsync(time, ct).ConfigureAwait(false);
            var camera = ResolveCamera(render, snapshot, time);
            return await RenderCoreAsync(render, camera, width, height, time, format, transparent, eye, ct).ConfigureAwait(false);
        }

        public async Task<ImageFrameBuffer> RenderEyeAsync(Scene3DRenderSettings render, CameraState center, StereoEyeView eye, int width, int height, double time, CancellationToken ct)
        {
            await PrepareAsync(time, ct).ConfigureAwait(false);
            var offset = eye.Position - center.Position;
            var camera = center.WithPose(eye.Position, center.Target + offset, center.Up);
            return await RenderCoreAsync(render, camera, width, height, time, PixelFormatKind.Bgra8Premultiplied, false, eye, ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_timeChanged)
                {
                    await session.SetTimeAsync(_originalTime, CancellationToken.None).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
            {
                // The document closed during the export: nothing to restore.
            }
            finally
            {
                renderer.Dispose();
            }
        }

        private static CameraState ResolveCamera(Scene3DRenderSettings render, SceneSnapshot snapshot, double time)
        {
            if (render.CameraPath is not { } path)
            {
                return render.Camera;
            }

            var camera = snapshot.Cameras.FirstOrDefault(c => string.Equals(c.Path, path, StringComparison.Ordinal))
                ?? throw new InvalidOperationException($"The scene has no camera at {path}.");
            return CameraState.FromSceneCamera(camera, snapshot.Transforms.GetWorld(path, time));
        }

        /// <summary>Moves the session to a time code (when needed) and uploads its snapshot.</summary>
        public async Task<SceneSnapshot> PrepareAsync(double time, CancellationToken ct)
        {
            if (Math.Abs(session.TimeCode - time) > 1e-9)
            {
                _timeChanged = true;
                await session.SetTimeAsync(time, ct).ConfigureAwait(false);
            }

            var snapshot = session.Snapshot;
            if (!ReferenceEquals(snapshot, _uploaded))
            {
                renderer.SetScene(snapshot);
                _uploaded = snapshot;
            }

            return snapshot;
        }

        private Task<ImageFrameBuffer> RenderCoreAsync(Scene3DRenderSettings render, CameraState camera, int width, int height, double time, PixelFormatKind format, bool transparent, StereoEyeView? eye, CancellationToken ct)
        {
            var request = new Scene3DOfflineRequest(camera, width, height, time, render.Settings, render.Environment, render.Backend, render.Quality, transparent, format)
            {
                ShowGrid = render.ShowGrid,
                ViewOverride = eye?.View,
                ProjectionOverride = eye?.Projection,
            };
            return renderer.RenderToImageAsync(request, null, ct);
        }
    }
}
