using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>Settings of <see cref="Mp4VideoWriter"/>.</summary>
/// <param name="Width">The even frame width.</param>
/// <param name="Height">The even frame height.</param>
/// <param name="FramesPerSecond">The frame rate.</param>
/// <param name="Bitrate">The average bitrate in bits per second.</param>
/// <param name="Hevc">Whether to encode HEVC Main (otherwise H.264 High).</param>
/// <param name="PreferHardware">Whether hardware encoders may be used.</param>
internal sealed record VideoEncodeSettings(int Width, int Height, double FramesPerSecond, uint Bitrate, bool Hevc, bool PreferHardware);

/// <summary>
/// Writes BGRA frames as H.264 (High) or HEVC (Main) into an MPEG-4 file through the Media Foundation sink writer
/// (<c>IMFSinkWriter</c>; the container is forced to MPEG-4 whatever the extension). Frames are converted to NV12 (BT.709
/// limited range) here, so no colour converter is needed in the pipeline. Not thread-safe; use from one thread at a time.
/// </summary>
internal sealed unsafe class Mp4VideoWriter : IDisposable
{
    private readonly MediaFoundationLease _lease;
    private readonly VideoEncodeSettings _settings;
    private readonly uint _rateNumerator;
    private readonly uint _rateDenominator;
    private readonly byte[] _nv12;
    private IMFSinkWriter* _writer;
    private uint _stream;
    private int _frames;
    private bool _finished;

