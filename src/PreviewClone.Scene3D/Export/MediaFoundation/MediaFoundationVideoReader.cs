using System.Runtime.InteropServices;
using PreviewClone.Core.Documents;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>What Media Foundation reads back from a movie file.</summary>
/// <param name="Subtype">The native video subtype (for example <c>MFVideoFormat_H264</c>).</param>
/// <param name="Width">The frame width.</param>
/// <param name="Height">The frame height.</param>
/// <param name="FramesPerSecond">The native frame rate (0 when unknown).</param>
/// <param name="FrameCount">The number of video samples.</param>
/// <param name="DecodedFrames">The first decoded frames (BGRA8, opaque), when decoding was requested.</param>
internal sealed record VideoFileProbe(Guid Subtype, int Width, int Height, double FramesPerSecond, int FrameCount, IReadOnlyList<ImageFrameBuffer> DecodedFrames)
{
    /// <summary>Gets a value indicating whether the stream is H.264.</summary>
    public bool IsH264 => Subtype == MfNative.MFVideoFormat_H264;
}

/// <summary>
/// Reads a movie back through the Media Foundation source reader (export verification, M4-DESIGN §9): native type, frame
/// count and, optionally, the first frames decoded to RGB32 by the reader's video processor.
/// </summary>
internal static unsafe class MediaFoundationVideoReader
{
    /// <summary>Probes a movie file.</summary>
    /// <param name="path">The file.</param>
    /// <param name="decodeFrames">How many leading frames to decode (0 = count compressed samples only).</param>
    /// <returns>The probe.</returns>
    /// <exception cref="COMException">Media Foundation cannot open or read the file.</exception>
    public static VideoFileProbe Probe(string path, int decodeFrames = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var lease = MediaFoundationLease.Start();
        IMFAttributes* attributes = null;
        IMFSourceReader* reader = null;
        IMFMediaType* native = null;
        IMFMediaType* rgb = null;
        IMFMediaType* current = null;
        try
        {
            attributes = MfInterop.CreateAttributes(1);
            if (decodeFrames > 0)
            {
                MfInterop.SetUInt32(attributes, MfNative.MF_SOURCE_READER_ENABLE_VIDEO_PROCESSING, 1);
            }

            MfNative.MFCreateSourceReaderFromURL(path, attributes, &reader).ThrowOnFailure();
            reader->GetNativeMediaType(MfInterop.FirstVideoStream, 0, &native);
            var subtype = MfInterop.GetGuid((IMFAttributes*)native, MfNative.MF_MT_SUBTYPE);
            var size = MfInterop.GetUInt64((IMFAttributes*)native, MfNative.MF_MT_FRAME_SIZE, 0);
            var rate = MfInterop.GetUInt64((IMFAttributes*)native, MfNative.MF_MT_FRAME_RATE, 0);
            var width = (int)(size >> 32);
            var height = (int)(size & 0xFFFFFFFF);
            var fps = (rate & 0xFFFFFFFF) == 0 ? 0 : (rate >> 32) / (double)(rate & 0xFFFFFFFF);

            var decoded = new List<ImageFrameBuffer>();
            var stride = width * 4;
            if (decodeFrames > 0)
            {
                rgb = MfInterop.CreateVideoType(MfNative.MFVideoFormat_RGB32, 0, 0, 0, 0);
                reader->SetCurrentMediaType(MfInterop.FirstVideoStream, null, rgb);
                reader->GetCurrentMediaType(MfInterop.FirstVideoStream, &current);
                stride = unchecked((int)MfInterop.GetUInt32((IMFAttributes*)current, MfNative.MF_MT_DEFAULT_STRIDE, (uint)(width * 4)));
            }

            var frames = 0;
            while (true)
            {
                uint actual;
                uint flags;
                long timestamp;
                IMFSample* sample = null;
                reader->ReadSample(MfInterop.FirstVideoStream, 0, &actual, &flags, &timestamp, &sample);
                try
                {
                    if (sample is not null)
                    {
                        frames++;
                        if (decoded.Count < decodeFrames)
                        {
                            decoded.Add(ToBgra(sample, width, height, stride));
                        }
                    }
                }
                finally
                {
                    MfInterop.Release(ref sample);
                }

                if ((flags & (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ENDOFSTREAM) != 0
                    || (flags & (uint)MF_SOURCE_READER_FLAG.MF_SOURCE_READERF_ERROR) != 0)
                {
                    break;
                }
            }

            return new VideoFileProbe(subtype, width, height, fps, frames, decoded);
        }
        finally
        {
            MfInterop.Release(ref current);
            MfInterop.Release(ref rgb);
            MfInterop.Release(ref native);
            MfInterop.Release(ref reader);
            MfInterop.Release(ref attributes);
        }
    }

    private static ImageFrameBuffer ToBgra(IMFSample* sample, int width, int height, int defaultStride)
    {
        IMFMediaBuffer* buffer = null;
        IMF2DBuffer* buffer2D = null;
        try
        {
            sample->ConvertToContiguousBuffer(&buffer);
            var frame = ImageFrameBuffer.Create(width, height, PixelFormatKind.Bgra8Premultiplied);
            var iid = IMF2DBuffer.IID_Guid;
            void* query;
            if (((Windows.Win32.System.Com.IUnknown*)buffer)->QueryInterface(&iid, &query).Succeeded)
            {
                buffer2D = (IMF2DBuffer*)query;
                byte* scan0;
                int pitch;
                buffer2D->Lock2D(&scan0, &pitch);
                try
                {
                    Copy(scan0, pitch, frame);
                }
                finally
                {
                    buffer2D->Unlock2D();
                }
            }
            else
            {
                byte* data;
                uint length;
                buffer->Lock(&data, null, &length);
                try
                {
                    // A negative default stride means bottom-up rows: scan line 0 is the last row in memory.
                    var start = defaultStride < 0 ? data + ((long)(height - 1) * -defaultStride) : data;
                    Copy(start, defaultStride, frame);
                }
                finally
                {
                    buffer->Unlock();
                }
            }

            return frame;
        }
        finally
        {
            MfInterop.Release(ref buffer2D);
            MfInterop.Release(ref buffer);
        }
    }

    private static void Copy(byte* scan0, int pitch, ImageFrameBuffer frame)
    {
        for (var y = 0; y < frame.Height; y++)
        {
            var source = new ReadOnlySpan<byte>(scan0 + ((long)y * pitch), frame.Width * 4);
            var target = frame.GetRow(y);
            source.CopyTo(target);
            for (var x = 3; x < target.Length; x += 4)
            {
                target[x] = 255; // RGB32 is X8R8G8B8: the fourth byte is undefined.
            }
        }
    }
}
