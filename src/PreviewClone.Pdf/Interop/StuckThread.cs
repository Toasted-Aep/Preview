using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Interop;

/// <summary>
/// Stops a thread that never comes back from a call into PDFium. A file can make PDFium not only run but also allocate without
/// end, and that would end the app some seconds after its documents were saved from it.
/// </summary>
/// <remarks>
/// Suspending a thread at any point is not safe: inside the heap of the process it holds a lock that every other thread needs.
/// PDFium itself holds no lock that others use, so the thread is stopped only while the processor is in the code of the
/// library's own module, which it is not during a call into Windows. It is never terminated: the runtime counts on its threads.
/// <para>
/// Finding that out means suspending it at any point for some microseconds, and in that time this code must not need the heap
/// either. The runtime needs it to compile a method and to bind an import, which it does at the first call. So everything
/// between the two is called once before, on a thread that has not begun to run (<see cref="Rehearse"/>), and is not compiled
/// again later (<see cref="MethodImplOptions.AggressiveOptimization"/>). Without that, about one app in twenty stood still for ever.
/// </para>
/// </remarks>
internal static unsafe partial class StuckThread
{
    private const uint SuspendResume = 0x0002;
    private const uint GetContext = 0x0008;
    private const uint CreateSuspended = 0x0004;
    private const int Attempts = 2000;

    /// <summary>Gets the id of the calling thread, for <see cref="TryFreeze"/>.</summary>
    /// <returns>The id.</returns>
    [LibraryImport("kernel32", EntryPoint = "GetCurrentThreadId")]
    public static partial uint CurrentId();

    /// <summary>Gets the bytes of memory only this process uses.</summary>
    /// <returns>The size, or 0 when Windows does not say.</returns>
    public static long PrivateBytes()
    {
        var counters = default(MemoryCounters);
        counters.Size = (uint)sizeof(MemoryCounters);
        return GetProcessMemoryInfo(-1, &counters, counters.Size) != 0 ? (long)counters.PrivateUsage : 0;
    }

    /// <summary>Suspends a thread for good while it runs code of a module.</summary>
    /// <param name="threadId">The Windows id of the thread.</param>
    /// <param name="module">The module.</param>
    /// <returns>Whether the thread is suspended; otherwise it runs on.</returns>
    public static bool TryFreeze(uint threadId, nint module)
    {
        if (RuntimeInformation.ProcessArchitecture is not (Architecture.X64 or Architecture.Arm64) || !TryGetSize(module, out var size))
        {
            return false;
        }

        var thread = OpenThread(SuspendResume | GetContext, 0, threadId);
        if (thread == 0)
        {
            return false;
        }

        // CONTEXT has to be aligned to 16 bytes.
        var context = (byte*)NativeMemory.AlignedAlloc(4096, 16);
        try
        {
            return Rehearse(context) && SuspendInModule(thread, module, size, context, Attempts, ContextLayout.Current);
        }
        finally
        {
            NativeMemory.AlignedFree(context);
            _ = CloseHandle(thread);
        }
    }

    /// <summary>Runs all code that runs while the lost thread is suspended, on a new thread that holds no lock.</summary>
    /// <param name="context">The memory for the registers.</param>
    /// <returns>Whether there is such a thread; the lost one must not be touched otherwise.</returns>
    private static bool Rehearse(byte* context)
    {
        // It starts suspended, and does nothing when it is let go at the end: Sleep(0).
        if (!NativeLibrary.TryLoad("kernel32", out var kernel) || !NativeLibrary.TryGetExport(kernel, "Sleep", out var sleep))
        {
            return false;
        }

        var thread = CreateThread(0, 0, sleep, 0, CreateSuspended, null);
        if (thread == 0)
        {
            return false;
        }

        // No thread is in an empty module, so this one is suspended and resumed twice.
        _ = SuspendInModule(thread, 0, 0, context, 2, ContextLayout.Current);
        _ = ResumeThread(thread);
        _ = CloseHandle(thread);
        return true;
    }

    /// <summary>
    /// Suspends a thread, and lets it go again unless it is in the module, until it is. Between the two nothing may allocate,
    /// take a lock or be called for the first time.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static bool SuspendInModule(nint thread, nint module, nint size, byte* context, int attempts, ContextLayout layout)
    {
        var flags = (uint*)(context + layout.Flags);
        var pointer = (nint*)(context + layout.InstructionPointer);
        for (var i = 0; i < attempts; i++)
        {
            *flags = layout.ControlRegisters;
            *pointer = 0;
            if (SuspendThread(thread) == uint.MaxValue)
            {
                return false; // It has ended.
            }

            _ = GetThreadContext(thread, context);
            if (*pointer >= module && *pointer < module + size)
            {
                return true;
            }

            _ = ResumeThread(thread);
            Thread.Sleep(1);
        }

        return false;
    }

    private static bool TryGetSize(nint module, out nint size)
    {
        ModuleInfo info;
        var ok = GetModuleInformation(-1, module, &info, (uint)sizeof(ModuleInfo)) != 0;
        size = ok ? (nint)info.Size : 0;
        return ok;
    }

    [LibraryImport("kernel32")]
    private static partial nint OpenThread(uint access, int inherit, uint threadId);

    [LibraryImport("kernel32")]
    private static partial nint CreateThread(nint attributes, nuint stackSize, nint start, nint parameter, uint flags, uint* id);

    [LibraryImport("kernel32")]
    [SuppressGCTransition]
    private static partial uint SuspendThread(nint thread);

    [LibraryImport("kernel32")]
    [SuppressGCTransition]
    private static partial uint ResumeThread(nint thread);

    [LibraryImport("kernel32")]
    [SuppressGCTransition]
    private static partial int GetThreadContext(nint thread, byte* context);

    [LibraryImport("kernel32")]
    private static partial int CloseHandle(nint handle);

    [LibraryImport("kernel32", EntryPoint = "K32GetModuleInformation")]
    private static partial int GetModuleInformation(nint process, nint module, ModuleInfo* info, uint size);

    [LibraryImport("kernel32", EntryPoint = "K32GetProcessMemoryInfo")]
    private static partial int GetProcessMemoryInfo(nint process, MemoryCounters* counters, uint size);

    /// <summary>Where <c>CONTEXT</c> of winnt.h has what is needed of it.</summary>
    /// <param name="Flags">The offset of <c>ContextFlags</c>.</param>
    /// <param name="ControlRegisters">The value that asks for the control registers.</param>
    /// <param name="InstructionPointer">The offset of <c>Rip</c> or <c>Pc</c>.</param>
    private readonly record struct ContextLayout(int Flags, uint ControlRegisters, int InstructionPointer)
    {
        public static ContextLayout Current
            => RuntimeInformation.ProcessArchitecture == Architecture.X64 ? new(0x30, 0x0010_0001, 0xF8) : new(0, 0x0040_0001, 0x108);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ModuleInfo
    {
        public nint Base;
        public uint Size;
        public nint EntryPoint;
    }

    /// <summary><c>PROCESS_MEMORY_COUNTERS_EX</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryCounters
    {
        public uint Size;
        public uint PageFaults;
        public nuint PeakWorkingSet;
        public nuint WorkingSet;
        public nuint PeakPagedPool;
        public nuint PagedPool;
        public nuint PeakNonPagedPool;
        public nuint NonPagedPool;
        public nuint PagefileUsage;
        public nuint PeakPagefileUsage;
        public nuint PrivateUsage;
    }
}