    /// <summary>Initializes a new instance of the <see cref="Mp4VideoWriter"/> class and starts writing.</summary>
    /// <param name="path">The output file (created or replaced).</param>
    /// <param name="settings">The encode settings.</param>
    /// <exception cref="NotSupportedException">No encoder accepts the settings.</exception>
    public Mp4VideoWriter(string path, VideoEncodeSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(settings);
        if (settings.Width <= 0 || settings.Height <= 0 || (settings.Width & 1) != 0 || (settings.Height & 1) != 0)
        {
            throw new ArgumentOutOfRangeException(nameof(settings), "Video frames need positive, even dimensions.");
        }

        _settings = settings;
        (_rateNumerator, _rateDenominator) = MfInterop.ToRational(settings.FramesPerSecond);
        _nv12 = new byte[Nv12Converter.GetSize(settings.Width, settings.Height)];
        _lease = MediaFoundationLease.Start();
        try
        {
            Open(path);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Gets the friendly name of the encoder the sink writer loaded (or a generic description).</summary>
    public string EncoderName { get; private set; } = "Media Foundation encoder";

    /// <summary>Gets a value indicating whether the loaded encoder is a hardware transform.</summary>
    public bool IsHardwareEncoder { get; private set; }

    /// <summary>Gets the number of frames written.</summary>
    public int FrameCount => _frames;

    /// <summary>Encodes the next frame (its top-left <c>Width × Height</c> pixels).</summary>
    /// <param name="frame">The BGRA8 frame.</param>
    public void WriteFrame(ImageFrameBuffer frame)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ObjectDisposedException.ThrowIf(_writer is null, this);
        if (_finished)
        {
            throw new InvalidOperationException("The movie has been finalized.");
        }

        Nv12Converter.FromBgra(frame, _settings.Width, _settings.Height, _nv12);
        var start = TimeOf(_frames);
        var end = TimeOf(_frames + 1);
        var sample = MfInterop.CreateSample(_nv12, start, end - start);
        try
        {
            _writer->WriteSample(_stream, sample);
        }
        finally
        {
            MfInterop.Release(ref sample);
        }

        _frames++;
    }

    /// <summary>Flushes the encoder and writes the MPEG-4 index (<c>IMFSinkWriter::Finalize</c>).</summary>
    public void Finish()
    {
        ObjectDisposedException.ThrowIf(_writer is null, this);
        if (_finished)
        {
            return;
        }

        if (_frames == 0)
        {
            throw new InvalidOperationException("A movie needs at least one frame.");
        }

        _writer->Finalize();
        _finished = true;
    }

    /// <inheritdoc />
    public void Dispose()
    {
        MfInterop.Release(ref _writer);
        _lease.Dispose();
    }

    private long TimeOf(int frame) => (long)Math.Round(frame * (double)MfInterop.HnsPerSecond * _rateDenominator / _rateNumerator);

    private void Open(string path)
    {
        IMFAttributes* attributes = null;
        IMFMediaType* output = null;
        IMFMediaType* input = null;
        try
        {
            attributes = MfInterop.CreateAttributes(3);
            MfInterop.SetUInt32(attributes, MfNative.MF_READWRITE_ENABLE_HARDWARE_TRANSFORMS, _settings.PreferHardware ? 1u : 0u);
            MfInterop.SetUInt32(attributes, MfNative.MF_SINK_WRITER_DISABLE_THROTTLING, 1);
            MfInterop.SetGuid(attributes, MfNative.MF_TRANSCODE_CONTAINERTYPE, MfNative.MFTranscodeContainerType_MPEG4);
            IMFSinkWriter* writer;
            MfNative.MFCreateSinkWriterFromURL(path, null, attributes, &writer).ThrowOnFailure();
            _writer = writer;

            var subtype = _settings.Hevc ? MfNative.MFVideoFormat_HEVC : MfNative.MFVideoFormat_H264;
            output = MfInterop.CreateVideoType(subtype, _settings.Width, _settings.Height, _rateNumerator, _rateDenominator);
            MfInterop.SetUInt32((IMFAttributes*)output, MfNative.MF_MT_AVG_BITRATE, _settings.Bitrate);
            MfInterop.SetUInt32(
                (IMFAttributes*)output,
                MfNative.MF_MT_MPEG2_PROFILE,
                _settings.Hevc ? (uint)eAVEncH265VProfile.eAVEncH265VProfile_Main_420_8 : (uint)eAVEncH264VProfile.eAVEncH264VProfile_High);
            MfInterop.SetBt709Limited(output);
            uint stream;
            _writer->AddStream(output, &stream);
            _stream = stream;

            input = MfInterop.CreateVideoType(MfNative.MFVideoFormat_NV12, _settings.Width, _settings.Height, _rateNumerator, _rateDenominator);
            MfInterop.SetUInt32((IMFAttributes*)input, MfNative.MF_MT_DEFAULT_STRIDE, (uint)_settings.Width);
            MfInterop.SetBt709Limited(input);
            try
            {
                _writer->SetInputMediaType(_stream, input, null);
            }
            catch (COMException ex)
            {
                throw new NotSupportedException(
                    (_settings.Hevc ? MediaFoundationCodecs.HevcEncoderMissingReason : MediaFoundationCodecs.H264EncoderMissingReason)
                    + $" (no encoder accepted {_settings.Width}×{_settings.Height}: 0x{ex.HResult:X8}).",
                    ex);
            }

            _writer->BeginWriting();
            DescribeEncoder();
        }
        finally
        {
            MfInterop.Release(ref input);
            MfInterop.Release(ref output);
            MfInterop.Release(ref attributes);
        }
    }

    private void DescribeEncoder()
    {
        IMFTransform* encoder = null;
        IMFAttributes* attributes = null;
        try
        {
            var service = Guid.Empty;
            var iid = IMFTransform.IID_Guid;
            void* created;
            _writer->GetServiceForStream(_stream, &service, &iid, &created);
            encoder = (IMFTransform*)created;
            encoder->GetAttributes(&attributes);
            var name = MfInterop.GetString(attributes, MfNative.MFT_FRIENDLY_NAME_Attribute);
            IsHardwareEncoder = MfInterop.GetString(attributes, MfNative.MFT_ENUM_HARDWARE_URL_Attribute) is not null;
            EncoderName = name ?? (IsHardwareEncoder ? "Hardware encoder" : "Media Foundation encoder");
        }
        catch (Exception ex) when (ex is COMException or NotImplementedException or ArgumentException or InvalidCastException)
        {
            // The sink writer does not expose the encoder (or it has no attribute store): keep the generic name.
        }
        finally
        {
            MfInterop.Release(ref attributes);
            MfInterop.Release(ref encoder);
        }
    }
}
