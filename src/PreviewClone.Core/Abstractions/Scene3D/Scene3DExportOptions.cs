using System.Globalization;
using PreviewClone.Core.Abstractions.Imaging;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;

namespace PreviewClone.Core.Abstractions.Scene3D;

/// <summary>The 3D export targets of the Export dialog's 3D page (M4-DESIGN §9).</summary>
public enum Scene3DExportTarget
{
    /// <summary>USD / USDA / USDC / USDZ (optionally unpacked to a folder).</summary>
    Usd,

    /// <summary>One rendered still image (PNG, JPEG, HEIC, TIFF or OpenEXR).</summary>
    Image,

    /// <summary>Numbered still images over a time-code range.</summary>
    ImageSequence,

    /// <summary>An H.264 movie in an MP4 or QuickTime-branded (MOV) container.</summary>
    Movie,

    /// <summary>A one-page PDF holding the rendered image.</summary>
    Pdf,

    /// <summary>A spatial (stereo) HEIC from an Immersive camera.</summary>
    SpatialPhoto,
}

/// <summary>Thrown when an image-sequence export would replace files and the caller did not allow it. Nothing was written.</summary>
public sealed class Scene3DExportConflictException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="Scene3DExportConflictException"/> class.</summary>
    /// <param name="files">The files that exist (at least one).</param>
    public Scene3DExportConflictException(IReadOnlyList<string> files)
        : base(files is { Count: > 0 }
            ? $"{files.Count.ToString("N0", CultureInfo.InvariantCulture)} file{(files.Count == 1 ? string.Empty : "s")} of this sequence already exist{(files.Count == 1 ? "s" : string.Empty)}, for example \"{Path.GetFileName(files[0])}\". Choose another name or folder."
            : throw new ArgumentException("At least one file is needed.", nameof(files)))
    {
        Files = files;
    }

    /// <summary>Gets the existing files, in frame order.</summary>
    public IReadOnlyList<string> Files { get; }
}

/// <summary>Whether an export target or format can be used, with the reason when it cannot.</summary>
/// <param name="IsAvailable">Whether the target can be used.</param>
/// <param name="Reason">The user-facing reason when <paramref name="IsAvailable"/> is <see langword="false"/>.</param>
public sealed record Scene3DExportAvailability(bool IsAvailable, string? Reason)
{
    /// <summary>Gets the available state.</summary>
    public static Scene3DExportAvailability Available { get; } = new(true, null);

    /// <summary>Creates an unavailable state.</summary>
    /// <param name="reason">The user-facing reason.</param>
    /// <returns>The state.</returns>
    public static Scene3DExportAvailability Unavailable(string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        return new(false, reason);
    }
}

/// <summary>
/// What to render and how: the shared part of every rendered export (still image, sequence, movie, PDF, spatial photo).
/// </summary>
/// <remarks>
/// <see cref="Camera"/> is the active viewport camera. When <see cref="CameraPath"/> names a camera prim of the snapshot, the
/// export looks through that camera instead and follows its animation over a range. <see cref="Backend"/> is the current
/// renderer, or <see cref="RendererBackend3D.Raytracer"/> with <see cref="Quality"/> as the preset (the CPU fallback tracer
/// renders it when DirectX Raytracing is unavailable).
/// </remarks>
public sealed record Scene3DRenderSettings
{
    /// <summary>The largest supported width or height in pixels (the renderer's limit).</summary>
    public const int MaxDimension = 16384;

    /// <summary>Initializes a new instance of the <see cref="Scene3DRenderSettings"/> class.</summary>
    /// <param name="camera">The viewing camera (the active viewport camera).</param>
    /// <param name="width">The output width in pixels (1…16384).</param>
    /// <param name="height">The output height in pixels (1…16384).</param>
    public Scene3DRenderSettings(CameraState camera, int width, int height)
    {
        Camera = camera;
        Width = width;
        Height = height;
    }

