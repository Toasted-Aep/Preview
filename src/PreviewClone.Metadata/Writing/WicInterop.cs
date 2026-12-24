using System.Runtime.InteropServices;
using System.Text;

namespace PreviewClone.Metadata.Writing;

/// <summary>
/// A minimal <c>PROPVARIANT</c> (24 bytes on 64-bit, 16 bytes on 32-bit). Only the variant types the metadata writer
/// needs are produced or interpreted: <c>VT_UI4</c>, <c>VT_LPSTR</c>, <c>VT_LPWSTR</c>, <c>VT_UNKNOWN</c> and string
/// vectors.
/// </summary>
/// <remarks>
/// Layout: <c>vt</c> at offset 0, three reserved words, then the union at offset 8. Scalar and pointer members live at
/// offset 8; counted arrays (<c>CALPSTR</c>, <c>CALPWSTR</c>) store <c>cElems</c> at offset 8 and <c>pElems</c> at the next
/// pointer-aligned slot, which is exactly <see cref="Value2"/> on both 32-bit and 64-bit processes.
/// </remarks>
[StructLayout(LayoutKind.Sequential)]
internal struct PropVariant
{
    public const ushort VtEmpty = 0;
    public const ushort VtUnknown = 13;
    public const ushort VtUi4 = 19;
    public const ushort VtLpstr = 30;
    public const ushort VtLpwstr = 31;
    public const ushort VtVector = 0x1000;

    public ushort VarType;
    private ushort _reserved1;
    private ushort _reserved2;
    private ushort _reserved3;
    public nint Value1;
    public nint Value2;
}

/// <summary>Raw vtable access to the WIC metadata query interfaces (the Vortice projection marshals PROPVARIANT lossily).</summary>
internal static unsafe partial class WicNative
{
    /// <summary>WINCODEC_ERR_PROPERTYNOTFOUND.</summary>
    public const int PropertyNotFound = unchecked((int)0x88982F40);

    /// <summary>WINCODEC_ERR_TOOMUCHMETADATA (not enough padding for an in-place update).</summary>
    public const int TooMuchMetadata = unchecked((int)0x88982F52);

    /// <summary>GUID_MetadataFormatXMPBag.</summary>
    public static readonly Guid MetadataFormatXmpBag = new("833CCA5F-DCB7-4516-806F-6596AB26DCE4");

    /// <summary>GUID_MetadataFormatXMPAlt.</summary>
    public static readonly Guid MetadataFormatXmpAlt = new("7B08A675-91AA-481B-A798-4DA94908613B");

    /// <summary>IID_IWICMetadataBlockReader.</summary>
    public static readonly Guid IidMetadataBlockReader = new("FEAA2A8D-B3F3-43E4-B25C-D1DE990A1AE1");

    /// <summary>IID_IWICMetadataBlockWriter.</summary>
    public static readonly Guid IidMetadataBlockWriter = new("08FB9676-B444-41E8-8DBE-6A53A542BFF1");

    // IUnknown: 0 QueryInterface, 1 AddRef, 2 Release.
    // IWICMetadataQueryReader: 3 GetContainerFormat, 4 GetLocation, 5 GetMetadataByName, 6 GetEnumerator.
    // IWICMetadataQueryWriter: 7 SetMetadataByName, 8 RemoveMetadataByName.
    // IWICMetadataBlockReader: 3 GetContainerFormat, 4 GetCount, 5 GetReaderByIndex, 6 GetEnumerator.
    // IWICMetadataBlockWriter: 7 InitializeFromBlockReader, 8 GetWriterByIndex, 9 AddWriter, 10 SetWriterByIndex, 11 RemoveWriterByIndex.
    private const int SlotQueryInterface = 0;
    private const int SlotRelease = 2;
    private const int SlotGetMetadataByName = 5;
    private const int SlotSetMetadataByName = 7;
    private const int SlotRemoveMetadataByName = 8;
    private const int SlotInitializeFromBlockReader = 7;

    /// <summary>Reads a value; the caller must <see cref="PropVariantClear"/> it.</summary>
    public static int GetMetadataByName(nint reader, string name, out PropVariant value)
    {
        ArgumentNullException.ThrowIfNull(name);
        var fn = (delegate* unmanaged<nint, char*, PropVariant*, int>)Slot(reader, SlotGetMetadataByName);
        PropVariant result = default;
        int hr;
        fixed (char* pName = name)
        {
            hr = fn(reader, pName, &result);
        }

        value = result;
        return hr;
    }

