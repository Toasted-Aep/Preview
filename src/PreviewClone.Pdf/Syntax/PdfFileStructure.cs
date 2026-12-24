namespace PreviewClone.Pdf.Syntax;

/// <summary>An image drawn by a page's content, in depth-first content order (images of form XObjects included).</summary>
/// <param name="Reference">The image XObject, or <see langword="null"/> for an inline image (<c>BI … EI</c>).</param>
/// <param name="Stream">The image XObject stream, or <see langword="null"/> for an inline image.</param>
/// <param name="Draw">The <c>Do</c> operation that draws it, or <see langword="null"/> for an inline image.</param>
internal sealed record PdfImagePlacement(PdfReference? Reference, PdfStream? Stream, PdfDraw? Draw = null)
{
    /// <summary>Gets a value indicating whether the image is inline in the content stream.</summary>
    public bool IsInline => Reference is null;

    /// <summary>Gets the <c>/Width</c> of an XObject image, or -1.</summary>
    public int Width => Stream?.Dictionary["Width"] is PdfNumber n ? (int)n.AsLong : -1;

    /// <summary>Gets the <c>/Height</c> of an XObject image, or -1.</summary>
    public int Height => Stream?.Dictionary["Height"] is PdfNumber n ? (int)n.AsLong : -1;
}

/// <summary>Where the structure element that owns a marked-content sequence is.</summary>
/// <param name="Element">The structure element (a <c>Figure</c> once resolved).</param>
/// <param name="Number">The object number of the indirect object holding it.</param>
internal sealed record PdfStructElementRef(PdfDictionary Element, int Number);

/// <summary>Read-only navigation of the file structure for the M3 edits PDFium has no API for.</summary>
internal static class PdfFileStructure
{
    private const int MaxDepth = 64;

    /// <summary>The most entries of a structure tree that are looked at (half a second).</summary>
    private const int MaxTreeEntries = 10_000_000;

    /// <summary>The most images of one page that are listed; a page that draws more cannot be edited image by image.</summary>
    private const int MaxPlacements = 1_000_000;

    /// <summary>Lists the pages with the object numbers of their dictionaries (0 for a direct page dictionary).</summary>
    /// <param name="reader">The file.</param>
    /// <returns>The pages in document order.</returns>
    public static IReadOnlyList<(int Number, PdfDictionary Page)> GetPageRefs(PdfFileReader reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var pages = new List<(int, PdfDictionary)>();
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        if (reader.GetCatalog() is { } catalog && reader.ResolveDictionary(catalog["Pages"]) is { } root)
        {
            Walk(root, catalog["Pages"] is PdfReference r ? r.Number : 0, 0);
        }

        return pages;

        void Walk(PdfDictionary node, int number, int depth)
        {
            if (depth > MaxDepth || !visited.Add(node))
            {
                return;
            }

            if (reader.Resolve(node["Kids"]) is PdfArray kids && node.GetName("Type") != "Page")
            {
                foreach (var kid in kids.Items)
                {
                    if (reader.ResolveDictionary(kid) is { } child)
                    {
                        Walk(child, kid is PdfReference kr ? kr.Number : 0, depth + 1);
                    }
                }
            }
            else
            {
                pages.Add((number, node));
            }
        }
    }

    /// <summary>Lists the images a page draws, in the order PDFium creates its image objects.</summary>
    /// <param name="reader">The file.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/> for one of its own.</param>
    /// <returns>The placements, or <see langword="null"/> when the content cannot be decoded or draws without end.</returns>
    public static IReadOnlyList<PdfImagePlacement>? GetImagePlacements(PdfFileReader reader, int pageIndex, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        var pages = GetPageRefs(reader);
        if (pageIndex < 0 || pageIndex >= pages.Count)
        {
            return null;
        }

        var placements = new List<PdfImagePlacement>();
        var readable = PdfContentDraws.Visit(reader, pages[pageIndex].Page, draw =>
        {
            if (draw is null)
            {
                placements.Add(new PdfImagePlacement(null, null));
            }
            else if (draw.Stream.Dictionary.GetName("Subtype") == "Image")
            {
                placements.Add(new PdfImagePlacement(draw.Target, draw.Stream, draw));
            }

            return placements.Count <= MaxPlacements;
        }, budget);
        return readable && placements.Count <= MaxPlacements ? placements : null;
    }

    /// <summary>
    /// Finds the <c>Figure</c> structure element owning a marked-content id on a page: the owner is looked up through the
    /// parent tree (falling back to a walk of the structure tree), then the owner and its ancestors are searched for an
    /// element whose type is <c>Figure</c> (directly or through the role map).
    /// </summary>
    /// <param name="reader">The file.</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="mcid">The marked-content id.</param>
    /// <returns>The figure, or <see langword="null"/> when no figure owns the content.</returns>
    public static PdfStructElementRef? FindFigure(PdfFileReader reader, int pageIndex, int mcid)
    {
        ArgumentNullException.ThrowIfNull(reader);
        if (reader.GetCatalog() is not { } catalog || reader.ResolveDictionary(catalog["StructTreeRoot"]) is not { } root)
        {
            return null;
        }

        var pages = GetPageRefs(reader);
        if (pageIndex < 0 || pageIndex >= pages.Count)
        {
            return null;
        }

        var (pageNumber, page) = pages[pageIndex];
        var owner = FindOwnerInParentTree(reader, root, page, mcid) ?? FindOwnerInTree(reader, root, pageNumber, mcid);
        var roleMap = reader.ResolveDictionary(root["RoleMap"]);
        var visited = new HashSet<int>();
        for (var depth = 0; owner is not null && depth < MaxDepth && visited.Add(owner.Number); depth++)
        {
            if (IsFigure(reader, owner.Element, roleMap))
            {
                return owner;
            }

            owner = owner.Element["P"] is PdfReference parent && reader.ResolveDictionary(parent) is { } p && p.GetName("Type") != "StructTreeRoot" && !ReferenceEquals(p, root)
                ? new PdfStructElementRef(p, parent.Number)
                : null;
        }

        return null;
    }

