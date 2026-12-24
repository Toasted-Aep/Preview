using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;
using PreviewClone.Scene3D.Export.Heif;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>
/// Decodes one HEVC coded image (an <c>hvcC</c> configuration plus length-prefixed NAL units, as stored in a HEIF item) with
/// a synchronous Media Foundation HEVC decoder transform (spatial photo verification, M4-DESIGN §9). The bitstream is
/// converted to Annex B (start codes, parameter sets first) because that is what Media Foundation HEVC decoders take.
/// </summary>
internal static unsafe class HevcFrameDecoder
{
    /// <summary>The reason decoding is unavailable when no synchronous HEVC decoder transform is registered.</summary>
    public const string DecoderMissingReason = "no synchronous Media Foundation HEVC decoder is installed (HEVC Video Extensions)";

    /// <summary>Returns whether an HEVC decoder transform is available.</summary>
    /// <param name="reason">Receives the reason when it is not.</param>
    /// <returns>Whether decoding can run.</returns>
    public static bool IsAvailable(out string? reason)
    {
        reason = MediaFoundationCodecs.FindVideoDecoders(MfNative.MFVideoFormat_HEVC).Count > 0 ? null : DecoderMissingReason;
        return reason is null;
    }

    /// <summary>Decodes one coded image.</summary>
    /// <param name="configuration">The decoder configuration (<c>hvcC</c>).</param>
    /// <param name="sample">The coded image: NAL units with the configuration's length-prefix size.</param>
    /// <param name="width">The image width (the decoded frame is cropped to it).</param>
    /// <param name="height">The image height.</param>
    /// <returns>The decoded frame (BGRA8, opaque).</returns>
    /// <exception cref="NotSupportedException">No decoder is available or it produced no frame.</exception>
    public static ImageFrameBuffer Decode(HevcDecoderConfiguration configuration, ReadOnlySpan<byte> sample, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var annexB = configuration.ToAnnexB(sample);
        using var lease = MediaFoundationLease.Start();
        var transform = MediaFoundationCodecs.ActivateDecoder(MfNative.MFVideoFormat_HEVC, out _);
        if (transform is null)
        {
            throw new NotSupportedException(DecoderMissingReason);
        }

        IMFMediaType* input = null;
        IMFSample* inputSample = null;
        try
        {
            input = MfInterop.CreateVideoType(MfNative.MFVideoFormat_HEVC, width, height, 1, 1);
            transform->SetInputType(0, input, 0);
            SelectNv12Output(transform);
            transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
            inputSample = MfInterop.CreateSample(annexB, 0, MfInterop.HnsPerSecond);
            transform->ProcessInput(0, inputSample, 0);
            transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
            transform->ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_DRAIN, 0);
            for (var attempt = 0; attempt < 8; attempt++)
            {
                var frame = TryReadOutput(transform, width, height, out var streamChanged);
                if (frame is not null)
                {
                    return frame;
                }

                if (!streamChanged)
                {
                    break;
                }

                SelectNv12Output(transform);
            }

            throw new NotSupportedException("The HEVC decoder produced no frame.");
        }
        finally
        {
            MfInterop.Release(ref inputSample);
            MfInterop.Release(ref input);
            MfInterop.Release(ref transform);
        }
    }

    private static void SelectNv12Output(IMFTransform* transform)
    {
        for (uint i = 0; ; i++)
        {
            IMFMediaType* type = null;
            try
            {
                transform->GetOutputAvailableType(0, i, &type);
            }
            catch (COMException)
            {
                throw new NotSupportedException("The HEVC decoder offers no NV12 output.");
            }

            try
            {
                if (MfInterop.GetGuid((IMFAttributes*)type, MfNative.MF_MT_SUBTYPE) == MfNative.MFVideoFormat_NV12)
                {
                    transform->SetOutputType(0, type, 0);
                    return;
                }
            }
            finally
            {
                MfInterop.Release(ref type);
            }
        }
    }

    private static ImageFrameBuffer? TryReadOutput(IMFTransform* transform, int width, int height, out bool streamChanged)
    {
        streamChanged = false;
        MFT_OUTPUT_STREAM_INFO info;
        transform->GetOutputStreamInfo(0, &info);
        var providesSamples = (info.dwFlags & (uint)_MFT_OUTPUT_STREAM_INFO_FLAGS.MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;
        IMFSample* own = null;
        var output = default(MFT_OUTPUT_DATA_BUFFER);
        try
        {
            if (!providesSamples)
            {
                own = MfInterop.CreateSample(new byte[Math.Max(info.cbSize, 1)], 0, 0);
                output.pSample = own;
            }

            uint status;
            try
            {
                transform->ProcessOutput(0, 1, &output, &status);
            }
            catch (COMException ex) when (ex.HResult == Windows.Win32.Foundation.HRESULT.MF_E_TRANSFORM_STREAM_CHANGE.Value)
            {
                streamChanged = true;
                return null;
            }
            catch (COMException ex) when (ex.HResult == Windows.Win32.Foundation.HRESULT.MF_E_TRANSFORM_NEED_MORE_INPUT.Value)
            {
                return null;
            }

            IMFMediaType* current = null;
            try
            {
                transform->GetOutputCurrentType(0, &current);
                var size = MfInterop.GetUInt64((IMFAttributes*)current, MfNative.MF_MT_FRAME_SIZE, MfInterop.Pack((uint)width, (uint)height));
                var codedWidth = (int)(size >> 32);
                var codedHeight = (int)(size & 0xFFFFFFFF);
                var stride = unchecked((int)MfInterop.GetUInt32((IMFAttributes*)current, MfNative.MF_MT_DEFAULT_STRIDE, (uint)codedWidth));
                var bytes = MfInterop.ReadSampleBytes(output.pSample);
                var pitch = Math.Abs(stride);
                var expected = (long)pitch * codedHeight * 3 / 2;
                if (bytes.Length < expected)
                {
                    // Some decoders report the display size; derive the pitch-aligned height from the buffer length.
                    codedHeight = (int)(bytes.Length * 2L / 3 / pitch);
                }

                return Nv12Converter.ToBgra(bytes, pitch, pitch * codedHeight, Math.Min(width, codedWidth), Math.Min(height, codedHeight));
            }
            finally
            {
                MfInterop.Release(ref current);
            }
        }
        finally
        {
            if (output.pSample is not null && output.pSample != own)
            {
                MfInterop.Release(ref output.pSample);
            }

            MfInterop.Release(ref own);
            if (output.pEvents is not null)
            {
                MfInterop.Release(ref output.pEvents);
            }
        }
    }
}
