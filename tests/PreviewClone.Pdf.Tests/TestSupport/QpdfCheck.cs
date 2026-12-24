using System.Runtime.InteropServices;
using System.Text;
using PreviewClone.Pdf.Security;

namespace PreviewClone.Pdf.Tests.TestSupport;

/// <summary>What QPDF says about a file.</summary>
/// <param name="Plain">The file decrypted by QPDF.</param>
/// <param name="Problems">Every warning and error QPDF raised while reading, checking and rewriting the file.</param>
/// <param name="AllowExtract">Whether QPDF reports text extraction as allowed (what <c>/P</c> says, whoever asks).</param>
/// <param name="AllowModify">Whether QPDF reports changing the content as allowed.</param>
/// <param name="AllowPrintHigh">Whether QPDF reports high-resolution printing as allowed.</param>
internal sealed record QpdfReport(byte[] Plain, IReadOnlyList<string> Problems, bool AllowExtract, bool AllowModify, bool AllowPrintHigh);

/// <summary>
/// The independent judge of the encrypted-redaction tests: the real QPDF library reads a file with a password, runs its own
/// structure check, reports every warning, and writes a decrypted copy.
/// </summary>
internal static unsafe class QpdfCheck
{
    private static readonly Lazy<(QpdfNative? Library, string? Reason)> s_library = new(() =>
    {
        QpdfNative.TryLoad(QpdfNative.GetDefaultProbeDirectories(), out var library, out var failure);
        return (library, failure);
    });

    /// <summary>Gets a value indicating whether QPDF is installed.</summary>
    public static bool IsAvailable => s_library.Value.Library is not null;

    /// <summary>Skips the calling test when QPDF is not installed.</summary>
    public static void Require()
    {
        if (s_library.Value.Library is null)
        {
            Assert.Skip("QPDF is not installed in native/qpdf/<rid> (run scripts/Fetch-Qpdf.ps1): " + s_library.Value.Reason);
        }
    }

    /// <summary>Reads a file with a password, checks it and returns it decrypted.</summary>
    /// <param name="file">The file bytes.</param>
    /// <param name="password">The user or owner password.</param>
    /// <returns>The report.</returns>
    public static QpdfReport Decrypt(byte[] file, string password)
    {
        Require();
        var native = s_library.Value.Library!;
        var module = NativeLibrary.Load(native.LibraryPath);
        var moreWarnings = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(module, "qpdf_more_warnings");
        var nextWarning = (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(module, "qpdf_next_warning");
        var checkPdf = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(module, "qpdf_check_pdf");
        var allowExtract = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(module, "qpdf_allow_extract_all");
        var allowModify = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(module, "qpdf_allow_modify_other");
        var allowPrintHigh = (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(module, "qpdf_allow_print_high_res");
        var setObjectStreams = (delegate* unmanaged[Cdecl]<nint, int, void>)NativeLibrary.GetExport(module, "qpdf_set_object_stream_mode");
        var problems = new List<string>();
        var q = native.Init();
        try
        {
            native.SetSuppressWarnings(q, 1);
            fixed (byte* data = file, name = "check.pdf\0"u8, pw = Encoding.UTF8.GetBytes(password + "\0"))
            {
                var code = native.ReadMemory(q, name, data, (ulong)file.LongLength, pw);
                Collect("read", code);
                Assert.True((code & QpdfNative.QpdfErrors) == 0, "QPDF could not read the file: " + string.Join(" | ", problems));
                Collect("check", checkPdf(q));
                var extract = allowExtract(q) != 0;
                var modify = allowModify(q) != 0;
                var printHigh = allowPrintHigh(q) != 0;
                Collect("prepare", native.InitWriteMemory(q));
                native.SetPreserveEncryption(q, 0);
                setObjectStreams(q, 0);
                Collect("write", native.Write(q));
                var plain = new ReadOnlySpan<byte>(native.GetBuffer(q), checked((int)native.GetBufferLength(q))).ToArray();
                return new QpdfReport(plain, problems, extract, modify, printHigh);
            }
        }
        finally
        {
            var handle = q;
            native.Cleanup(&handle);
        }

        void Collect(string step, int code)
        {
            while (moreWarnings(q) != 0)
            {
                problems.Add($"{step}: {Marshal.PtrToStringUTF8((nint)native.GetErrorFullText(q, nextWarning(q)))}");
            }

            if (native.HasError(q) != 0)
            {
                problems.Add($"{step}: {Marshal.PtrToStringUTF8((nint)native.GetErrorFullText(q, native.GetError(q)))}");
            }
            else if (code != 0 && problems.Count == 0)
            {
                problems.Add($"{step}: code {code}");
            }
        }
    }
}
