using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace PreviewClone.Scene3D.Native;

/// <summary>
/// Opens and extracts a USD or VDB document once in a process of its own (<c>Preview3DEngineCheck.exe</c>) before the App
/// opens it. OpenUSD's crate reader can fault, loop forever or ask for absurd amounts of memory on a file with a single
/// damaged byte; in the App that would end the process, or block the one thread every 3D document shares. The helper limits
/// its own memory and run time, so it ends even when the App is gone.
/// </summary>
internal static partial class DocumentCheck
{
    /// <summary>The helper's file name (installed next to the engine DLL).</summary>
    public const string FileName = "Preview3DEngineCheck.exe";

    private const int ExitSafe = 0;
    private const int ExitOutOfMemory = 4;
    private const int ExitTimeLimit = 5;

    /// <summary>Returns the default time limit: generous, because a referenced layer or a throttled PC can be slow.</summary>
    /// <param name="fileSize">The document size in bytes.</param>
    /// <returns>Two minutes plus two seconds per megabyte, at most 20 minutes.</returns>
    public static TimeSpan DefaultTimeLimit(long fileSize)
        => TimeSpan.FromSeconds(Math.Min(120 + (fileSize / (1024.0 * 1024.0) * 2), 1200));

    /// <summary>Checks a document.</summary>
    /// <param name="engineDirectory">The folder of the native engine.</param>
    /// <param name="path">The document.</param>
    /// <param name="timeLimit">The time limit.</param>
    /// <param name="logger">The logger.</param>
    /// <param name="ct">Cancellation token (ends the helper).</param>
    /// <param name="memoryLimitMegabytes">The memory limit, or <see langword="null"/> for three quarters of the free memory.</param>
    /// <returns>A task that completes when the document may be opened in this process.</returns>
    /// <exception cref="InvalidDataException">The document makes the engine fail.</exception>
    /// <exception cref="Scene3DNativeException">The helper cannot run.</exception>
    public static async Task RunAsync(string engineDirectory, string path, TimeSpan timeLimit, ILogger logger, CancellationToken ct, long? memoryLimitMegabytes = null)
    {
        var name = Path.GetFileName(path);
        var seconds = Math.Max(1, (int)Math.Ceiling(timeLimit.TotalSeconds));
        var start = new ProcessStartInfo(Path.Combine(engineDirectory, FileName))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = engineDirectory,
        };
        start.ArgumentList.Add(path);
        start.ArgumentList.Add((memoryLimitMegabytes ?? FreeMemoryShare()).ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(seconds.ToString(CultureInfo.InvariantCulture));
        using var process = new Process { StartInfo = start };
        try
        {
            process.Start();
        }
        catch (Win32Exception ex)
        {
            throw new Scene3DNativeException(Pv3d.Unavailable, $"\"{name}\" could not be checked before opening it: {ex.Message}");
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds + 30)); // the helper stops itself; this covers a frozen helper
        int exitCode;
        try
        {
            await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            ct.ThrowIfCancellationRequested();
            exitCode = ExitTimeLimit;
        }

        if (exitCode == ExitSafe)
        {
            return;
        }

        logger.LogWarning("The 3D document check refused {Path} (exit code 0x{ExitCode:X})", path, exitCode);
        throw new InvalidDataException(exitCode switch
        {
            ExitOutOfMemory => $"\"{name}\" is damaged, or it needs more memory than this PC has free.",
            ExitTimeLimit => $"\"{name}\" is probably damaged: reading it took longer than {seconds} seconds.",
            _ => $"\"{name}\" is damaged: reading it makes the 3D engine fail.",
        });
    }

    private static long FreeMemoryShare()
    {
        // Three quarters of the free physical memory: more would only page, and the App needs the same amount afterwards.
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? Math.Max(2048, (long)(status.AvailablePhysical / 4 * 3 / (1024 * 1024))) : 4096;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>MEMORYSTATUSEX.</summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill();
            process.WaitForExit(5000);
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
        {
            // It ended meanwhile.
        }
    }
}
