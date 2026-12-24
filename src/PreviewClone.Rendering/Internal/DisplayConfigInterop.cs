using System.Runtime.InteropServices;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// P/Invoke for the Connecting and Configuring Displays (CCD) API used to read the per-monitor SDR white level
/// (<c>DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL</c>), which DXGI does not expose.
/// </summary>
internal static unsafe partial class DisplayConfigInterop
{
    /// <summary><c>QDC_ONLY_ACTIVE_PATHS</c>.</summary>
    public const uint QdcOnlyActivePaths = 0x00000002;

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME</c>.</summary>
    public const int DeviceInfoGetSourceName = 1;

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_GET_SDR_WHITE_LEVEL</c>.</summary>
    public const int DeviceInfoGetSdrWhiteLevel = 11;

    /// <summary><c>ERROR_SUCCESS</c>.</summary>
    public const int ErrorSuccess = 0;

    /// <summary><c>ERROR_INSUFFICIENT_BUFFER</c>.</summary>
    public const int ErrorInsufficientBuffer = 122;

    [LibraryImport("user32.dll")]
    public static partial int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [LibraryImport("user32.dll")]
    public static partial int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        DisplayConfigPathInfo* pathArray,
        ref uint numModeInfoArrayElements,
        DisplayConfigModeInfo* modeInfoArray,
        nint currentTopologyId);

    [LibraryImport("user32.dll")]
    public static partial int DisplayConfigGetDeviceInfo(DisplayConfigDeviceInfoHeader* requestPacket);

    /// <summary>
    /// Reads the SDR white level of every active display path, keyed by the GDI source device name (for example
    /// <c>\\.\DISPLAY1</c>, the same string as <c>DXGI_OUTPUT_DESC1.DeviceName</c>).
    /// </summary>
    /// <returns>The raw <c>SDRWhiteLevel</c> values (1000 = 80 nits) by device name; empty when the query fails.</returns>
    public static Dictionary<string, uint> QuerySdrWhiteLevels()
    {
        var levels = new Dictionary<string, uint>(StringComparer.OrdinalIgnoreCase);
        DisplayConfigPathInfo[] paths;
        uint pathCount;
        for (var attempt = 0; ; attempt++)
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out pathCount, out var modeCount) != ErrorSuccess || pathCount == 0)
            {
                return levels;
            }

            paths = new DisplayConfigPathInfo[pathCount];
            var modes = new DisplayConfigModeInfo[Math.Max(1u, modeCount)];
            int result;
            fixed (DisplayConfigPathInfo* pathPointer = paths)
            fixed (DisplayConfigModeInfo* modePointer = modes)
            {
                result = QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, pathPointer, ref modeCount, modePointer, 0);
            }

            if (result == ErrorSuccess)
            {
                break;
            }

            // The topology changed between the two calls: size the buffers again (bounded).
            if (result != ErrorInsufficientBuffer || attempt >= 3)
            {
                return levels;
            }
        }

        for (var i = 0; i < pathCount; i++)
        {
            ref readonly var path = ref paths[i];
            var source = new DisplayConfigSourceDeviceName
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DeviceInfoGetSourceName,
                    Size = (uint)sizeof(DisplayConfigSourceDeviceName),
                    AdapterIdLow = path.SourceAdapterIdLow,
                    AdapterIdHigh = path.SourceAdapterIdHigh,
                    Id = path.SourceId,
                },
            };
            if (DisplayConfigGetDeviceInfo(&source.Header) != ErrorSuccess)
            {
                continue;
            }

            var white = new DisplayConfigSdrWhiteLevel
            {
                Header = new DisplayConfigDeviceInfoHeader
                {
                    Type = DeviceInfoGetSdrWhiteLevel,
                    Size = (uint)sizeof(DisplayConfigSdrWhiteLevel),
                    AdapterIdLow = path.TargetAdapterIdLow,
                    AdapterIdHigh = path.TargetAdapterIdHigh,
                    Id = path.TargetId,
                },
            };
            if (DisplayConfigGetDeviceInfo(&white.Header) != ErrorSuccess)
            {
                continue;
            }

            var name = new string(source.ViewGdiDeviceName, 0, 32).TrimEnd('\0');
            if (name.Length > 0)
            {
                levels[name] = white.SdrWhiteLevel;
            }
        }

        return levels;
    }

    /// <summary><c>DISPLAYCONFIG_PATH_INFO</c> (72 bytes): source info (20), target info (48), flags (4).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DisplayConfigPathInfo
    {
        public uint SourceAdapterIdLow;
        public int SourceAdapterIdHigh;
        public uint SourceId;
        public uint SourceModeInfoIdx;
        public uint SourceStatusFlags;
        public uint TargetAdapterIdLow;
        public int TargetAdapterIdHigh;
        public uint TargetId;
        public uint TargetModeInfoIdx;
        public int OutputTechnology;
        public int Rotation;
        public int Scaling;
        public uint RefreshRateNumerator;
        public uint RefreshRateDenominator;
        public int ScanLineOrdering;
        public int TargetAvailable;
        public uint TargetStatusFlags;
        public uint Flags;
    }

    /// <summary><c>DISPLAYCONFIG_MODE_INFO</c> (64 bytes; the mode union is opaque here).</summary>
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    public struct DisplayConfigModeInfo
    {
        public int InfoType;
        public uint Id;
        public uint AdapterIdLow;
        public int AdapterIdHigh;
    }

    /// <summary><c>DISPLAYCONFIG_DEVICE_INFO_HEADER</c> (20 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DisplayConfigDeviceInfoHeader
    {
        public int Type;
        public uint Size;
        public uint AdapterIdLow;
        public int AdapterIdHigh;
        public uint Id;
    }

    /// <summary><c>DISPLAYCONFIG_SOURCE_DEVICE_NAME</c> (84 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DisplayConfigSourceDeviceName
    {
        public DisplayConfigDeviceInfoHeader Header;
        public fixed char ViewGdiDeviceName[32];
    }

    /// <summary><c>DISPLAYCONFIG_SDR_WHITE_LEVEL</c> (24 bytes).</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DisplayConfigSdrWhiteLevel
    {
        public DisplayConfigDeviceInfoHeader Header;
        public uint SdrWhiteLevel;
    }
}
