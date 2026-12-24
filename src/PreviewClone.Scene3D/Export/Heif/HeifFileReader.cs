namespace PreviewClone.Scene3D.Export.Heif;

/// <summary>One item of a HEIF file.</summary>
/// <param name="Id">The item ID.</param>
/// <param name="Type">The item type (<c>hvc1</c>, <c>mime</c>, …).</param>
/// <param name="Name">The item name.</param>
/// <param name="ContentType">The MIME content type of <c>mime</c> items, or <see langword="null"/>.</param>
internal sealed record HeifItem(uint Id, string Type, string Name, string? ContentType);

/// <summary>One item property (the box content after the header).</summary>
/// <param name="Type">The property box type.</param>
/// <param name="Payload">The content (full boxes include version and flags).</param>
internal sealed record HeifProperty(string Type, byte[] Payload);

/// <summary>One entity group of a <c>grpl</c> box.</summary>
/// <param name="Type">The grouping type (for example <c>ster</c>).</param>
/// <param name="GroupId">The group ID.</param>
/// <param name="EntityIds">The member item IDs in order.</param>
internal sealed record HeifEntityGroup(string Type, uint GroupId, IReadOnlyList<uint> EntityIds);

/// <summary>The parsed structure of a HEIF file (verification of the spatial photo export).</summary>
internal sealed class HeifFileInfo
{
    /// <summary>Gets the major brand.</summary>
    public required string MajorBrand { get; init; }

    /// <summary>Gets the compatible brands.</summary>
    public required IReadOnlyList<string> CompatibleBrands { get; init; }

    /// <summary>Gets the handler type of the meta box.</summary>
    public required string Handler { get; init; }

    /// <summary>Gets the primary item ID.</summary>
    public required uint PrimaryItemId { get; init; }

    /// <summary>Gets the items.</summary>
    public required IReadOnlyList<HeifItem> Items { get; init; }

    /// <summary>Gets the properties in <c>ipco</c> order (association index − 1).</summary>
    public required IReadOnlyList<HeifProperty> Properties { get; init; }

    /// <summary>Gets the property associations per item (1-based index, essential flag).</summary>
    public required IReadOnlyDictionary<uint, IReadOnlyList<(int Index, bool Essential)>> Associations { get; init; }

    /// <summary>Gets the entity groups.</summary>
    public required IReadOnlyList<HeifEntityGroup> Groups { get; init; }

    /// <summary>Gets the item references (type, from, to).</summary>
    public required IReadOnlyList<(string Type, uint From, IReadOnlyList<uint> To)> References { get; init; }

    /// <summary>Gets the item extents (absolute offset, length) per item.</summary>
    public required IReadOnlyDictionary<uint, IReadOnlyList<(long Offset, long Length)>> Locations { get; init; }

    /// <summary>Returns the first property of a type associated with an item, or <see langword="null"/>.</summary>
    /// <param name="itemId">The item.</param>
    /// <param name="type">The property type.</param>
    /// <returns>The property.</returns>
    public HeifProperty? GetProperty(uint itemId, string type)
        => Associations.TryGetValue(itemId, out var list)
            ? list.Select(a => a.Index >= 1 && a.Index <= Properties.Count ? Properties[a.Index - 1] : null).FirstOrDefault(p => p?.Type == type)
            : null;

    /// <summary>Reads the data of an item.</summary>
    /// <param name="file">The file bytes.</param>
    /// <param name="itemId">The item.</param>
    /// <returns>The concatenated extents.</returns>
    public byte[] ReadItemData(byte[] file, uint itemId)
    {
        if (!Locations.TryGetValue(itemId, out var extents))
        {
            throw new InvalidDataException($"Item {itemId} has no location.");
        }

        using var stream = new MemoryStream();
        foreach (var (offset, length) in extents)
        {
            stream.Write(IsoBmff.Slice(file, offset, length));
        }

        return stream.ToArray();
    }
}

