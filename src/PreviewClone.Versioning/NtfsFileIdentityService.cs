using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Versioning.Interop;
using PreviewClone.Versioning.Internal;

namespace PreviewClone.Versioning;

/// <summary>
/// <see cref="IFileIdentityService"/> over the Win32 file-id APIs (M3-DESIGN §8). The file is opened with
/// <c>CreateFileW</c> for <c>FILE_READ_ATTRIBUTES</c> only, full sharing and <c>FILE_FLAG_BACKUP_SEMANTICS</c> (so files
/// held open by other programs, and directories, still resolve), then <c>GetFileInformationByHandleEx(FileIdInfo)</c> supplies
/// the 128-bit id and 64-bit volume serial number, with <c>GetFileInformationByHandle</c> (64-bit index) as the fallback.
/// Files on network drives/UNC shares or on file systems without stable ids (anything but NTFS and ReFS: FAT and exFAT
/// derive ids from directory positions) get a path-keyed identity (<see cref="FileIdentity.FromPath"/>), which does not
/// follow renames. The handle is always released before returning.
/// </summary>
public sealed class NtfsFileIdentityService : IFileIdentityService
{
    private readonly ILogger _logger;

    /// <summary>Initializes a new instance of the <see cref="NtfsFileIdentityService"/> class.</summary>
    /// <param name="logger">The logger.</param>
    public NtfsFileIdentityService(ILogger<NtfsFileIdentityService>? logger = null)
    {
        _logger = (ILogger?)logger ?? NullLogger.Instance;
    }

    /// <summary>Returns whether a file system (as reported by <c>GetVolumeInformationByHandleW</c>) keeps file ids across renames.</summary>
    /// <param name="fileSystemName">The file system name, e.g. <c>NTFS</c>.</param>
    /// <returns><see langword="true"/> for NTFS and ReFS.</returns>
    public static bool HasStableFileIds(string? fileSystemName)
        => string.Equals(fileSystemName, "NTFS", StringComparison.OrdinalIgnoreCase) || string.Equals(fileSystemName, "ReFS", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc />
    /// <remarks>Returns <see langword="null"/> for blank or invalid paths and for files that do not exist.</remarks>
    public FileIdentity? TryGetIdentity(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        string full;
        try
        {
            full = VersionPaths.Normalize(path);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or IOException)
        {
            return null;
        }

        if (!File.Exists(full) && !Directory.Exists(full))
        {
            return null;
        }

        if (VersionPaths.IsUnc(full) || IsRemoteDrive(full))
        {
            return FileIdentity.FromPath(full);
        }

        using var handle = NativeMethods.CreateFile(
            VersionPaths.ToNative(full), NativeMethods.FileReadAttributes, NativeMethods.FileShareAll, 0, NativeMethods.OpenExisting, NativeMethods.FileFlagBackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            _logger.LogDebug("Could not open {Path} for its file id (Win32 error {Error}); using a path-keyed identity.", full, error);
            return File.Exists(full) || Directory.Exists(full) ? FileIdentity.FromPath(full) : null;
        }

        if (!HasStableFileIds(GetFileSystemName(handle)))
        {
            return FileIdentity.FromPath(full);
        }

        return TryGetFileIdInfo(handle) ?? TryGetFileIndex(handle) ?? FileIdentity.FromPath(full);
    }

    private static bool IsRemoteDrive(string full)
    {
        var root = Path.GetPathRoot(full);
        return !string.IsNullOrEmpty(root) && NativeMethods.GetDriveType(root.EndsWith('\\') ? root : root + "\\") == NativeMethods.DriveRemote;
    }

    private static unsafe string? GetFileSystemName(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        var name = stackalloc char[NativeMethods.VolumeNameBufferLength];
        uint serial = 0, maxComponent = 0, flags = 0;
        if (!NativeMethods.GetVolumeInformationByHandle(handle, null, 0, &serial, &maxComponent, &flags, name, NativeMethods.VolumeNameBufferLength))
        {
            return null;
        }

        return new string(name);
    }

    private static unsafe FileIdentity? TryGetFileIdInfo(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        NativeMethods.FileIdInfo info;
        if (!NativeMethods.GetFileInformationByHandleEx(handle, NativeMethods.FileIdInfoClass, &info, (uint)sizeof(NativeMethods.FileIdInfo)))
        {
            return null;
        }

        // FILE_ID_128 is little-endian on disk: bytes 0–7 are the low half (the NTFS 64-bit file reference).
        var bytes = new ReadOnlySpan<byte>(info.FileId, 16);
        var lo = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes);
        var hi = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(bytes[8..]);
        if (lo == 0 && hi == 0)
        {
            return null;
        }

        return new FileIdentity(info.VolumeSerialNumber, new UInt128(hi, lo));
    }

    private static unsafe FileIdentity? TryGetFileIndex(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        NativeMethods.ByHandleFileInformation info;
        if (!NativeMethods.GetFileInformationByHandle(handle, &info))
        {
            return null;
        }

        var index = ((ulong)info.FileIndexHigh << 32) | info.FileIndexLow;
        return index == 0 ? null : new FileIdentity(info.VolumeSerialNumber, new UInt128(0, index));
    }
}