    /// <summary>Gets the viewing camera (ignored when <see cref="CameraPath"/> is set).</summary>
    public CameraState Camera { get; init => field = value ?? throw new ArgumentNullException(nameof(Camera)); }

    /// <summary>Gets the output width in pixels.</summary>
    public int Width { get; init => field = value is > 0 and <= MaxDimension ? value : throw new ArgumentOutOfRangeException(nameof(Width), value, "The width must be 1…16384 pixels."); }

    /// <summary>Gets the output height in pixels.</summary>
    public int Height { get; init => field = value is > 0 and <= MaxDimension ? value : throw new ArgumentOutOfRangeException(nameof(Height), value, "The height must be 1…16384 pixels."); }

    /// <summary>Gets the camera prim to look through (follows its animation), or <see langword="null"/> for <see cref="Camera"/>.</summary>
    public string? CameraPath { get; init => field = value is null ? null : ScenePath.Validate(value, nameof(CameraPath)); }

    /// <summary>Gets the time code of a still render, or <see langword="null"/> for the session's current time code.</summary>
    public double? TimeCode { get; init => field = value is null || double.IsFinite(value.Value) ? value : throw new ArgumentOutOfRangeException(nameof(TimeCode)); }

    /// <summary>Gets the appearance settings (exposure, gamma, Photoreal, shadow distance).</summary>
    public Viewport3DSettings Settings { get; init => field = value ?? throw new ArgumentNullException(nameof(Settings)); } = Viewport3DSettings.Default;

    /// <summary>Gets the procedural environment.</summary>
    public EnvironmentPreset Environment { get; init; } = EnvironmentPreset.Studio;

    /// <summary>Gets the renderer.</summary>
    public RendererBackend3D Backend { get; init; } = RendererBackend3D.Direct3D12Pbr;

    /// <summary>Gets the raytrace quality preset (Raytracer backend or Photoreal).</summary>
    public RaytraceQuality Quality { get; init; } = RaytraceQuality.Good;

    /// <summary>Gets a value indicating whether the background is transparent (PNG, TIFF and OpenEXR only; others are opaque).</summary>
    public bool TransparentBackground { get; init; }

    /// <summary>Gets a value indicating whether the ground grid is drawn (off by default for exports).</summary>
    public bool ShowGrid { get; init; }

    /// <summary>
    /// Creates settings that look through a camera prim at its own resolution (the dialog default for camera exports and the
    /// required form for spatial photos).
    /// </summary>
    /// <param name="snapshot">The scene snapshot.</param>
    /// <param name="cameraPath">The camera prim path.</param>
    /// <param name="timeCode">The time code at which the camera pose is evaluated (the snapshot's time code).</param>
    /// <returns>The settings.</returns>
    /// <exception cref="ArgumentException">The snapshot has no camera at <paramref name="cameraPath"/>.</exception>
    public static Scene3DRenderSettings FromSceneCamera(SceneSnapshot snapshot, string cameraPath, double timeCode)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var camera = snapshot.Cameras.FirstOrDefault(c => string.Equals(c.Path, cameraPath, StringComparison.Ordinal))
            ?? throw new ArgumentException($"The scene has no camera at {cameraPath}.", nameof(cameraPath));
        var state = CameraState.FromSceneCamera(camera, snapshot.Transforms.GetWorld(camera.Path, timeCode));
        return new Scene3DRenderSettings(state, Math.Min(camera.ResolutionWidth, MaxDimension), Math.Min(camera.ResolutionHeight, MaxDimension))
        {
            CameraPath = camera.Path,
            TimeCode = timeCode,
        };
    }
}