    /// <summary>Writes a value (WIC copies it; the caller keeps ownership of <paramref name="value"/>).</summary>
    public static int SetMetadataByName(nint writer, string name, ref PropVariant value)
    {
        ArgumentNullException.ThrowIfNull(name);
        var fn = (delegate* unmanaged<nint, char*, PropVariant*, int>)Slot(writer, SlotSetMetadataByName);
        fixed (char* pName = name)
        fixed (PropVariant* pValue = &value)
        {
            return fn(writer, pName, pValue);
        }
    }

    /// <summary>Removes a value or block.</summary>
    public static int RemoveMetadataByName(nint writer, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        var fn = (delegate* unmanaged<nint, char*, int>)Slot(writer, SlotRemoveMetadataByName);
        fixed (char* pName = name)
        {
            return fn(writer, pName);
        }
    }

    /// <summary>Queries an interface; returns 0 when unsupported.</summary>
    public static nint QueryInterface(nint unknown, Guid iid)
    {
        var fn = (delegate* unmanaged<nint, Guid*, nint*, int>)Slot(unknown, SlotQueryInterface);
        nint result = 0;
        var hr = fn(unknown, &iid, &result);
        return hr >= 0 ? result : 0;
    }

    /// <summary>Releases a COM pointer obtained from <see cref="QueryInterface"/>.</summary>
    public static void Release(nint unknown)
    {
        if (unknown == 0)
        {
            return;
        }

        var fn = (delegate* unmanaged<nint, uint>)Slot(unknown, SlotRelease);
        fn(unknown);
    }

    /// <summary>Copies every metadata block of a decoded frame into a frame encoder (lossless metadata copy).</summary>
    /// <returns>The HRESULT, or a failure when either side lacks the block interfaces.</returns>
    public static int CopyMetadataBlocks(nint frameDecode, nint frameEncode)
    {
        var reader = QueryInterface(frameDecode, IidMetadataBlockReader);
        var writer = QueryInterface(frameEncode, IidMetadataBlockWriter);
        try
        {
            if (reader == 0 || writer == 0)
            {
                return unchecked((int)0x80004002); // E_NOINTERFACE
            }

            var fn = (delegate* unmanaged<nint, nint, int>)Slot(writer, SlotInitializeFromBlockReader);
            return fn(writer, reader);
        }
        finally
        {
            Release(reader);
            Release(writer);
        }
    }

    [LibraryImport("ole32.dll")]
    public static partial int PropVariantClear(ref PropVariant value);

    private static void* Slot(nint instance, int index)
    {
        if (instance == 0)
        {
            throw new ArgumentNullException(nameof(instance), "A COM interface pointer is required.");
        }

        return (*(void***)instance)[index];
    }
}

/// <summary>Owns the unmanaged memory behind a <see cref="PropVariant"/> built by the writer.</summary>
internal sealed class PropVariantBuilder : IDisposable
{
    private readonly List<nint> _allocations = [];

    /// <summary>Builds a <c>VT_UI4</c>.</summary>
    public static PropVariant UInt32(uint value) => new() { VarType = PropVariant.VtUi4, Value1 = (nint)value };

    /// <summary>Builds a <c>VT_UNKNOWN</c> (the pointer is borrowed, not AddRef'd).</summary>
    public static PropVariant Unknown(nint unknown) => new() { VarType = PropVariant.VtUnknown, Value1 = unknown };

    /// <summary>Builds a <c>VT_LPWSTR</c>.</summary>
    public PropVariant WideString(string value)
        => new() { VarType = PropVariant.VtLpwstr, Value1 = Track(Marshal.StringToCoTaskMemUni(value)) };

    /// <summary>Builds a <c>VT_LPSTR</c> holding UTF-8 bytes.</summary>
    public PropVariant AnsiString(string value)
        => new() { VarType = PropVariant.VtLpstr, Value1 = AllocUtf8(value) };

    /// <summary>Builds a <c>VT_VECTOR | VT_LPSTR</c> holding UTF-8 strings.</summary>
    public PropVariant AnsiStringVector(IReadOnlyList<string> values)
    {
        var array = Track(Marshal.AllocCoTaskMem(Math.Max(1, values.Count) * IntPtr.Size));
        for (var i = 0; i < values.Count; i++)
        {
            Marshal.WriteIntPtr(array, i * IntPtr.Size, AllocUtf8(values[i]));
        }

        return new PropVariant { VarType = PropVariant.VtVector | PropVariant.VtLpstr, Value1 = values.Count, Value2 = array };
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var p in _allocations)
        {
            Marshal.FreeCoTaskMem(p);
        }

        _allocations.Clear();
    }

    private nint AllocUtf8(string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        var p = Track(Marshal.AllocCoTaskMem(bytes.Length + 1));
        Marshal.Copy(bytes, 0, p, bytes.Length);
        Marshal.WriteByte(p, bytes.Length, 0);
        return p;
    }

    private nint Track(nint p)
    {
        _allocations.Add(p);
        return p;
    }
}
