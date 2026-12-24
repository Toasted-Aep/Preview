using System.Globalization;
using System.IO.Compression;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Editing;

/// <summary>
/// Gives one placement of a shared XObject its own object: the <c>Do</c> operation of that placement gets a new resource
/// name, the page (or form) that holds it gets its own copy of the content and of the resource dictionary, and everything
/// else keeps drawing the original. When the placement is inside a form that is itself used several times, that form is
/// copied in the same way, up to the page.
/// </summary>
/// <remarks>
/// Only the name operand changes in the content; every other byte stays, so text positions, clipping and marked content are
/// not regenerated. Objects that other pages may share (content streams, resource dictionaries, forms) are never edited in
/// place: they are copied, and the page refers to the copy.
/// </remarks>
internal static class PdfImagePlacementSplitter
{
    /// <summary>Makes a draw show another XObject.</summary>
    /// <param name="update">The update that receives the new and changed objects.</param>
    /// <param name="pageIndex">The page.</param>
    /// <param name="draw">The draw to change.</param>
    /// <param name="replacement">The XObject it shows from now on.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/> for one of its own.</param>
    /// <exception cref="NotSupportedException">The file's structure does not allow it; nothing was changed.</exception>
    public static void Redirect(PdfIncrementalUpdate update, int pageIndex, PdfDraw draw, PdfReference replacement, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(update);
        ArgumentNullException.ThrowIfNull(draw);
        ArgumentNullException.ThrowIfNull(replacement);
        var reader = update.Reader;
        budget ??= PdfWorkBudget.ForContent(reader.Data.Length, reader.Cancellation);
        var (pageNumber, page) = PdfFileStructure.GetPageRefs(reader)[pageIndex];
        if (pageNumber == 0)
        {
            throw Unsupported();
        }

        while (draw.Container is { } container)
        {
            var form = RedirectInForm(reader, page, container, draw, replacement);
            if (!PdfContentDraws.IsShared(reader, container.Target.Number, budget))
            {
                update.Replace(container.Target.Number, form);
                return;
            }

            // A copy is not the content the structure tree refers to; the original keeps that role.
            form.Dictionary["StructParent"] = null;
            form.Dictionary["StructParents"] = null;
            replacement = update.Add(form);
            draw = container;
        }

        var changed = Clone(page);
        changed["Resources"] = AddXObject(reader, reader.ResolveDictionary(reader.GetInherited(page, "Resources")), replacement, out var name);
        changed["Contents"] = RedirectInContents(update, page, draw, name);
        update.Replace(pageNumber, changed);
    }

    /// <summary>Compresses data for a <c>/FlateDecode</c> stream.</summary>
    /// <param name="data">The data.</param>
    /// <returns>The compressed data.</returns>
    public static byte[] Deflate(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        using var output = new MemoryStream((data.Length / 4) + 64);
        using (var z = new ZLibStream(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            z.Write(data);
        }

        return output.ToArray();
    }

    private static PdfStream RedirectInForm(PdfFileReader reader, PdfDictionary page, PdfDraw container, PdfDraw draw, PdfReference replacement)
    {
        var content = PdfFilters.Decode(container.Stream, reader.Resolve) ?? throw Unsupported();
        var dictionary = Clone(container.Stream.Dictionary);
        dictionary["Resources"] = AddXObject(reader, GetResources(reader, page, container), replacement, out var name);
        return Compress(dictionary, Rename(content, draw.NameStart, draw.NameEnd, name));
    }

    /// <summary>Copies the one content stream of the page that holds the draw; the page's other streams stay shared.</summary>
    private static PdfObject RedirectInContents(PdfIncrementalUpdate update, PdfDictionary page, PdfDraw draw, string name)
    {
        var reader = update.Reader;
        IReadOnlyList<PdfObject> items = reader.Resolve(page["Contents"]) switch
        {
            PdfArray array => array.Items,
            PdfStream => [page["Contents"]!],
            _ => throw Unsupported(),
        };
        var result = new List<PdfObject>(items.Count);
        var offset = 0; // As PdfFileReader.GetPageContent joins the streams: one line feed after each.
        var renamed = false;
        foreach (var item in items)
        {
            if (reader.Resolve(item) is not PdfStream stream)
            {
                continue;
            }

            var content = PdfFilters.Decode(stream, reader.Resolve) ?? throw Unsupported();
            if (draw.NameStart >= offset && draw.NameEnd <= offset + content.Length)
            {
                result.Add(update.Add(Compress(Clone(stream.Dictionary), Rename(content, draw.NameStart - offset, draw.NameEnd - offset, name))));
                renamed = true;
            }
            else
            {
                result.Add(item);
            }

            offset += content.Length + 1;
        }

        return renamed ? new PdfArray(result) : throw Unsupported();
    }

    private static byte[] Rename(byte[] content, int start, int end, string name)
    {
        if (start < 0 || end <= start || end > content.Length || content[start] != (byte)'/')
        {
            throw Unsupported();
        }

        return [.. content.AsSpan(0, start), (byte)'/', .. name.Select(c => (byte)c), .. content.AsSpan(end)];
    }

    private static PdfStream Compress(PdfDictionary dictionary, byte[] content)
    {
        foreach (var key in new[] { "DecodeParms", "DP", "F", "FFilter", "FDecodeParms", "DL" })
        {
            dictionary[key] = null;
        }

        dictionary["Filter"] = new PdfName("FlateDecode");
        return new PdfStream(dictionary, Deflate(content));
    }

    /// <summary>Returns the resources a form draws with: its own, or those of the content that draws it.</summary>
    private static PdfDictionary? GetResources(PdfFileReader reader, PdfDictionary page, PdfDraw? container)
        => container is null
            ? reader.ResolveDictionary(reader.GetInherited(page, "Resources"))
            : reader.ResolveDictionary(container.Stream.Dictionary["Resources"]) ?? GetResources(reader, page, container.Container);

    private static PdfDictionary AddXObject(PdfFileReader reader, PdfDictionary? resources, PdfReference target, out string name)
    {
        var copy = Clone(resources);
        var xobjects = Clone(reader.ResolveDictionary(resources?["XObject"]));
        var index = target.Number;
        do
        {
            name = string.Create(CultureInfo.InvariantCulture, $"PCIm{index++}");
        }
        while (xobjects.ContainsKey(name));

        xobjects[name] = target;
        copy["XObject"] = xobjects;
        return copy;
    }

    private static PdfDictionary Clone(PdfDictionary? source)
    {
        var copy = new PdfDictionary();
        foreach (var (key, value) in source?.Entries ?? [])
        {
            copy[key] = value;
        }

        return copy;
    }

    private static NotSupportedException Unsupported()
        => new("This picture is used in several places, and this PDF does not allow changing only one of them.");
}