/// <summary>Options of a still-image export.</summary>
/// <param name="FormatId">The <see cref="WellKnownFormatIds"/> format: png, jpeg, heic, tiff or openexr.</param>
/// <param name="Render">What to render.</param>
public sealed record Scene3DImageExportOptions(string FormatId, Scene3DRenderSettings Render)
{
    /// <summary>Gets the format identifier.</summary>
    public string FormatId { get; init; } = !string.IsNullOrWhiteSpace(FormatId) ? FormatId : throw new ArgumentException("A format is required.", nameof(FormatId));

    /// <summary>Gets what to render.</summary>
    public Scene3DRenderSettings Render { get; init; } = Render ?? throw new ArgumentNullException(nameof(Render));

    /// <summary>Gets the quality in [0, 1] of lossy formats (JPEG, HEIC).</summary>
    public double Quality { get; init => field = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.9; } = 0.9;

    /// <summary>Gets the bits per channel (8 or 16 for PNG/TIFF; OpenEXR is always written as half float).</summary>
    public int BitDepth { get; init => field = value is 8 or 16 ? value : throw new ArgumentOutOfRangeException(nameof(BitDepth), value, "Use 8 or 16 bits."); } = 8;
}

/// <summary>Options of a frame-sequence export: numbered files <c>name_0001.ext</c> over Start…End by Step time codes.</summary>
/// <param name="Image">The per-frame image options (<see cref="Scene3DRenderSettings.TimeCode"/> is ignored).</param>
/// <param name="StartTimeCode">The first time code.</param>
/// <param name="EndTimeCode">The last time code (inclusive, ≥ start).</param>
/// <param name="Step">The time-code step (positive).</param>
public sealed record Scene3DSequenceExportOptions(Scene3DImageExportOptions Image, double StartTimeCode, double EndTimeCode, double Step = 1.0)
{
    /// <summary>The largest number of frames one sequence may contain.</summary>
    public const int MaxFrames = 100_000;

    /// <summary>Gets the per-frame image options.</summary>
    public Scene3DImageExportOptions Image { get; init; } = Image ?? throw new ArgumentNullException(nameof(Image));

    /// <summary>Gets the first time code.</summary>
    public double StartTimeCode { get; init; } = double.IsFinite(StartTimeCode) ? StartTimeCode : throw new ArgumentOutOfRangeException(nameof(StartTimeCode));

    /// <summary>Gets the last time code.</summary>
    public double EndTimeCode { get; init; } = double.IsFinite(EndTimeCode) ? EndTimeCode : throw new ArgumentOutOfRangeException(nameof(EndTimeCode));

    /// <summary>Gets the step.</summary>
    public double Step { get; init; } = Step > 0 && double.IsFinite(Step) ? Step : throw new ArgumentOutOfRangeException(nameof(Step), Step, "The step must be positive.");

    /// <summary>Gets the number of the first file (default 1).</summary>
    public int FirstNumber { get; init => field = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(FirstNumber)); } = 1;

    /// <summary>Gets the minimum digits of the file numbers (default 4).</summary>
    public int Digits { get; init => field = value is >= 1 and <= 9 ? value : throw new ArgumentOutOfRangeException(nameof(Digits)); } = 4;

    /// <summary>
    /// Gets whether files that already exist under the sequence's names are replaced (default <see langword="false"/>: the
    /// export refuses with a <see cref="Scene3DExportConflictException"/> before it renders anything).
    /// </summary>
    public bool OverwriteExisting { get; init; }

    /// <summary>Returns the files the sequence writes: <c>C:\out\shot.png</c> gives <c>C:\out\shot_0001.png</c>, ….</summary>
    /// <param name="template">The name template.</param>
    /// <returns>The full paths, one per time code.</returns>
    public IReadOnlyList<string> GetFileNames(string template)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(template);
        var full = Path.GetFullPath(template);
        var directory = Path.GetDirectoryName(full) ?? throw new ArgumentException("The template must name a file.", nameof(template));
        var stem = Path.GetFileNameWithoutExtension(full);
        var extension = Path.GetExtension(full);
        var format = new string('0', Digits);
        return [.. Enumerable.Range(0, GetTimeCodes().Count).Select(i => Path.Combine(directory, $"{stem}_{(FirstNumber + (long)i).ToString(format, CultureInfo.InvariantCulture)}{extension}"))];
    }

    /// <summary>Returns the time codes of the sequence.</summary>
    /// <returns>The time codes, Start first.</returns>
    /// <exception cref="ArgumentException">End is before Start, or the range has more than <see cref="MaxFrames"/> frames.</exception>
    public IReadOnlyList<double> GetTimeCodes()
    {
        if (EndTimeCode < StartTimeCode)
        {
            throw new ArgumentException("The end time code is before the start time code.");
        }

        var count = (long)Math.Floor(((EndTimeCode - StartTimeCode) / Step) + 1e-9) + 1;
        if (count > MaxFrames)
        {
            throw new ArgumentException($"The sequence would have {count:N0} frames; the limit is {MaxFrames:N0}.");
        }

        var times = new double[count];
        for (var i = 0; i < count; i++)
        {
            times[i] = StartTimeCode + (i * Step);
        }

        return times;
    }
}

