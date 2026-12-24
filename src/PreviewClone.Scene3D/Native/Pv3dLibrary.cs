using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace PreviewClone.Scene3D.Native;

/// <summary>A failure reported by the native engine (a <c>pv3d_status</c> other than <c>PV3D_OK</c>).</summary>
public sealed class Scene3DNativeException : IOException
{
    /// <summary>Initializes a new instance of the <see cref="Scene3DNativeException"/> class.</summary>
    /// <param name="status">The native status code.</param>
    /// <param name="message">The message.</param>
    public Scene3DNativeException(int status, string message)
        : base(message)
    {
        Status = status;
    }

    /// <summary>Gets the native <c>pv3d_status</c> code.</summary>
    public int Status { get; }

    /// <summary>Gets a value indicating whether the asset guard refused a path (<c>PV3D_E_ACCESS_DENIED</c>).</summary>
    public bool IsAccessDenied => Status == Pv3d.AccessDenied;

    /// <summary>Gets a value indicating whether another program changed the document's file (<c>PV3D_E_CONFLICT</c>).</summary>
    public bool IsConflict => Status == Pv3d.Conflict;

    /// <summary>
    /// Gets a value indicating whether the engine stopped after a native fault (<c>PV3D_E_FAULTED</c>): every later 3D call
    /// fails the same way until the App is restarted. Other documents are not affected.
    /// </summary>
    public bool IsEngineFaulted => Status == Pv3d.Faulted;
}

/// <summary>
/// Locates, loads and initialises <c>Preview3DEngine.dll</c> once per process (M4-DESIGN §3, §4). The DLL is loaded by
/// absolute path, and its dependencies come from its own folder or System32 only, never from the current folder or
/// <c>PATH</c>. The candidates are, in order: an explicit directory (<see cref="Scene3DEngineOptions.NativeDirectory"/>; debug
/// builds also read the <c>PREVIEWCLONE_PV3D_DIR</c> environment variable), <c>&lt;app&gt;/3d/</c>, and the app folder. Only x64
/// processes load it; ARM64 builds ship no native engine.
/// </summary>
internal static unsafe partial class Pv3dLibrary
{
    /// <summary>The DLL file name.</summary>
    public const string FileName = "Preview3DEngine.dll";

#if DEBUG
    /// <summary>The environment variable that overrides the DLL directory (developer runs; ignored by release builds).</summary>
    public const string DirectoryEnvironmentVariable = "PREVIEWCLONE_PV3D_DIR";
#endif

    private const uint LoadLibrarySearchDllLoadDir = 0x100;
    private const uint LoadLibrarySearchSystem32 = 0x800;

    private static readonly object s_gate = new();
    private static bool s_resolverInstalled;
    private static nint s_handle;
    private static string? s_directory;
    private static string? s_failure;
    private static uint s_capabilities;

    /// <summary>Gets the folder the DLL was loaded from, or <see langword="null"/>.</summary>
    public static string? LoadedDirectory => s_directory;

    /// <summary>Gets the <c>PV3D_CAP_*</c> bits after a successful <see cref="TryInitialize"/>.</summary>
    public static uint Capabilities => s_capabilities;

