using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace PreviewClone.Scene3D.Export.MediaFoundation;

/// <summary>One Media Foundation transform found by <c>MFTEnumEx</c>.</summary>
/// <param name="FriendlyName">The transform's friendly name.</param>
/// <param name="IsHardware">Whether it is a hardware (GPU) transform.</param>
internal sealed record MediaFoundationCodecInfo(string FriendlyName, bool IsHardware);

/// <summary>Enumerates the video encoders and decoders Media Foundation offers on this machine (cached per subtype).</summary>
internal static unsafe class MediaFoundationCodecs
{
    /// <summary>The exact reason the spatial photo export gives without an HEVC encoder (M4-DESIGN §9).</summary>
    public const string HevcEncoderMissingReason = "needs an HEVC encoder (HEVC Video Extensions or GPU encoder)";

    /// <summary>The reason the movie export gives without an H.264 encoder.</summary>
    public const string H264EncoderMissingReason = "needs an H.264 encoder (Media Foundation H.264 encoder or GPU encoder)";

    private static readonly Lock s_gate = new();
    private static readonly Dictionary<(Guid, bool), IReadOnlyList<MediaFoundationCodecInfo>> s_cache = [];

    /// <summary>Returns the encoders that take NV12 and produce <paramref name="outputSubtype"/> (hardware first).</summary>
    /// <param name="outputSubtype">The compressed subtype (H.264, HEVC).</param>
    /// <returns>The encoders; empty when Media Foundation or the codec is missing.</returns>
    public static IReadOnlyList<MediaFoundationCodecInfo> FindVideoEncoders(Guid outputSubtype) => Find(outputSubtype, encoder: true);

    /// <summary>Returns the synchronous decoders that take <paramref name="inputSubtype"/> (software first; async hardware decoders are skipped).</summary>
    /// <param name="inputSubtype">The compressed subtype.</param>
    /// <returns>The decoders.</returns>
    public static IReadOnlyList<MediaFoundationCodecInfo> FindVideoDecoders(Guid inputSubtype) => Find(inputSubtype, encoder: false);

    /// <summary>Activates the first synchronous decoder for a subtype.</summary>
    /// <param name="inputSubtype">The compressed subtype.</param>
    /// <param name="name">Receives the decoder's friendly name.</param>
    /// <returns>The transform (release it), or <see langword="null"/> when there is none.</returns>
    public static IMFTransform* ActivateDecoder(Guid inputSubtype, out string? name)
    {
        name = null;
        var input = new MFT_REGISTER_TYPE_INFO { guidMajorType = MfNative.MFMediaType_Video, guidSubtype = inputSubtype };
        IMFActivate** activates = null;
        uint count = 0;
        var flags = MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER;
        if (MfNative.MFTEnumEx(MfNative.MFT_CATEGORY_VIDEO_DECODER, flags, &input, null, &activates, &count).Failed)
        {
            return null;
        }

        IMFTransform* transform = null;
        try
        {
            for (uint i = 0; i < count && transform is null; i++)
            {
                try
                {
                    var iid = IMFTransform.IID_Guid;
                    transform = (IMFTransform*)activates[i]->ActivateObject(&iid);
                    name = MfInterop.GetString((IMFAttributes*)activates[i], MfNative.MFT_FRIENDLY_NAME_Attribute) ?? "Media Foundation decoder";
                }
                catch (COMException)
                {
                    // Try the next decoder (a Store codec may refuse to activate outside its package).
                }
            }
        }
        finally
        {
            for (uint i = 0; i < count; i++)
            {
                activates[i]->Release();
            }

            MfNative.CoTaskMemFree(activates);
        }

        return transform;
    }

    private static IReadOnlyList<MediaFoundationCodecInfo> Find(Guid subtype, bool encoder)
    {
        lock (s_gate)
        {
            if (s_cache.TryGetValue((subtype, encoder), out var cached))
            {
                return cached;
            }
        }

        var found = new List<MediaFoundationCodecInfo>();
        try
        {
            using var lease = MediaFoundationLease.Start();
            if (encoder)
            {
                Enumerate(subtype, encoder, MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER, hardware: true, found);
            }

            Enumerate(subtype, encoder, MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_LOCALMFT | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER, hardware: false, found);
        }
        catch (Exception ex) when (ex is COMException or DllNotFoundException or EntryPointNotFoundException)
        {
            // Media Foundation itself is missing (N edition without the Media Feature Pack): no codecs.
        }

        IReadOnlyList<MediaFoundationCodecInfo> result = found.AsReadOnly();
        lock (s_gate)
        {
            s_cache[(subtype, encoder)] = result;
        }

        return result;
    }

    private static void Enumerate(Guid subtype, bool encoder, MFT_ENUM_FLAG flags, bool hardware, List<MediaFoundationCodecInfo> found)
    {
        var uncompressed = new MFT_REGISTER_TYPE_INFO { guidMajorType = MfNative.MFMediaType_Video, guidSubtype = MfNative.MFVideoFormat_NV12 };
        var compressed = new MFT_REGISTER_TYPE_INFO { guidMajorType = MfNative.MFMediaType_Video, guidSubtype = subtype };
        IMFActivate** activates = null;
        uint count = 0;
        var hr = encoder
            ? MfNative.MFTEnumEx(MfNative.MFT_CATEGORY_VIDEO_ENCODER, flags, &uncompressed, &compressed, &activates, &count)
            : MfNative.MFTEnumEx(MfNative.MFT_CATEGORY_VIDEO_DECODER, flags, &compressed, null, &activates, &count);
        if (hr.Failed || activates is null)
        {
            return;
        }

        try
        {
            for (uint i = 0; i < count; i++)
            {
                var name = MfInterop.GetString((IMFAttributes*)activates[i], MfNative.MFT_FRIENDLY_NAME_Attribute) ?? (hardware ? "Hardware video codec" : "Media Foundation video codec");
                found.Add(new MediaFoundationCodecInfo(name, hardware));
            }
        }
        finally
        {
            for (uint i = 0; i < count; i++)
            {
                activates[i]->Release();
            }

            MfNative.CoTaskMemFree(activates);
        }
    }
}
