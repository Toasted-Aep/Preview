using System.Runtime.InteropServices;
using System.Text;
using SharpGen.Runtime;
using Vortice.Direct3D12;

namespace PreviewClone.Rendering.Internal;

/// <summary>
/// Tells what the graphics card was doing when it stopped (Direct3D "DRED"). It costs a little speed, so it is only on when the
/// environment variable PREVIEWCLONE_GPU_REPORT is 1. The two interfaces are called directly, because the types of the wrapper
/// library for them cannot be loaded.
/// </summary>
internal static unsafe partial class GpuCrashReport
{
    private const int ForcedOn = 2;
    private static readonly Guid SettingsId = new("82BC481C-6B9B-4030-AEDB-7EE3D1DF1E63");
    private static readonly Guid DataId = new("98931D33-5AE8-4791-AA3C-1A73A2934E71");

    private static readonly string[] Operations =
    [
        "SetMarker", "BeginEvent", "EndEvent", "DrawInstanced", "DrawIndexedInstanced", "ExecuteIndirect", "Dispatch", "CopyBufferRegion", "CopyTextureRegion", "CopyResource", "CopyTiles",
        "ResolveSubresource", "ClearRenderTargetView", "ClearUnorderedAccessView", "ClearDepthStencilView", "ResourceBarrier", "ExecuteBundle", "Present", "ResolveQueryData", "BeginSubmission", "EndSubmission",
    ];

    private static bool s_isOn;

    /// <summary>Turns the report on. Must be called before the device is made.</summary>
    public static void EnableIfAsked()
    {
        if (s_isOn || Environment.GetEnvironmentVariable("PREVIEWCLONE_GPU_REPORT") != "1")
        {
            return;
        }

        nint settings = 0;
        if (D3D12GetDebugInterface(SettingsId, &settings) >= 0 && settings != 0)
        {
            var table = *(void***)settings;
            ((delegate* unmanaged<nint, int, void>)table[3])(settings, ForcedOn);
            ((delegate* unmanaged<nint, int, void>)table[4])(settings, ForcedOn);
            Marshal.Release(settings);
            s_isOn = true;
        }
    }

    /// <summary>Returns the report of a device that was removed.</summary>
    /// <param name="device">The device.</param>
    /// <returns>The report, or <see langword="null"/>.</returns>
    public static string? Read(ID3D12Device device)
    {
        if (!s_isOn || Marshal.QueryInterface(device.NativePointer, DataId, out var data) < 0)
        {
            return null;
        }

        try
        {
            var text = new StringBuilder();
            var table = *(void***)data;
            BreadcrumbNode* head = null;
            if (((delegate* unmanaged<nint, BreadcrumbNode**, int>)table[3])(data, &head) >= 0)
            {
                for (var node = head; node != null; node = node->Next)
                {
                    var last = node->LastValue == null ? 0 : *node->LastValue;
                    if (last == 0 || last >= node->Count)
                    {
                        continue; // not started, or finished
                    }

                    text.AppendLine($"list '{Name(node->ListName, node->ListNameW)}' on '{Name(node->QueueName, node->QueueNameW)}' stopped at {last} of {node->Count}:");
                    for (var i = Math.Max(0, (int)last - 12); i < Math.Min(node->Count, last + 6); i++)
                    {
                        var operation = node->History[i];
                        text.AppendLine($"  {(i < last ? "done" : i == last ? "HERE" : "    ")} {i} {(operation < Operations.Length ? Operations[operation] : operation.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
                    }
                }
            }

            PageFault fault = default;
            if (((delegate* unmanaged<nint, PageFault*, int>)table[4])(data, &fault) >= 0 && fault.Address != 0)
            {
                text.AppendLine($"page fault at 0x{fault.Address:X}");
                Describe("exists", fault.Existing);
                Describe("was freed", fault.Freed);
            }

            return text.Length == 0 ? "nothing was running" : text.ToString();

            void Describe(string what, AllocationNode* node)
            {
                for (var i = 0; node != null && i < 12; node = node->Next, i++)
                {
                    text.AppendLine($"  {what}: '{Name(node->Name, node->NameW)}' type {node->Type}");
                }
            }
        }
        finally
        {
            Marshal.Release(data);
        }
    }

    private static string? Name(nint ansi, nint unicode) => unicode != 0 ? Marshal.PtrToStringUni(unicode) : ansi != 0 ? Marshal.PtrToStringAnsi(ansi) : null;

    [LibraryImport("d3d12.dll")]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static partial int D3D12GetDebugInterface(in Guid id, nint* result);

    [StructLayout(LayoutKind.Sequential)]
    private struct BreadcrumbNode
    {
        public nint ListName;
        public nint ListNameW;
        public nint QueueName;
        public nint QueueNameW;
        public nint List;
        public nint Queue;
        public uint Count;
        public uint* LastValue;
        public uint* History;
        public BreadcrumbNode* Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AllocationNode
    {
        public nint Name;
        public nint NameW;
        public uint Type;
        public AllocationNode* Next;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PageFault
    {
        public ulong Address;
        public AllocationNode* Existing;
        public AllocationNode* Freed;
    }
}
