using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Interop;

/// <summary>The function table of a loaded PDFium and what its thread is doing (read by the watchdog from another thread).</summary>
[StructLayout(LayoutKind.Sequential)]
internal unsafe struct PdfiumCalls
{
    /// <summary>How many native calls have started.</summary>
    public long Started;

    /// <summary>How many native calls have returned.</summary>
    public long Finished;

    /// <summary>How often running calls have called back.</summary>
    public long Callbacks;

    /// <summary>Not 0 once the thread was given up: it must not start another call.</summary>
    public int IsAbandoned;

    /// <summary>The last function called (<see cref="PdfiumNative.Fn"/>), for the log.</summary>
    public int Function;

    /// <summary>The addresses, in the order of <see cref="PdfiumNative.Fn"/>.</summary>
    public nint* Functions;
}

/// <summary>
/// One loaded copy of PDFium. All state of PDFium is in global variables of its module, so a copy may only be used by one
/// thread at a time, for as long as that thread does not return from a call. Windows gives a second file (not a second
/// load of the same file) its own module with its own globals: two copies are two libraries that know nothing of each other.
/// </summary>
internal sealed unsafe class PdfiumLibrary
{
    /// <summary>The file name of the second copy (made by the project file, next to pdfium.dll).</summary>
    public const string SpareFileName = "pdfium-spare.dll";

    private readonly string? _path;
    private readonly ManualResetEventSlim _isFree = new(true);
    private PdfiumCalls* _calls;
    private nint _module;

    private PdfiumLibrary(string? path) => _path = path;

    /// <summary>Gets a value indicating whether a thread that was given up is still inside this copy.</summary>
    public bool IsBlocked { get; private set; }

    /// <summary>Returns the copies that ship with the app, in the order of use.</summary>
    /// <returns>The copies; the second one is missing when its file is.</returns>
    public static IReadOnlyList<PdfiumLibrary> Shipped()
    {
        var architecture = RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant();
        string[] places = [Path.Combine(AppContext.BaseDirectory, "runtimes", "win-" + architecture, "native", SpareFileName), Path.Combine(AppContext.BaseDirectory, SpareFileName)];
        return places.FirstOrDefault(File.Exists) is { } spare ? [new PdfiumLibrary(null), new PdfiumLibrary(spare)] : [new PdfiumLibrary(null)];
    }

    /// <summary>Returns a copy in a certain file.</summary>
    /// <param name="path">The full path.</param>
    /// <returns>The library, not loaded yet.</returns>
    public static PdfiumLibrary FromFile(string path) => new(Path.GetFullPath(path));

    /// <summary>
    /// Waits until the last thread that used this copy has left it. A new thread must not start before: PDFium ignores a
    /// second initialization, and the old thread would then destroy the library while the new one uses it.
    /// </summary>
    /// <param name="patience">The longest wait.</param>
    /// <returns>Whether the caller may use the copy now.</returns>
    public bool TryTake(TimeSpan patience)
    {
        if (!_isFree.Wait(patience))
        {
            return false;
        }

        _isFree.Reset();
        return true;
    }

    /// <summary>Notes that the thread using this copy was given up.</summary>
    public void Block()
    {
        IsBlocked = true;
        if (_calls != null)
        {
            Volatile.Write(ref _calls->IsAbandoned, 1);
        }
    }

    /// <summary>Stops the thread that was given up, if possible, so that it does not take more memory and processor time.</summary>
    /// <param name="threadId">The Windows id of the thread.</param>
    /// <returns>Whether it was stopped; otherwise it may come back one day.</returns>
    public bool Freeze(uint threadId) => _module != 0 && StuckThread.TryFreeze(threadId, _module);

    /// <summary>Notes that the thread that used this copy is not in it any more.</summary>
    public void Leave()
    {
        IsBlocked = false;
        _isFree.Set();
    }

    /// <summary>Loads the library if needed and lets the calling thread use it.</summary>
    /// <returns>The function table, valid for the life of the process.</returns>
    /// <exception cref="DllNotFoundException">There is no such file.</exception>
    /// <exception cref="BadImageFormatException">The file is for another processor.</exception>
    /// <exception cref="EntryPointNotFoundException">The file is another version of PDFium.</exception>
    public PdfiumCalls* AttachToThisThread()
    {
        if (_calls == null)
        {
            // Never unloaded: PDFium leaves objects behind that belong to threads and to finalizers of the runtime.
            var module = _path is null ? NativeLibrary.Load(PdfiumNative.LibraryName, typeof(PdfiumNative).Assembly, null) : NativeLibrary.Load(_path);
            var names = PdfiumNative.FunctionNames;
            var calls = (PdfiumCalls*)NativeMemory.AllocZeroed((nuint)sizeof(PdfiumCalls));
            calls->Functions = (nint*)NativeMemory.AllocZeroed((nuint)names.Count, (nuint)sizeof(nint));
            try
            {
                for (var i = 0; i < names.Count; i++)
                {
                    calls->Functions[i] = NativeLibrary.GetExport(module, names[i]);
                }
            }
            catch (EntryPointNotFoundException)
            {
                NativeMemory.Free(calls->Functions);
                NativeMemory.Free(calls);
                throw;
            }

            _calls = calls;
            _module = module;
        }

        // A copy that was given up can be used again once its thread has come back.
        _calls->IsAbandoned = 0;
        _calls->Finished = _calls->Started;
        PdfiumNative.UseOnThisThread(_calls);
        return _calls;
    }
}
