using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Pdf.Engine;

namespace PreviewClone.Pdf.Security;

/// <summary>
/// <see cref="IPdfSecurityService"/> backed by the official QPDF C API: AES-256 (revision 6) encryption, decryption and
/// linearization. QPDF is optional; when its DLL is absent <see cref="IsAvailable"/> is <see langword="false"/>,
/// <see cref="UnavailableReason"/> explains how to install it and every operation throws <see cref="NotSupportedException"/>.
/// </summary>
/// <remarks>
/// The library is probed once, on first use, in <c>&lt;appbase&gt;/native/qpdf/&lt;rid&gt;/</c> and then
/// <c>&lt;appbase&gt;</c>. Each operation reads the whole input into memory, runs QPDF on a thread-pool thread with its own
/// <c>qpdf_data</c> (QPDF objects are independent, so concurrent operations are safe) and writes the result atomically, so
/// the output may be the input file itself.
/// </remarks>
public sealed class QpdfSecurityService : IPdfSecurityService
{
    /// <summary>The QPDF release the install hint recommends.</summary>
    public const string RecommendedVersion = "12.4.4";

    private readonly Lazy<LoadState> _state;
    private readonly ILogger _logger;

    /// <summary>Initializes the service with the default probe folders.</summary>
    /// <param name="logger">The logger.</param>
    public QpdfSecurityService(ILogger<QpdfSecurityService>? logger = null)
        : this(QpdfNative.GetDefaultProbeDirectories(), logger)
    {
    }

