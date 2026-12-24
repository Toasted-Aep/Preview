using System.Globalization;
using SharpGen.Runtime;

namespace PreviewClone.Rendering.Internal;

/// <summary>DXGI/D3D12 HRESULTs that signal device loss, and helpers to classify failures.</summary>
internal static class DxgiErrors
{
    /// <summary><c>DXGI_ERROR_DEVICE_REMOVED</c>.</summary>
    public const int DeviceRemoved = unchecked((int)0x887A0005);

    /// <summary><c>DXGI_ERROR_DEVICE_HUNG</c>.</summary>
    public const int DeviceHung = unchecked((int)0x887A0006);

    /// <summary><c>DXGI_ERROR_DEVICE_RESET</c>.</summary>
    public const int DeviceReset = unchecked((int)0x887A0007);

    /// <summary><c>DXGI_ERROR_DRIVER_INTERNAL_ERROR</c>.</summary>
    public const int DriverInternalError = unchecked((int)0x887A0020);

    /// <summary><c>DXGI_ERROR_NOT_FOUND</c> (end of an adapter/output enumeration).</summary>
    public const int NotFound = unchecked((int)0x887A0002);

    /// <summary>Returns <see langword="true"/> when <paramref name="hresult"/> means the device is gone.</summary>
    /// <param name="hresult">The HRESULT.</param>
    /// <returns>Whether the HRESULT signals device loss.</returns>
    public static bool IsDeviceLoss(int hresult)
        => hresult is DeviceRemoved or DeviceHung or DeviceReset or DriverInternalError;

    /// <summary>Returns <see langword="true"/> when <paramref name="exception"/> was caused by device loss.</summary>
    /// <param name="exception">The exception.</param>
    /// <returns>Whether the exception signals device loss.</returns>
    public static bool IsDeviceLoss(Exception exception)
        => exception is SharpGenException sharpGen && IsDeviceLoss(sharpGen.ResultCode.Code);

    /// <summary>Formats an HRESULT with its symbolic name when known.</summary>
    /// <param name="result">The result.</param>
    /// <returns>A diagnostic string such as <c>0x887A0005 (DXGI_ERROR_DEVICE_REMOVED)</c>.</returns>
    public static string Describe(Result result)
    {
        var name = result.Code switch
        {
            DeviceRemoved => "DXGI_ERROR_DEVICE_REMOVED",
            DeviceHung => "DXGI_ERROR_DEVICE_HUNG",
            DeviceReset => "DXGI_ERROR_DEVICE_RESET",
            DriverInternalError => "DXGI_ERROR_DRIVER_INTERNAL_ERROR",
            NotFound => "DXGI_ERROR_NOT_FOUND",
            unchecked((int)0x887A0001) => "DXGI_ERROR_INVALID_CALL",
            unchecked((int)0x80070057) => "E_INVALIDARG",
            unchecked((int)0x8007000E) => "E_OUTOFMEMORY",
            0 => "S_OK",
            _ => null,
        };

        var hex = "0x" + ((uint)result.Code).ToString("X8", CultureInfo.InvariantCulture);
        return name is null ? hex : $"{hex} ({name})";
    }
}
