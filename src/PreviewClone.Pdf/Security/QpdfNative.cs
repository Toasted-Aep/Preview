using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Security;

/// <summary>
/// Dynamically loaded bindings for the subset of the official QPDF C API (<c>qpdf-c.h</c>) used by
/// <see cref="QpdfSecurityService"/>. QPDF is an optional, hand-installed dependency (see native/qpdf/README.md), so the
/// library is located at runtime with <see cref="NativeLibrary.TryLoad(string, out nint)"/> and its exports are bound to
/// unmanaged function pointers instead of <see cref="LibraryImportAttribute"/> (whose library name is fixed at compile time).
/// </summary>
/// <remarks>
/// <para>The Windows DLL carries the API version in its name: <c>qpdf{major + 18}.dll</c> (CMake sets
/// <c>qpdf_SOVERSION = PROJECT_VERSION_MAJOR + 18</c> and names the DLL <c>qpdf${qpdf_SOVERSION}</c>), i.e.
/// <c>qpdf30.dll</c> for QPDF 12.x and <c>qpdf29.dll</c> for 11.x. Every C API function used here exists with the same
/// signature in both lines.</para>
/// <para>QPDF exports plain C functions (<c>QPDF_DLL</c> = <c>__declspec(dllexport)</c> without a calling-convention
/// keyword), so the pointers are <c>Cdecl</c>, which also makes the bindings correct for an x86 process.</para>
/// <para>The memory variants (<c>qpdf_read_memory</c>, <c>qpdf_init_write_memory</c>) are used instead of the file-name
/// ones: the caller owns all file I/O (atomic replace, no locks on the user's file, no narrow-path encoding questions).</para>
/// <para>Instances are never unloaded: the service is a process-lifetime singleton and unloading a C++ runtime-backed DLL
/// while QPDF objects might still be referenced by a worker would be unsafe.</para>
/// </remarks>
internal sealed unsafe class QpdfNative
{
    /// <summary><c>QPDF_ERRORS</c> bit of a <c>QPDF_ERROR_CODE</c>.</summary>
    public const int QpdfErrors = 1 << 1;

    /// <summary><c>qpdf_e_password</c> from <c>qpdf_error_code_e</c> (Constants.h).</summary>
    public const int ErrorCodePassword = 4;

    /// <summary><c>qpdf_r3p_full</c>: printing at full resolution allowed.</summary>
    public const int PrintFull = 0;

    /// <summary><c>qpdf_r3p_low</c>: low-resolution printing only.</summary>
    public const int PrintLow = 1;

    /// <summary><c>qpdf_r3p_none</c>: printing not allowed.</summary>
    public const int PrintNone = 2;

    /// <summary>DLL names probed in order (newest API first).</summary>
    public static readonly IReadOnlyList<string> CandidateFileNames = ["qpdf30.dll", "qpdf29.dll", "qpdf31.dll", "qpdf28.dll"];