/// <summary>Parses the HEIF boxes the spatial photo writer uses (bounds-checked; unknown boxes are skipped).</summary>
internal static class HeifFileReader
{
    /// <summary>Parses a HEIF file.</summary>
    /// <param name="file">The file bytes.</param>
    /// <returns>The structure.</returns>
    /// <exception cref="InvalidDataException">The file is not a well-formed HEIF.</exception>
    public static HeifFileInfo Read(byte[] file)
    {
        ArgumentNullException.ThrowIfNull(file);
        ReadOnlySpan<byte> data = file;
        var top = IsoBmff.ReadBoxes(data, 0, data.Length);
        if (top.Count == 0 || top[0].Type != "ftyp")
        {
            throw new InvalidDataException("A HEIF file starts with an 'ftyp' box.");
        }

        var ftyp = top[0];
        var brands = new List<string>();
        for (var o = ftyp.ContentOffset + 8; o + 4 <= ftyp.End; o += 4)
        {
            brands.Add(IsoBmff.FourCC(data, o));
        }

        var meta = top.FirstOrDefault(b => b.Type == "meta");
        if (meta.Type != "meta")
        {
            throw new InvalidDataException("The HEIF has no 'meta' box.");
        }

        var children = IsoBmff.ReadBoxes(data, meta.ContentOffset + 4, meta.End);
        if (children.Count == 0 || children[0].Type != "hdlr")
        {
            throw new InvalidDataException("The 'meta' box must start with 'hdlr'.");
        }

        var handler = IsoBmff.FourCC(data, children[0].ContentOffset + 8);
        uint primary = 0;
        var items = new List<HeifItem>();
        var properties = new List<HeifProperty>();
        var associations = new Dictionary<uint, IReadOnlyList<(int, bool)>>();
        var groups = new List<HeifEntityGroup>();
        var references = new List<(string, uint, IReadOnlyList<uint>)>();
        var locations = new Dictionary<uint, IReadOnlyList<(long, long)>>();
        foreach (var box in children)
        {
            var version = box.ContentLength > 0 ? data[box.ContentOffset] : (byte)0;
            switch (box.Type)
            {
                case "pitm":
                    primary = version == 0 ? IsoBmff.U16(data, box.ContentOffset + 4) : IsoBmff.U32(data, box.ContentOffset + 4);
                    break;
                case "iinf":
                    var skip = version == 0 ? 6 : 8;
                    foreach (var infe in IsoBmff.ReadBoxes(data, box.ContentOffset + skip, box.End).Where(b => b.Type == "infe"))
                    {
                        items.Add(ReadInfe(data, infe));
                    }

                    break;
                case "iloc":
                    ReadIloc(data, box, locations);
                    break;
                case "iref":
                    foreach (var reference in IsoBmff.ReadBoxes(data, box.ContentOffset + 4, box.End))
                    {
                        var wide = version != 0;
                        var o = reference.ContentOffset;
                        var from = wide ? IsoBmff.U32(data, o) : IsoBmff.U16(data, o);
                        o += wide ? 4 : 2;
                        var count = IsoBmff.U16(data, o);
                        o += 2;
                        var to = new List<uint>();
                        for (var i = 0; i < count; i++, o += wide ? 4 : 2)
                        {
                            to.Add(wide ? IsoBmff.U32(data, o) : IsoBmff.U16(data, o));
                        }

                        references.Add((reference.Type, from, to));
                    }

                    break;
                case "iprp":
                    ReadIprp(data, box, properties, associations);
                    break;
                case "grpl":
                    foreach (var group in IsoBmff.ReadBoxes(data, box.ContentOffset, box.End))
                    {
                        var o = group.ContentOffset + 4;
                        var id = IsoBmff.U32(data, o);
                        var count = IsoBmff.U32(data, o + 4);
                        if (count > 1024)
                        {
                            throw new InvalidDataException("Too many entities in a group.");
                        }

                        var entities = new List<uint>();
                        for (var i = 0; i < count; i++)
                        {
                            entities.Add(IsoBmff.U32(data, o + 8 + (i * 4)));
                        }

                        groups.Add(new HeifEntityGroup(group.Type, id, entities));
                    }

                    break;
            }
        }

        return new HeifFileInfo
        {
            MajorBrand = IsoBmff.FourCC(data, ftyp.ContentOffset),
            CompatibleBrands = brands,
            Handler = handler,
            PrimaryItemId = primary,
            Items = items,
            Properties = properties,
            Associations = associations,
            Groups = groups,
            References = references,
            Locations = locations,
        };
    }