    /// <summary>Initializes the service with explicit probe folders (tests, custom deployments).</summary>
    /// <param name="probeDirectories">The folders searched for <c>qpdf30.dll</c> / <c>qpdf29.dll</c>, in order.</param>
    /// <param name="logger">The logger.</param>
    internal QpdfSecurityService(IEnumerable<string> probeDirectories, ILogger<QpdfSecurityService>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(probeDirectories);
        var directories = probeDirectories.ToArray();
        _logger = (ILogger?)logger ?? NullLogger.Instance;
        _state = new Lazy<LoadState>(() => Load(directories), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <inheritdoc />
    public bool IsAvailable => _state.Value.Library is not null;

    /// <inheritdoc />
    public string? UnavailableReason => _state.Value.Reason;

    /// <summary>Gets the loaded QPDF version, or <see langword="null"/> when unavailable.</summary>
    public string? Version => _state.Value.Library?.Version;

    /// <inheritdoc />
    /// <remarks>
    /// Always AES-256 (R6, PDF 2.0 / ISO 32000-2), with metadata encrypted. When no owner password is given but permissions
    /// are restricted, a random owner password is generated so the restrictions are enforceable (with an empty owner password
    /// any reader could lift them); without restrictions the open password doubles as the owner password.
    /// </remarks>
    /// <exception cref="ArgumentException">Neither a password nor a restriction was requested.</exception>
    /// <exception cref="PasswordRequiredException">The input is encrypted and <paramref name="currentPassword"/> is missing or wrong.</exception>
    /// <exception cref="NotSupportedException">QPDF is not installed.</exception>
    public unsafe Task EncryptAsync(string inputPath, string outputPath, PdfEncryptionOptions options, string? currentPassword = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.HasAnyPassword && options.Allowed == PdfPermissions.All)
        {
            throw new ArgumentException("Encryption needs an open password, an owner password or at least one restricted permission.", nameof(options));
        }

        var ownerPassword = !string.IsNullOrEmpty(options.OwnerPassword)
            ? options.OwnerPassword
            : options.Allowed == PdfPermissions.All ? options.OpenPassword ?? string.Empty : CreateRandomOwnerPassword();
        var userPassword = options.OpenPassword ?? string.Empty;
        return RunAsync(
            "encrypt",
            inputPath,
            outputPath,
            currentPassword,
            (native, q) =>
            {
                var user = ToCString(userPassword);
                var owner = ToCString(ownerPassword);
                fixed (byte* u = user, o = owner)
                {
                    var allowed = options.Allowed;
                    var print = (allowed & PdfPermissions.Print) == 0
                        ? QpdfNative.PrintNone
                        : (allowed & PdfPermissions.PrintHighQuality) != 0 ? QpdfNative.PrintFull : QpdfNative.PrintLow;
                    native.SetR6EncryptionParameters2(
                        q,
                        u,
                        o,
                        Bool(allowed, PdfPermissions.ExtractForAccessibility),
                        Bool(allowed, PdfPermissions.Copy),
                        Bool(allowed, PdfPermissions.Assemble),
                        Bool(allowed, PdfPermissions.Annotate),
                        Bool(allowed, PdfPermissions.FillForms),
                        Bool(allowed, PdfPermissions.Modify),
                        print,
                        1);
                }
            },
            ct);
    }

    /// <inheritdoc />
    /// <exception cref="PasswordRequiredException">The password is wrong.</exception>
    /// <exception cref="NotSupportedException">QPDF is not installed.</exception>
    public unsafe Task DecryptAsync(string inputPath, string outputPath, string password, CancellationToken ct = default)
        => RunAsync("decrypt", inputPath, outputPath, password, (native, q) => native.SetPreserveEncryption(q, 0), ct);

    /// <inheritdoc />
    /// <remarks>Existing encryption is preserved; <paramref name="password"/> is needed only to read an encrypted input.</remarks>
    /// <exception cref="PasswordRequiredException">The input is encrypted and the password is missing or wrong.</exception>
    /// <exception cref="NotSupportedException">QPDF is not installed.</exception>
    public unsafe Task LinearizeAsync(string inputPath, string outputPath, string? password = null, CancellationToken ct = default)
        => RunAsync("linearize", inputPath, outputPath, password, (native, q) => native.SetLinearization(q, 1), ct);

    private static int Bool(PdfPermissions allowed, PdfPermissions flag) => (allowed & flag) == flag ? 1 : 0;

    private static byte[] ToCString(string value)
    {
        var bytes = new byte[Encoding.UTF8.GetByteCount(value) + 1];
        Encoding.UTF8.GetBytes(value, bytes);
        return bytes;
    }

    private static string CreateRandomOwnerPassword()
        => Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

    private static string BuildInstallHint(IReadOnlyList<string> directories, string? failure)
    {
        var where = directories.Count > 0 ? directories[0] : "native/qpdf/<rid>";
        var arm64 = RuntimeInformation.ProcessArchitecture == Architecture.Arm64;
        var flavor = arm64 ? "msvc-arm64" : "msvc64";
        var hint = $"AES-256 encryption, decryption and linearization need QPDF, which is not installed. Run "
                   + $"'scripts/Fetch-Qpdf.ps1 -Version {RecommendedVersion}{(arm64 ? " -Flavor msvc-arm64" : string.Empty)}' (or copy the DLLs "
                   + $"from the bin folder of the official qpdf-<version>-{flavor}.zip release) into '{where}' and restart Preview Clone.";
        return failure is null ? hint : hint + " Details: " + failure;
    }

    private LoadState Load(IReadOnlyList<string> directories)
    {
        try
        {
            if (QpdfNative.TryLoad(directories, out var library, out var failure))
            {
                _logger.LogInformation("Loaded QPDF {Version} from {Path}.", library!.Version, library.LibraryPath);
                return new LoadState(library, null);
            }

            var reason = BuildInstallHint(directories, failure);
            _logger.LogInformation("QPDF is unavailable: {Reason}", reason);
            return new LoadState(null, reason);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or DllNotFoundException)
        {
            return new LoadState(null, BuildInstallHint(directories, ex.Message));
        }
    }

    private async Task RunAsync(string operation, string inputPath, string outputPath, string? password, ConfigureAction configure, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(inputPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        var native = _state.Value.Library ?? throw new NotSupportedException(UnavailableReason);
        var input = Path.GetFullPath(inputPath);
        var bytes = await File.ReadAllBytesAsync(input, ct).ConfigureAwait(false);
        var output = await Task.Run(() => Transform(native, operation, input, bytes, password, configure), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await AtomicFile.WriteAsync(outputPath, temp => File.WriteAllBytesAsync(temp, output, ct)).ConfigureAwait(false);
        _logger.LogDebug("QPDF {Operation}: {Input} -> {Output} ({Bytes} bytes).", operation, input, outputPath, output.Length);
    }

    private static unsafe byte[] Transform(QpdfNative native, string operation, string inputPath, byte[] input, string? password, ConfigureAction configure)
    {
        var q = native.Init();
        if (q == 0)
        {
            throw new InvalidOperationException("qpdf_init failed.");
        }

        try
        {
            if (native.SilenceErrors is not null)
            {
                native.SilenceErrors(q);
            }

            native.SetSuppressWarnings(q, 1);
            var description = ToCString(Path.GetFileName(inputPath));
            var passwordBytes = password is null ? null : ToCString(password);

            // qpdf_read_memory keeps a pointer to the buffer until qpdf_cleanup, so the pin spans the whole operation.
            fixed (byte* data = input, name = description, pw = passwordBytes)
            {
                Check(native, q, native.ReadMemory(q, name, data, (ulong)input.LongLength, pw), operation, inputPath, password);
                Check(native, q, native.InitWriteMemory(q), operation, inputPath, password);
                configure(native, q);
                Check(native, q, native.Write(q), operation, inputPath, password);
                var length = native.GetBufferLength(q);
                var buffer = native.GetBuffer(q);
                if (buffer is null || length == 0)
                {
                    throw new InvalidOperationException($"QPDF ({operation}) produced no output.");
                }

                return new ReadOnlySpan<byte>(buffer, checked((int)length)).ToArray();
            }
        }
        finally
        {
            native.Cleanup(&q);
        }
    }

    private static unsafe void Check(QpdfNative native, nint q, int code, string operation, string inputPath, string? password)
    {
        if ((code & QpdfNative.QpdfErrors) == 0 && native.HasError(q) == 0)
        {
            return;
        }

        var error = native.GetError(q);
        var text = error == 0 ? null : Marshal.PtrToStringUTF8((nint)native.GetErrorFullText(q, error));
        if (error != 0 && native.GetErrorCode(q, error) == QpdfNative.ErrorCodePassword)
        {
            throw new PasswordRequiredException(inputPath, wasPasswordIncorrect: !string.IsNullOrEmpty(password));
        }

        throw new InvalidOperationException($"QPDF could not {operation} '{Path.GetFileName(inputPath)}': {text ?? "unknown error"}");
    }

    private unsafe delegate void ConfigureAction(QpdfNative native, nint qpdf);

    private sealed record LoadState(QpdfNative? Library, string? Reason);
}