/// <summary>The container of a movie export.</summary>
public enum Scene3DMovieContainer
{
    /// <summary>MPEG-4 (<c>.mp4</c>, <c>ftyp</c> brand <c>mp42</c>).</summary>
    Mp4,

    /// <summary>The same H.264 stream in a QuickTime-branded MPEG-4 container (<c>.mov</c>, <c>ftyp</c> major brand <c>qt  </c>).</summary>
    Mov,
}

/// <summary>The bitrate presets of a movie export (bits per pixel per frame: 0.04, 0.08, 0.16).</summary>
public enum MovieBitratePreset
{
    /// <summary>Small files.</summary>
    Low,

    /// <summary>Balanced (default).</summary>
    Medium,

    /// <summary>High quality.</summary>
    High,
}

/// <summary>Options of a movie export (H.264 through Media Foundation; no FFmpeg).</summary>
/// <param name="Container">MP4 or MOV.</param>
/// <param name="Render">What to render (<see cref="Scene3DRenderSettings.TimeCode"/> is ignored; odd sizes are rounded down to even).</param>
public sealed record Scene3DMovieExportOptions(Scene3DMovieContainer Container, Scene3DRenderSettings Render)
{
    /// <summary>The largest number of frames one movie may contain.</summary>
    public const int MaxFrames = 100_000;

    /// <summary>Gets what to render.</summary>
    public Scene3DRenderSettings Render { get; init; } = Render ?? throw new ArgumentNullException(nameof(Render));

    /// <summary>Gets the first time code, or <see langword="null"/> for the stage start.</summary>
    public double? StartTimeCode { get; init => field = value is null || double.IsFinite(value.Value) ? value : throw new ArgumentOutOfRangeException(nameof(StartTimeCode)); }

    /// <summary>Gets the last time code, or <see langword="null"/> for the stage end.</summary>
    public double? EndTimeCode { get; init => field = value is null || double.IsFinite(value.Value) ? value : throw new ArgumentOutOfRangeException(nameof(EndTimeCode)); }

    /// <summary>Gets the frame rate override (the dialog offers 24, 25, 30 and 60), or <see langword="null"/> for the stage's time codes per second.</summary>
    public double? FramesPerSecond { get; init => field = value is null || (value > 0 && value <= 240) ? value : throw new ArgumentOutOfRangeException(nameof(FramesPerSecond), value, "The frame rate must be in (0, 240]."); }

    /// <summary>Gets the bitrate preset.</summary>
    public MovieBitratePreset Bitrate { get; init; } = MovieBitratePreset.Medium;

    /// <summary>Gets a value indicating whether a hardware encoder is used when one is available (default on).</summary>
    public bool PreferHardwareEncoder { get; init; } = true;