    private QpdfNative(string path, nint module)
    {
        LibraryPath = path;
        Init = (delegate* unmanaged[Cdecl]<nint>)Require(module, "qpdf_init");
        Cleanup = (delegate* unmanaged[Cdecl]<nint*, void>)Require(module, "qpdf_cleanup");
        ReadMemory = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, ulong, byte*, int>)Require(module, "qpdf_read_memory");
        HasError = (delegate* unmanaged[Cdecl]<nint, int>)Require(module, "qpdf_has_error");
        GetError = (delegate* unmanaged[Cdecl]<nint, nint>)Require(module, "qpdf_get_error");
        GetErrorFullText = (delegate* unmanaged[Cdecl]<nint, nint, byte*>)Require(module, "qpdf_get_error_full_text");
        GetErrorCode = (delegate* unmanaged[Cdecl]<nint, nint, int>)Require(module, "qpdf_get_error_code");
        InitWriteMemory = (delegate* unmanaged[Cdecl]<nint, int>)Require(module, "qpdf_init_write_memory");
        GetBufferLength = (delegate* unmanaged[Cdecl]<nint, nuint>)Require(module, "qpdf_get_buffer_length");
        GetBuffer = (delegate* unmanaged[Cdecl]<nint, byte*>)Require(module, "qpdf_get_buffer");
        Write = (delegate* unmanaged[Cdecl]<nint, int>)Require(module, "qpdf_write");
        SetR6EncryptionParameters2 = (delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, int, int, int, int, int, int, int, void>)
            Require(module, "qpdf_set_r6_encryption_parameters2");
        SetLinearization = (delegate* unmanaged[Cdecl]<nint, int, void>)Require(module, "qpdf_set_linearization");
        IsEncrypted = (delegate* unmanaged[Cdecl]<nint, int>)Require(module, "qpdf_is_encrypted");
        SetPreserveEncryption = (delegate* unmanaged[Cdecl]<nint, int, void>)Require(module, "qpdf_set_preserve_encryption");
        SetSuppressWarnings = (delegate* unmanaged[Cdecl]<nint, int, void>)Require(module, "qpdf_set_suppress_warnings");
        GetQpdfVersion = (delegate* unmanaged[Cdecl]<byte*>)Require(module, "qpdf_get_qpdf_version");

