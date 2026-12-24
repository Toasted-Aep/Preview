using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Extensions.Logging;
using PreviewClone.Core.Documents;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.Core;
using Windows.Media.MediaProperties;

namespace PreviewClone.App.Signatures;

/// <summary>A video capture device found by enumeration.</summary>
/// <param name="Id">The device id.</param>
/// <param name="Name">The display name.</param>
internal sealed record CameraDevice(string Id, string Name);

/// <summary>Why the camera could not start.</summary>
internal enum CameraFailure
{
    /// <summary>Camera access is turned off in Windows privacy settings (or was refused).</summary>
    AccessDenied,

    /// <summary>The device is in use by another app or failed to stream.</summary>
    Unavailable,
}

/// <summary>The camera could not start; <see cref="Failure"/> says why.</summary>
internal sealed class CameraStartException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="CameraStartException"/> class.</summary>
    /// <param name="failure">The failure.</param>
    /// <param name="inner">The original exception.</param>
    public CameraStartException(CameraFailure failure, Exception? inner)
        : base(failure == CameraFailure.AccessDenied ? "Camera access is denied." : "The camera is unavailable.", inner)
        => Failure = failure;

    /// <summary>Gets the failure.</summary>
    public CameraFailure Failure { get; }
}

/// <summary>
/// The camera behind the Camera tab of the signature capture sheet. Enumeration never turns a camera on; only
/// <see cref="StartAsync"/> (after the user clicks Start Camera) does.
/// </summary>
internal interface ISignatureCamera : IAsyncDisposable
{
    /// <summary>Lists the video capture devices (enumeration only; no device is opened).</summary>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The devices.</returns>
    Task<IReadOnlyList<CameraDevice>> FindCamerasAsync(CancellationToken ct);

    /// <summary>Opens a device and starts streaming colour frames.</summary>
    /// <param name="device">The device.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The preview source for a <c>MediaPlayerElement</c>.</returns>
    /// <exception cref="CameraStartException">Access is denied or the device is unavailable.</exception>
    Task<MediaSource> StartAsync(CameraDevice device, CancellationToken ct);

    /// <summary>Returns the latest frame as BGRA, or <see langword="null"/> when none arrived yet.</summary>
    /// <returns>The frame.</returns>
    ImageFrameBuffer? CaptureFrame();

    /// <summary>Stops streaming and releases the device.</summary>
    /// <returns>A task.</returns>
    Task StopAsync();
}

/// <summary>The Windows camera (<see cref="MediaCapture"/> + <see cref="MediaFrameReader"/>, CPU BGRA frames).</summary>
/// <param name="logger">The logger.</param>
internal sealed class MediaCaptureSignatureCamera(ILogger logger) : ISignatureCamera
{
    private const int AccessDeniedHResult = unchecked((int)0x80070005);
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private MediaSource? _source;

    /// <inheritdoc />
    public async Task<IReadOnlyList<CameraDevice>> FindCamerasAsync(CancellationToken ct)
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask(ct).ConfigureAwait(true);
        return devices.Where(d => d.IsEnabled).Select(d => new CameraDevice(d.Id, d.Name)).ToArray();
    }

    /// <inheritdoc />
    public async Task<MediaSource> StartAsync(CameraDevice device, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(device);
        await StopAsync().ConfigureAwait(true);
        var capture = new MediaCapture();
        try
        {
            await capture.InitializeAsync(new MediaCaptureInitializationSettings
            {
                VideoDeviceId = device.Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            }).AsTask(ct).ConfigureAwait(true);
            var source = capture.FrameSources.Values
                .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                .OrderBy(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview ? 0 : 1)
                .FirstOrDefault() ?? throw new CameraStartException(CameraFailure.Unavailable, null);
            var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8).AsTask(ct).ConfigureAwait(true);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            var status = await reader.StartAsync().AsTask(ct).ConfigureAwait(true);
            if (status != MediaFrameReaderStartStatus.Success)
            {
                reader.Dispose();
                throw new CameraStartException(CameraFailure.Unavailable, null);
            }

            _capture = capture;
            _reader = reader;
            _source = MediaSource.CreateFromMediaFrameSource(source);
            return _source;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException || (ex is COMException com && com.HResult == AccessDeniedHResult))
        {
            capture.Dispose();
            logger.LogInformation("Camera access is denied for this app (Windows privacy settings).");
            throw new CameraStartException(CameraFailure.AccessDenied, ex);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ArgumentException)
        {
            capture.Dispose();
            logger.LogWarning(ex, "The camera could not start.");
            throw new CameraStartException(CameraFailure.Unavailable, ex);
        }
        catch
        {
            capture.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public ImageFrameBuffer? CaptureFrame()
    {
        using var frame = _reader?.TryAcquireLatestFrame();
        if (frame?.VideoMediaFrame?.SoftwareBitmap is not { } bitmap)
        {
            return null;
        }

        using var bgra = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
        var bytes = new byte[bgra.PixelWidth * bgra.PixelHeight * 4];
        bgra.CopyToBuffer(bytes.AsBuffer());
        return new ImageFrameBuffer(bgra.PixelWidth, bgra.PixelHeight, bgra.PixelWidth * 4, PixelFormatKind.Bgra8Premultiplied, bytes, ImageFrameBuffer.DefaultDpi, ImageFrameBuffer.DefaultDpi);
    }

    /// <inheritdoc />
    public async Task StopAsync()
    {
        var reader = _reader;
        var capture = _capture;
        var source = _source;
        _reader = null;
        _capture = null;
        _source = null;
        try
        {
            if (reader is not null)
            {
                await reader.StopAsync().AsTask().ConfigureAwait(true);
                reader.Dispose();
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or ObjectDisposedException)
        {
            logger.LogDebug(ex, "Stopping the camera reader failed.");
        }

        source?.Dispose();
        capture?.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(true);
}

/// <summary>
/// A camera stand-in for the screenshot switch <c>--sign camera-denied</c>: it reports one device and refuses to start as
/// Windows does when camera access is off. It never touches hardware.
/// </summary>
internal sealed class DeniedSignatureCamera : ISignatureCamera
{
    /// <inheritdoc />
    public Task<IReadOnlyList<CameraDevice>> FindCamerasAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<CameraDevice>>([new CameraDevice("test", "Test camera")]);

    /// <inheritdoc />
    public Task<MediaSource> StartAsync(CameraDevice device, CancellationToken ct) => Task.FromException<MediaSource>(new CameraStartException(CameraFailure.AccessDenied, new UnauthorizedAccessException()));

    /// <inheritdoc />
    public ImageFrameBuffer? CaptureFrame() => null;

    /// <inheritdoc />
    public Task StopAsync() => Task.CompletedTask;

    /// <inheritdoc />
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