    private static HeifItem ReadInfe(ReadOnlySpan<byte> data, IsoBox infe)
    {
        var version = data[infe.ContentOffset];
        if (version < 2)
        {
            throw new InvalidDataException("Only 'infe' version 2 and 3 are supported.");
        }

        var o = infe.ContentOffset + 4;
        uint id = version == 2 ? IsoBmff.U16(data, o) : IsoBmff.U32(data, o);
        o += version == 2 ? 2 : 4;
        o += 2; // item_protection_index
        var type = IsoBmff.FourCC(data, o);
        o += 4;
        var name = IsoBmff.CString(data, ref o, infe.End);
        var contentType = type == "mime" && o < infe.End ? IsoBmff.CString(data, ref o, infe.End) : null;
        return new HeifItem(id, type, name, contentType);
    }

    private static void ReadIloc(ReadOnlySpan<byte> data, IsoBox box, Dictionary<uint, IReadOnlyList<(long, long)>> locations)
    {
        var version = data[box.ContentOffset];
        var o = box.ContentOffset + 4;
        var sizes = IsoBmff.Slice(data, o, 2);
        int offsetSize = sizes[0] >> 4, lengthSize = sizes[0] & 0xF, baseSize = sizes[1] >> 4, indexSize = version > 0 ? sizes[1] & 0xF : 0;
        o += 2;
        uint count = version < 2 ? IsoBmff.U16(data, o) : IsoBmff.U32(data, o);
        o += version < 2 ? 2 : 4;
        for (var i = 0; i < count; i++)
        {
            uint id = version < 2 ? IsoBmff.U16(data, o) : IsoBmff.U32(data, o);
            o += version < 2 ? 2 : 4;
            if (version > 0)
            {
                if ((IsoBmff.U16(data, o) & 0xF) != 0)
                {
                    throw new InvalidDataException("Only file-offset item locations are supported.");
                }

                o += 2;
            }

            o += 2; // data_reference_index
            var baseOffset = ReadSized(data, ref o, baseSize);
            var extents = IsoBmff.U16(data, o);
            o += 2;
            var list = new List<(long, long)>();
            for (var e = 0; e < extents; e++)
            {
                _ = ReadSized(data, ref o, indexSize);
                var offset = ReadSized(data, ref o, offsetSize);
                var length = ReadSized(data, ref o, lengthSize);
                list.Add((baseOffset + offset, length));
            }

            locations[id] = list;
        }
    }

    private static void ReadIprp(ReadOnlySpan<byte> data, IsoBox iprp, List<HeifProperty> properties, Dictionary<uint, IReadOnlyList<(int, bool)>> associations)
    {
        var ipco = IsoBmff.RequireChild(data, iprp, "ipco");
        foreach (var property in IsoBmff.ReadBoxes(data, ipco.ContentOffset, ipco.End))
        {
            properties.Add(new HeifProperty(property.Type, data.Slice(property.ContentOffset, property.ContentLength).ToArray()));
        }

        foreach (var ipma in IsoBmff.ReadBoxes(data, iprp.ContentOffset, iprp.End).Where(b => b.Type == "ipma"))
        {
            var version = data[ipma.ContentOffset];
            var wideIndex = (data[ipma.ContentOffset + 3] & 1) != 0;
            var o = ipma.ContentOffset + 4;
            var count = IsoBmff.U32(data, o);
            o += 4;
            for (var i = 0; i < count; i++)
            {
                uint id = version < 1 ? IsoBmff.U16(data, o) : IsoBmff.U32(data, o);
                o += version < 1 ? 2 : 4;
                var n = IsoBmff.Slice(data, o, 1)[0];
                o++;
                var list = new List<(int, bool)>();
                for (var j = 0; j < n; j++)
                {
                    if (wideIndex)
                    {
                        var value = IsoBmff.U16(data, o);
                        list.Add((value & 0x7FFF, (value & 0x8000) != 0));
                        o += 2;
                    }
                    else
                    {
                        var value = IsoBmff.Slice(data, o, 1)[0];
                        list.Add((value & 0x7F, (value & 0x80) != 0));
                        o++;
                    }
                }

                associations[id] = list;
            }
        }
    }

    private static long ReadSized(ReadOnlySpan<byte> data, ref int offset, int size)
    {
        long value = size switch
        {
            0 => 0,
            4 => IsoBmff.U32(data, offset),
            8 => (long)IsoBmff.U64(data, offset),
            _ => throw new InvalidDataException($"Unsupported iloc field size {size}."),
        };
        offset += size;
        return value;
    }
}
