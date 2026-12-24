using System.Runtime.InteropServices;

namespace PreviewClone.Vision.Onnx;

/// <summary>One DXGI adapter in <c>IDXGIFactory1::EnumAdapters1</c> order (the index DirectML's device id refers to).</summary>
/// <param name="Index">The enumeration index (DirectML EP device id).</param>
/// <param name="Description">The adapter description.</param>
/// <param name="Luid">The adapter LUID (<c>HighPart &lt;&lt; 32 | LowPart</c>).</param>
/// <param name="IsSoftware">Whether this is a software adapter (WARP / Basic Render Driver).</param>
/// <param name="DedicatedVideoMemory">Dedicated video memory in bytes.</param>
public sealed record DxgiAdapter(int Index, string Description, long Luid, bool IsSoftware, long DedicatedVideoMemory);

/// <summary>
/// Enumerates DXGI adapters (plain COM vtable calls, no D3D device is created) so the ONNX DirectML execution provider can run on
/// the same adapter as the app's shared D3D12 device.
/// </summary>
internal static unsafe partial class DxgiAdapterLocator
{
    private const int DxgiErrorNotFound = unchecked((int)0x887A0002);
    private const uint AdapterFlagSoftware = 2;
    private const int MaxAdapters = 32;

    private static readonly Guid IidDxgiFactory1 = new("770aae78-f26f-4dba-a829-253c83d1b387");

    /// <summary>Lists the adapters; returns an empty list when DXGI is unavailable.</summary>
    /// <returns>The adapters in enumeration order.</returns>
    public static IReadOnlyList<DxgiAdapter> Enumerate()
    {
        var adapters = new List<DxgiAdapter>();
        nint factory;
        try
        {
            var iid = IidDxgiFactory1;
            if (CreateDXGIFactory1(&iid, &factory) < 0 || factory == 0)
            {
                return adapters;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            return adapters;
        }

        try
        {
            var factoryVtbl = *(nint**)factory;
            var enumAdapters1 = (delegate* unmanaged[Stdcall]<nint, uint, nint*, int>)factoryVtbl[12];
            for (uint i = 0; i < MaxAdapters; i++)
            {
                nint adapter = 0;
                var hr = enumAdapters1(factory, i, &adapter);
                if (hr == DxgiErrorNotFound || hr < 0 || adapter == 0)
                {
                    break;
                }

                try
                {
                    var adapterVtbl = *(nint**)adapter;
                    var getDesc1 = (delegate* unmanaged[Stdcall]<nint, AdapterDesc1*, int>)adapterVtbl[10];
                    AdapterDesc1 desc;
                    if (getDesc1(adapter, &desc) >= 0)
                    {
                        var name = new string(desc.Description);
                        var luid = ((long)desc.LuidHighPart << 32) | desc.LuidLowPart;
                        adapters.Add(new DxgiAdapter((int)i, name.Trim(), luid, (desc.Flags & AdapterFlagSoftware) != 0, (long)desc.DedicatedVideoMemory));
                    }
                }
                finally
                {
                    Release(adapter);
                }
            }
        }
        finally
        {
            Release(factory);
        }

        return adapters;
    }

    /// <summary>
    /// Picks the DirectML device index: the adapter whose LUID matches, else the first hardware adapter whose description matches,
    /// else the first hardware adapter (the system default), else <see langword="null"/>.
    /// </summary>
    /// <param name="adapters">The enumerated adapters.</param>
    /// <param name="luid">The app adapter's LUID, if known.</param>
    /// <param name="description">The app adapter's description, if known.</param>
    /// <returns>The adapter index, or <see langword="null"/> when no hardware adapter exists.</returns>
    public static int? SelectIndex(IReadOnlyList<DxgiAdapter> adapters, long? luid, string? description)
    {
        ArgumentNullException.ThrowIfNull(adapters);
        if (luid is { } id && adapters.FirstOrDefault(a => a.Luid == id) is { } byLuid)
        {
            return byLuid.Index;
        }

        if (!string.IsNullOrWhiteSpace(description)
            && adapters.FirstOrDefault(a => !a.IsSoftware && string.Equals(a.Description, description.Trim(), StringComparison.OrdinalIgnoreCase)) is { } byName)
        {
            return byName.Index;
        }

        return adapters.FirstOrDefault(a => !a.IsSoftware)?.Index;
    }

    private static void Release(nint unknown)
    {
        if (unknown != 0)
        {
            var vtbl = *(nint**)unknown;
            ((delegate* unmanaged[Stdcall]<nint, uint>)vtbl[2])(unknown);
        }
    }

    [LibraryImport("dxgi.dll")]
    private static partial int CreateDXGIFactory1(Guid* riid, nint* factory);

    [StructLayout(LayoutKind.Sequential)]
    private struct AdapterDesc1
    {
        public fixed char Description[128];
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public nuint DedicatedVideoMemory;
        public nuint DedicatedSystemMemory;
        public nuint SharedSystemMemory;
        public uint LuidLowPart;
        public int LuidHighPart;
        public uint Flags;
    }
}