    /// <summary>Returns the average bitrate in bits per second for a frame size, rate and preset (clamped to 0.25…100 Mbit/s).</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="framesPerSecond">The frame rate.</param>
    /// <param name="preset">The preset.</param>
    /// <returns>The bitrate.</returns>
    public static uint ComputeBitrate(int width, int height, double framesPerSecond, MovieBitratePreset preset)
    {
        var bitsPerPixel = preset switch
        {
            MovieBitratePreset.Low => 0.04,
            MovieBitratePreset.High => 0.16,
            _ => 0.08,
        };
        var bitrate = (double)width * height * framesPerSecond * bitsPerPixel;
        return (uint)Math.Clamp(bitrate, 250_000, 100_000_000);
    }
}

/// <summary>Options of a PDF export: one page holding the rendered image at its aspect ratio.</summary>
/// <param name="Render">What to render.</param>
public sealed record Scene3DPdfExportOptions(Scene3DRenderSettings Render)
{
    /// <summary>Gets what to render.</summary>
    public Scene3DRenderSettings Render { get; init; } = Render ?? throw new ArgumentNullException(nameof(Render));

    /// <summary>Gets the resolution that sizes the page (pixels per inch; default 144).</summary>
    public double Dpi { get; init => field = value is >= 1 and <= 2400 ? value : throw new ArgumentOutOfRangeException(nameof(Dpi)); } = 144;
}

/// <summary>
/// Options of a spatial (stereo) HEIC export. <see cref="Scene3DRenderSettings.CameraPath"/> must name an Immersive camera; use
/// <see cref="Scene3DRenderSettings.FromSceneCamera"/> for its resolution. The left and right eyes come from
/// <see cref="StereoCameraRig"/> with the camera's inter-pupillary and convergence distances.
/// </summary>
/// <param name="Render">What to render (odd sizes are rounded down to even for HEVC 4:2:0).</param>
public sealed record Scene3DSpatialPhotoExportOptions(Scene3DRenderSettings Render)
{
    /// <summary>Gets what to render.</summary>
    public Scene3DRenderSettings Render { get; init; } = Render?.CameraPath is not null ? Render : throw new ArgumentException("A spatial photo needs an Immersive camera (CameraPath).", nameof(Render));

    /// <summary>Gets the HEVC quality in [0, 1] (maps to the encoder bitrate).</summary>
    public double Quality { get; init => field = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0.9; } = 0.9;

    /// <summary>Gets a value indicating whether a hardware encoder is used when one is available (default on).</summary>
    public bool PreferHardwareEncoder { get; init; } = true;
}

/// <summary>Progress of a rendered export.</summary>
/// <param name="CompletedFrames">The frames written so far.</param>
/// <param name="TotalFrames">The frames to write.</param>
public readonly record struct Scene3DExportProgress(int CompletedFrames, int TotalFrames)
{
    /// <summary>Gets the completed fraction in [0, 1].</summary>
    public double Fraction => TotalFrames <= 0 ? 0 : Math.Clamp(CompletedFrames / (double)TotalFrames, 0, 1);
}

/// <summary>The outcome of a 3D export.</summary>
/// <param name="OutputPath">The main output (the file, or the first file of a sequence).</param>
/// <param name="Files">Every file or folder written (a USDZ unpacked to a folder lists the folder too).</param>
/// <param name="BytesWritten">The total size of the files written.</param>
/// <param name="Warnings">Warnings for the user (non-standard conversions, adjusted sizes, ignored options).</param>
public sealed record Scene3DExportResult(string OutputPath, IReadOnlyList<string> Files, long BytesWritten, IReadOnlyList<string> Warnings)
{
    /// <summary>Gets the number of rendered frames (0 for USD).</summary>
    public int FrameCount { get; init; }

    /// <summary>Gets the friendly name of the video encoder used (movie and spatial photo), or <see langword="null"/>.</summary>
    public string? EncoderName { get; init; }
}