    /// <summary>
    /// Loads and initialises the engine (idempotent; the first successful directory wins for the process).
    /// </summary>
    /// <param name="explicitDirectory">An explicit directory to try first, or <see langword="null"/>.</param>
    /// <param name="reason">Why the engine is unavailable.</param>
    /// <returns>Whether the engine is loaded and initialised.</returns>
    public static bool TryInitialize(string? explicitDirectory, out string? reason)
    {
        lock (s_gate)
        {
            if (s_handle != 0)
            {
                reason = null;
                return true;
            }

            if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                reason = PreviewClone.Core.Abstractions.Scene3D.Scene3DEngineCapabilities.Arm64Reason;
                return false;
            }

            if (s_failure is not null && explicitDirectory is null)
            {
                reason = s_failure;
                return false;
            }

            var tried = new List<string>();
            foreach (var directory in CandidateDirectories(explicitDirectory))
            {
                var path = Path.Combine(directory, FileName);
                if (!File.Exists(path))
                {
                    tried.Add(directory);
                    continue;
                }

                if (!File.Exists(Path.Combine(directory, DocumentCheck.FileName)))
                {
                    s_failure = $"The 3D engine at {directory} is incomplete ({DocumentCheck.FileName} is missing).";
                    reason = s_failure;
                    return false;
                }

                var handle = LoadLibraryEx(path, 0, LoadLibrarySearchDllLoadDir | LoadLibrarySearchSystem32);
                if (handle == 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    s_failure = $"The 3D engine at {path} could not be loaded: {Marshal.GetPInvokeErrorMessage(error)} ({error}).";
                    reason = s_failure;
                    return false;
                }

                s_handle = handle;
                s_directory = directory;
                InstallResolver();
                try
                {
                    if (NativeUsdBindings.pv3d_abi_version() != Pv3d.AbiVersion)
                    {
                        throw new Scene3DNativeException(Pv3d.Unsupported, $"The 3D engine at {path} has ABI {NativeUsdBindings.pv3d_abi_version()}, expected {Pv3d.AbiVersion}.");
                    }

                    Check(NativeUsdBindings.pv3d_init(directory), "Initialising the 3D engine");
                    uint caps;
                    Check(NativeUsdBindings.pv3d_capabilities(&caps), "Querying the 3D engine");
                    s_capabilities = caps;
                }
                catch (Exception ex) when (ex is Scene3DNativeException or EntryPointNotFoundException or DllNotFoundException)
                {
                    s_failure = ex.Message;
                    s_handle = 0;
                    s_directory = null;
                    reason = s_failure;
                    return false;
                }

                reason = null;
                return true;
            }

            s_failure = "The 3D engine (Preview3DEngine.dll) is not installed next to the app.";
            reason = s_failure;
            return false;
        }
    }

    /// <summary>Throws the exception that matches a failed status, with the native message of the calling thread.</summary>
    /// <param name="status">The status.</param>
    /// <param name="context">What was being done (prefixes the message).</param>
    public static void Check(int status, string context)
    {
        if (status != Pv3d.Ok)
        {
            throw CreateException(status, context);
        }
    }

    /// <summary>Creates the exception for a failed status (reads <c>pv3d_last_error_utf8</c> on the calling thread).</summary>
    /// <param name="status">The status.</param>
    /// <param name="context">What was being done.</param>
    /// <returns>The exception.</returns>
    public static Exception CreateException(int status, string context)
    {
        var detail = LastError();
        var message = string.IsNullOrEmpty(detail) ? $"{context} failed ({StatusName(status)})." : $"{context} failed: {detail}";
        return status switch
        {
            Pv3d.InvalidArgument => new ArgumentException(message),
            Pv3d.NotFound => new Scene3DNativeException(status, message),
            Pv3d.Unsupported => new NotSupportedException(message),
            Pv3d.InvalidOperation => new InvalidOperationException(message),
            _ => new Scene3DNativeException(status, message),
        };
    }

    /// <summary>Returns the last native error message of the calling thread.</summary>
    /// <returns>The message ("" when none).</returns>
    public static string LastError()
    {
        if (s_handle == 0)
        {
            return string.Empty;
        }

        var text = NativeUsdBindings.pv3d_last_error_utf8();
        return text is null ? string.Empty : Marshal.PtrToStringUTF8((nint)text) ?? string.Empty;
    }

    /// <summary>Returns the symbolic name of a status code.</summary>
    /// <param name="status">The status.</param>
    /// <returns>The name.</returns>
    public static string StatusName(int status) => status switch
    {
        Pv3d.Ok => "OK",
        Pv3d.InvalidArgument => "invalid argument",
        Pv3d.InvalidHandle => "invalid handle",
        Pv3d.NotInitialized => "not initialised",
        Pv3d.NotFound => "not found",
        Pv3d.Io => "I/O error",
        Pv3d.Unsupported => "unsupported",
        Pv3d.BufferTooSmall => "buffer too small",
        Pv3d.Budget => "budget exceeded",
        Pv3d.AccessDenied => "access denied by the asset guard",
        Pv3d.Unavailable => "unavailable",
        Pv3d.WrongThread => "wrong thread",
        Pv3d.InvalidOperation => "invalid operation",
        Pv3d.Conflict => "changed by another program",
        Pv3d.Faulted => "engine stopped",
        _ => "internal error",
    };

    /// <summary>Encodes strings as a packed list ("a\0b\0").</summary>
    /// <param name="items">The strings.</param>
    /// <returns>The bytes (terminators included).</returns>
    public static byte[] Pack(IReadOnlyCollection<string> items)
    {
        var size = 0;
        foreach (var item in items)
        {
            size += Encoding.UTF8.GetByteCount(item) + 1;
        }

        var bytes = new byte[Math.Max(size, 1)];
        var offset = 0;
        foreach (var item in items)
        {
            offset += Encoding.UTF8.GetBytes(item, 0, item.Length, bytes, offset);
            bytes[offset++] = 0;
        }

        return bytes;
    }

    /// <summary>Decodes a packed list.</summary>
    /// <param name="bytes">The bytes.</param>
    /// <returns>The strings.</returns>
    public static List<string> Unpack(ReadOnlySpan<byte> bytes)
    {
        var list = new List<string>();
        while (!bytes.IsEmpty)
        {
            var end = bytes.IndexOf((byte)0);
            if (end < 0)
            {
                end = bytes.Length;
            }

            list.Add(Encoding.UTF8.GetString(bytes[..end]));
            bytes = end < bytes.Length ? bytes[(end + 1)..] : [];
        }

        return list;
    }

    /// <summary>Encodes one NUL-terminated UTF-8 string.</summary>
    /// <param name="text">The text.</param>
    /// <returns>The bytes.</returns>
    public static byte[] Utf8Z(string text)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(text) + 1];
        Encoding.UTF8.GetBytes(text, 0, text.Length, bytes, 0);
        return bytes;
    }

    /// <summary>A native call that fills a caller byte buffer with the two-call protocol.</summary>
    /// <param name="buffer">The buffer (or null).</param>
    /// <param name="capacity">The capacity in bytes.</param>
    /// <param name="required">Receives the size needed.</param>
    /// <returns>The status.</returns>
    public delegate int TextCall(byte* buffer, uint capacity, uint* required);

    /// <summary>Runs a two-call text function: first into a stack buffer, again with the required size when too small.</summary>
    /// <param name="call">The call.</param>
    /// <param name="context">What is being done (exception message).</param>
    /// <returns>The packed strings.</returns>
    public static List<string> CallPacked(TextCall call, string context)
    {
        const int StackSize = 1024;
        var stack = stackalloc byte[StackSize];
        uint required = 0;
        var status = call(stack, StackSize, &required);
        if (status == Pv3d.Ok)
        {
            return Unpack(new ReadOnlySpan<byte>(stack, (int)Math.Min(required, StackSize)));
        }

        if (status != Pv3d.BufferTooSmall)
        {
            throw CreateException(status, context);
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var heap = new byte[Math.Max(required, 1u)];
            fixed (byte* buffer = heap)
            {
                var capacity = (uint)heap.Length;
                status = call(buffer, capacity, &required);
                if (status == Pv3d.Ok)
                {
                    return Unpack(heap.AsSpan(0, (int)Math.Min(required, capacity)));
                }
            }

            if (status != Pv3d.BufferTooSmall)
            {
                throw CreateException(status, context);
            }
        }

        throw CreateException(Pv3d.BufferTooSmall, context);
    }

    /// <summary>Runs a two-call text function and returns the first string ("" when empty).</summary>
    /// <param name="call">The call.</param>
    /// <param name="context">What is being done.</param>
    /// <returns>The string.</returns>
    public static string CallText(TextCall call, string context)
    {
        var list = CallPacked(call, context);
        return list.Count > 0 ? list[0] : string.Empty;
    }

    private static IEnumerable<string> CandidateDirectories(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
        {
            yield return Path.GetFullPath(explicitDirectory);
        }

#if DEBUG
        var fromEnvironment = Environment.GetEnvironmentVariable(DirectoryEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            yield return Path.GetFullPath(fromEnvironment);
        }
#endif

        yield return Path.Combine(AppContext.BaseDirectory, "3d");
        yield return AppContext.BaseDirectory;
    }

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial nint LoadLibraryEx(string fileName, nint reserved, uint flags);

    private static void InstallResolver()
    {
        if (s_resolverInstalled)
        {
            return;
        }

        NativeLibrary.SetDllImportResolver(typeof(Pv3dLibrary).Assembly, Resolve);
        s_resolverInstalled = true;
    }

    private static nint Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
        => libraryName == NativeUsdBindings.LibraryName ? s_handle : 0;
}