        // Optional (newer API): keeps qpdf_cleanup from printing unretrieved errors to stderr.
        SilenceErrors = NativeLibrary.TryGetExport(module, "qpdf_silence_errors", out var silence)
            ? (delegate* unmanaged[Cdecl]<nint, void>)silence
            : null;
        IsLinearized = NativeLibrary.TryGetExport(module, "qpdf_is_linearized", out var linearized)
            ? (delegate* unmanaged[Cdecl]<nint, int>)linearized
            : null;
        Version = Marshal.PtrToStringUTF8((nint)GetQpdfVersion()) ?? "unknown";
    }

    /// <summary>Gets the full path of the loaded DLL.</summary>
    public string LibraryPath { get; }

    /// <summary>Gets the QPDF version reported by <c>qpdf_get_qpdf_version</c>.</summary>
    public string Version { get; }

    /// <summary><c>qpdf_data qpdf_init()</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint> Init { get; }

    /// <summary><c>void qpdf_cleanup(qpdf_data*)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint*, void> Cleanup { get; }

    /// <summary><c>QPDF_ERROR_CODE qpdf_read_memory(qpdf_data, char const* description, char const* buffer, unsigned long long size, char const* password)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, byte*, byte*, ulong, byte*, int> ReadMemory { get; }

    /// <summary><c>QPDF_BOOL qpdf_has_error(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int> HasError { get; }

    /// <summary><c>qpdf_error qpdf_get_error(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, nint> GetError { get; }

    /// <summary><c>char const* qpdf_get_error_full_text(qpdf_data, qpdf_error)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, nint, byte*> GetErrorFullText { get; }

    /// <summary><c>enum qpdf_error_code_e qpdf_get_error_code(qpdf_data, qpdf_error)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, nint, int> GetErrorCode { get; }

    /// <summary><c>QPDF_ERROR_CODE qpdf_init_write_memory(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int> InitWriteMemory { get; }

    /// <summary><c>size_t qpdf_get_buffer_length(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, nuint> GetBufferLength { get; }

    /// <summary><c>unsigned char const* qpdf_get_buffer(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, byte*> GetBuffer { get; }

    /// <summary><c>QPDF_ERROR_CODE qpdf_write(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int> Write { get; }

    /// <summary>
    /// <c>void qpdf_set_r6_encryption_parameters2(qpdf_data, char const* user_password, char const* owner_password,
    /// QPDF_BOOL allow_accessibility, QPDF_BOOL allow_extract, QPDF_BOOL allow_assemble, QPDF_BOOL allow_annotate_and_form,
    /// QPDF_BOOL allow_form_filling, QPDF_BOOL allow_modify_other, enum qpdf_r3_print_e print, QPDF_BOOL encrypt_metadata)</c>.
    /// </summary>
    public delegate* unmanaged[Cdecl]<nint, byte*, byte*, int, int, int, int, int, int, int, int, void> SetR6EncryptionParameters2 { get; }

    /// <summary><c>void qpdf_set_linearization(qpdf_data, QPDF_BOOL)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int, void> SetLinearization { get; }

    /// <summary><c>QPDF_BOOL qpdf_is_encrypted(qpdf_data)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int> IsEncrypted { get; }

    /// <summary><c>QPDF_BOOL qpdf_is_linearized(qpdf_data)</c>, or <see langword="null"/> when not exported.</summary>
    public delegate* unmanaged[Cdecl]<nint, int> IsLinearized { get; }

    /// <summary><c>void qpdf_set_preserve_encryption(qpdf_data, QPDF_BOOL)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int, void> SetPreserveEncryption { get; }

    /// <summary><c>void qpdf_set_suppress_warnings(qpdf_data, QPDF_BOOL)</c>.</summary>
    public delegate* unmanaged[Cdecl]<nint, int, void> SetSuppressWarnings { get; }

    /// <summary><c>void qpdf_silence_errors(qpdf_data)</c>, or <see langword="null"/> when not exported.</summary>
    public delegate* unmanaged[Cdecl]<nint, void> SilenceErrors { get; }

    /// <summary><c>char const* qpdf_get_qpdf_version()</c>.</summary>
    public delegate* unmanaged[Cdecl]<byte*> GetQpdfVersion { get; }

    /// <summary>Returns the default probe folders: <c>&lt;appbase&gt;/native/qpdf/&lt;rid&gt;/</c>, then <c>&lt;appbase&gt;</c>.</summary>
    /// <returns>The folders, most specific first.</returns>
    public static IReadOnlyList<string> GetDefaultProbeDirectories()
    {
        var baseDirectory = AppContext.BaseDirectory;
        return [Path.Combine(baseDirectory, "native", "qpdf", GetRuntimeIdentifier()), baseDirectory];
    }

    /// <summary>Returns the Windows runtime identifier of the current process (<c>win-x64</c>, <c>win-arm64</c>, <c>win-x86</c>).</summary>
    /// <returns>The RID.</returns>
    public static string GetRuntimeIdentifier() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.Arm64 => "win-arm64",
        Architecture.X86 => "win-x86",
        _ => "win-x64",
    };

    /// <summary>Loads the first QPDF DLL found in <paramref name="directories"/> that exports the whole required API.</summary>
    /// <param name="directories">The folders to probe, in order.</param>
    /// <param name="library">The bindings, when found.</param>
    /// <param name="failure">Why nothing usable was found, when <paramref name="library"/> is <see langword="null"/>.</param>
    /// <returns>Whether a library was loaded.</returns>
    public static bool TryLoad(IEnumerable<string> directories, out QpdfNative? library, out string? failure)
    {
        ArgumentNullException.ThrowIfNull(directories);
        var problems = new List<string>();
        foreach (var directory in directories)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            {
                continue;
            }

            foreach (var name in CandidateFileNames)
            {
                var path = Path.Combine(directory, name);
                if (!File.Exists(path))
                {
                    continue;
                }

                if (!NativeLibrary.TryLoad(path, out var module))
                {
                    problems.Add($"{path} could not be loaded (wrong architecture or a DLL shipped next to it in the release's bin folder is missing)");
                    continue;
                }

                try
                {
                    library = new QpdfNative(path, module);
                    failure = null;
                    return true;
                }
                catch (EntryPointNotFoundException ex)
                {
                    problems.Add($"{path} is not a supported QPDF build ({ex.Message})");
                }
            }
        }

        library = null;
        failure = problems.Count > 0 ? string.Join("; ", problems) + "." : null;
        return false;
    }

    private static nint Require(nint module, string name)
        => NativeLibrary.TryGetExport(module, name, out var address)
            ? address
            : throw new EntryPointNotFoundException($"The export '{name}' is missing");
}
