using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Interop;

/// <summary>
/// Streams <c>FPDF_SaveAsCopy</c> output into a managed <see cref="Stream"/> through an <c>FPDF_FILEWRITE</c> whose
/// callback is an <see cref="UnmanagedCallersOnlyAttribute"/> function. Worker thread only.
/// </summary>
internal static unsafe class PdfiumWriter
{
    /// <summary>Saves <paramref name="document"/> to <paramref name="output"/>.</summary>
    /// <param name="document">The <c>FPDF_DOCUMENT</c>.</param>
    /// <param name="output">The destination stream.</param>
    /// <param name="flags">The <c>FPDF_SaveAsCopy</c> flags.</param>
    /// <exception cref="IOException">PDFium reported a failure or the stream threw.</exception>
    public static void Save(nint document, Stream output, uint flags)
    {
        ArgumentNullException.ThrowIfNull(output);
        var state = new WriteState(output);
        var gcHandle = GCHandle.Alloc(state);
        try
        {
            // The FPDF_FILEWRITE is the first field, so PDFium's "self" pointer is also a WriterContext pointer.
            WriterContext context;
            context.FileWrite.Version = 1;
            context.FileWrite.WriteBlock = &WriteBlock;
            context.State = GCHandle.ToIntPtr(gcHandle);
            var ok = PdfiumNative.FPDF_SaveAsCopy(document, &context.FileWrite, flags);
            if (state.Error is { } error)
            {
                throw new IOException("Writing the PDF failed: " + error.Message, error);
            }

            if (ok == 0)
            {
                throw new IOException("PDFium could not serialize the document.");
            }
        }
        finally
        {
            gcHandle.Free();
        }
    }

    /// <summary>Saves <paramref name="document"/> to a new byte array.</summary>
    /// <param name="document">The <c>FPDF_DOCUMENT</c>.</param>
    /// <param name="flags">The <c>FPDF_SaveAsCopy</c> flags.</param>
    /// <returns>The file bytes.</returns>
    public static byte[] SaveToArray(nint document, uint flags)
    {
        using var stream = new MemoryStream();
        Save(document, stream, flags);
        return stream.ToArray();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int WriteBlock(FpdfFileWrite* self, void* data, uint size)
    {
        WriteState? state = null;
        try
        {
            PdfiumNative.ReportProgress();
            var context = (WriterContext*)self;
            state = (WriteState?)GCHandle.FromIntPtr(context->State).Target;
            if (state is null || state.Error is not null)
            {
                return 0;
            }

            var source = (byte*)data;
            var remaining = (long)size;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(remaining, int.MaxValue);
                state.Stream.Write(new ReadOnlySpan<byte>(source, chunk));
                source += chunk;
                remaining -= chunk;
            }

            return 1;
        }
        catch (Exception ex)
        {
            // Exceptions must never unwind into native code.
            if (state is not null)
            {
                state.Error = ex;
            }

            return 0;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WriterContext
    {
        public FpdfFileWrite FileWrite;
        public nint State;
    }

    private sealed class WriteState(Stream stream)
    {
        public Stream Stream { get; } = stream;

        public Exception? Error { get; set; }
    }
}
