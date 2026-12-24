using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace PreviewClone.Versioning.Interop;

/// <summary>Kernel32 entry points used for NTFS file identities (source-generated marshalling).</summary>
internal static partial class NativeMethods
{
    /// <summary><c>FILE_READ_ATTRIBUTES</c>: attribute-only access is not subject to other handles' share modes.</summary>
    internal const uint FileReadAttributes = 0x0080;

    /// <summary><c>FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE</c>.</summary>
    internal const uint FileShareAll = 0x0007;

    /// <summary><c>OPEN_EXISTING</c>.</summary>
    internal const uint OpenExisting = 3;

    /// <summary><c>FILE_FLAG_BACKUP_SEMANTICS</c> (also opens directories).</summary>
    internal const uint FileFlagBackupSemantics = 0x0200_0000;

    /// <summary><c>FILE_INFO_BY_HANDLE_CLASS.FileIdInfo</c>.</summary>
    internal const int FileIdInfoClass = 18;

    /// <summary><c>DRIVE_REMOTE</c>.</summary>
    internal const uint DriveRemote = 4;

    /// <summary><c>MAX_PATH + 1</c>, the documented buffer size of <c>GetVolumeInformationByHandleW</c>'s strings.</summary>
    internal const int VolumeNameBufferLength = 261;

    [LibraryImport("kernel32.dll", EntryPoint = "CreateFileW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    internal static partial SafeFileHandle CreateFile(
        string fileName, uint desiredAccess, uint shareMode, nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetFileInformationByHandleEx(SafeFileHandle file, int fileInformationClass, void* fileInformation, uint bufferSize);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetFileInformationByHandle(SafeFileHandle file, ByHandleFileInformation* fileInformation);

    [LibraryImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static unsafe partial bool GetVolumeInformationByHandle(
        SafeFileHandle file, char* volumeNameBuffer, uint volumeNameSize, uint* volumeSerialNumber, uint* maximumComponentLength, uint* fileSystemFlags, char* fileSystemNameBuffer, uint fileSystemNameSize);

    [LibraryImport("kernel32.dll", EntryPoint = "GetDriveTypeW", StringMarshalling = StringMarshalling.Utf16)]
    internal static partial uint GetDriveType(string rootPathName);

    /// <summary><c>FILE_ID_INFO</c>: 64-bit volume serial number + 128-bit file id.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal unsafe struct FileIdInfo
    {
        public ulong VolumeSerialNumber;
        public fixed byte FileId[16];
    }

    /// <summary><c>BY_HANDLE_FILE_INFORMATION</c> (FILETIMEs as DWORD pairs to keep the native 4-byte packing).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }
}