    /// <summary>Returns whether the catalog has a structure tree (alt text can be stored).</summary>
    /// <param name="reader">The file.</param>
    /// <returns>Whether the document is tagged.</returns>
    public static bool HasStructureTree(PdfFileReader reader)
        => reader.GetCatalog() is { } catalog && reader.ResolveDictionary(catalog["StructTreeRoot"]) is not null;

    private static bool IsFigure(PdfFileReader reader, PdfDictionary element, PdfDictionary? roleMap)
    {
        var type = element.GetName("S");
        for (var i = 0; type is not null && i < 8; i++)
        {
            if (type == "Figure")
            {
                return true;
            }

            type = roleMap is null ? null : (reader.Resolve(roleMap[type]) as PdfName)?.Value;
        }

        return false;
    }

    private static PdfStructElementRef? FindOwnerInParentTree(PdfFileReader reader, PdfDictionary root, PdfDictionary page, int mcid)
    {
        if (reader.Resolve(page["StructParents"]) is not PdfNumber key
            || reader.ResolveDictionary(root["ParentTree"]) is not { } tree
            || reader.Resolve(LookupNumberTree(reader, tree, key.AsLong, 0, new(ReferenceEqualityComparer.Instance))) is not PdfArray owners
            || mcid < 0 || mcid >= owners.Count
            || owners[mcid] is not PdfReference ownerRef
            || reader.ResolveDictionary(ownerRef) is not { } owner)
        {
            return null;
        }

        return new PdfStructElementRef(owner, ownerRef.Number);
    }

    private static PdfObject? LookupNumberTree(PdfFileReader reader, PdfDictionary node, long key, int depth, HashSet<PdfDictionary> visited)
    {
        if (depth > MaxDepth || !visited.Add(node))
        {
            return null;
        }

        if (reader.Resolve(node["Nums"]) is PdfArray nums)
        {
            for (var i = 0; i + 1 < nums.Count; i += 2)
            {
                if (reader.Resolve(nums[i]) is PdfNumber n && n.AsLong == key)
                {
                    return nums[i + 1];
                }
            }
        }

        if (reader.Resolve(node["Kids"]) is PdfArray kids)
        {
            foreach (var kid in kids.Items)
            {
                if (reader.ResolveDictionary(kid) is not { } child)
                {
                    continue;
                }

                if (reader.Resolve(child["Limits"]) is PdfArray { Count: 2 } limits
                    && reader.Resolve(limits[0]) is PdfNumber low && reader.Resolve(limits[1]) is PdfNumber high
                    && (key < low.AsLong || key > high.AsLong))
                {
                    continue;
                }

                if (LookupNumberTree(reader, child, key, depth + 1, visited) is { } found)
                {
                    return found;
                }
            }
        }

        return null;
    }

    private static PdfStructElementRef? FindOwnerInTree(PdfFileReader reader, PdfDictionary root, int pageNumber, int mcid)
    {
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var entries = 0; // Many elements can share one long list of kids.
        return Visit(root["K"], root, 0, null, 0);

        PdfStructElementRef? Visit(PdfObject? kids, PdfDictionary parent, int parentNumber, int? pageOfParent, int depth)
        {
            if (depth > MaxDepth || kids is null)
            {
                return null;
            }

            IReadOnlyList<PdfObject> items = reader.Resolve(kids) is PdfArray array ? array.Items : [kids];

            foreach (var item in items)
            {
                if (++entries > MaxTreeEntries)
                {
                    return null;
                }

                var value = reader.Resolve(item);
                if (value is PdfNumber number)
                {
                    if (parentNumber > 0 && number.AsLong == mcid && pageOfParent == pageNumber)
                    {
                        return new PdfStructElementRef(parent, parentNumber);
                    }

                    continue;
                }

                if (reader.ResolveDictionary(item) is not { } dictionary || !visited.Add(dictionary))
                {
                    continue;
                }

                var type = dictionary.GetName("Type");
                if (type == "MCR")
                {
                    var mcrPage = dictionary["Pg"] is PdfReference pg ? pg.Number : pageOfParent;
                    if (parentNumber > 0 && reader.Resolve(dictionary["MCID"]) is PdfNumber id && id.AsLong == mcid && mcrPage == pageNumber)
                    {
                        return new PdfStructElementRef(parent, parentNumber);
                    }

                    continue;
                }

                if (type == "OBJR" || !dictionary.ContainsKey("S"))
                {
                    continue;
                }

                var elementNumber = item is PdfReference r ? r.Number : 0;
                var elementPage = dictionary["Pg"] is PdfReference ep ? ep.Number : pageOfParent;
                if (Visit(dictionary["K"], dictionary, elementNumber, elementPage, depth + 1) is { } found)
                {
                    return found;
                }
            }

            return null;
        }
    }
}
