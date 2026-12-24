using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace PreviewClone.Vault.Security;

/// <summary>
/// Windows DPAPI (<c>CryptProtectData</c>/<c>CryptUnprotectData</c>, CurrentUser scope, no UI) through source-generated
/// P/Invoke. The BCL <c>ProtectedData</c> type lives in a separate package, so the two crypt32 calls are imported directly.
/// </summary>
internal static unsafe partial class Dpapi
{
    private const uint CryptProtectUiForbidden = 0x1;

    /// <summary>Encrypts data for the current Windows user.</summary>
    /// <param name="data">The plaintext.</param>
    /// <param name="entropy">Additional entropy that scopes the blob to one purpose.</param>
    /// <returns>The protected blob.</returns>
    /// <exception cref="CryptographicException">DPAPI failed.</exception>
    public static byte[] Protect(ReadOnlySpan<byte> data, ReadOnlySpan<byte> entropy)
    {
        byte dummy = 0;
        fixed (byte* pData = data)
        fixed (byte* pEntropy = entropy)
        {
            var input = new DataBlob { cbData = (uint)data.Length, pbData = data.IsEmpty ? &dummy : pData };
            var extra = new DataBlob { cbData = (uint)entropy.Length, pbData = pEntropy };
            DataBlob output = default;
            if (!CryptProtectData(&input, 0, entropy.IsEmpty ? null : &extra, 0, 0, CryptProtectUiForbidden, &output))
            {
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            }

            return TakeOutput(ref output);
        }
    }

    /// <summary>Decrypts a blob produced by <see cref="Protect"/> for the current Windows user.</summary>
    /// <param name="blob">The protected blob.</param>
    /// <param name="entropy">The entropy used when protecting.</param>
    /// <returns>The plaintext (callers should zero it when done).</returns>
    /// <exception cref="CryptographicException">The blob is damaged, belongs to another user or the entropy differs.</exception>
    public static byte[] Unprotect(ReadOnlySpan<byte> blob, ReadOnlySpan<byte> entropy)
    {
        if (blob.IsEmpty)
        {
            throw new CryptographicException("The protected data is empty.");
        }

        fixed (byte* pBlob = blob)
        fixed (byte* pEntropy = entropy)
        {
            var input = new DataBlob { cbData = (uint)blob.Length, pbData = pBlob };
            var extra = new DataBlob { cbData = (uint)entropy.Length, pbData = pEntropy };
            DataBlob output = default;
            if (!CryptUnprotectData(&input, 0, entropy.IsEmpty ? null : &extra, 0, 0, CryptProtectUiForbidden, &output))
            {
                throw new CryptographicException(Marshal.GetLastPInvokeError());
            }

            return TakeOutput(ref output);
        }
    }

    private static byte[] TakeOutput(ref DataBlob output)
    {
        try
        {
            return output.cbData == 0 ? [] : new ReadOnlySpan<byte>(output.pbData, checked((int)output.cbData)).ToArray();
        }
        finally
        {
            if (output.pbData is not null)
            {
                new Span<byte>(output.pbData, checked((int)output.cbData)).Clear();
                LocalFree((nint)output.pbData);
            }
        }
    }

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptProtectData(DataBlob* pDataIn, nint szDataDescr, DataBlob* pOptionalEntropy, nint pvReserved, nint pPromptStruct, uint dwFlags, DataBlob* pDataOut);

    [LibraryImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CryptUnprotectData(DataBlob* pDataIn, nint ppszDataDescr, DataBlob* pOptionalEntropy, nint pvReserved, nint pPromptStruct, uint dwFlags, DataBlob* pDataOut);

    [LibraryImport("kernel32.dll")]
    private static partial nint LocalFree(nint hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public uint cbData;
        public byte* pbData;
    }
}
