namespace PreviewClone.Pdf.Syntax;

/// <summary>One <c>Do</c> operation of a page: which XObject is drawn, and where its name is in the content that draws it.</summary>
/// <param name="Container">The draw of the form XObject whose content holds the operation, or <see langword="null"/> for the page's own content.</param>
/// <param name="NameStart">The offset of the name operand (its solidus) in the decoded content of the container.</param>
/// <param name="NameEnd">The offset behind the name operand.</param>
/// <param name="Target">The XObject drawn.</param>
/// <param name="Stream">The XObject stream.</param>
internal sealed record PdfDraw(PdfDraw? Container, int NameStart, int NameEnd, PdfReference Target, PdfStream Stream);

/// <summary>Walks the XObjects the pages of a file draw, and tells whether an XObject is used in more than one place.</summary>
internal static class PdfContentDraws
{
    private const int MaxFormDepth = 32;

    /// <summary>How a resource dictionary leads to an XObject.</summary>
    private enum Reach
    {
        /// <summary>It does not.</summary>
        None,

        /// <summary>Through <c>/XObject</c> entries (its own or those of forms): a <c>Do</c> operation can draw it.</summary>
        Drawable,

        /// <summary>Through a tiling pattern, a Type 3 font, a soft-mask group or another image's mask.</summary>
        Indirect,
    }

    /// <summary>
    /// Visits every XObject draw and inline image of a page in content order, the content of form XObjects included
    /// (depth-first), which is the order PDFium creates its page objects in.
    /// </summary>
    /// <param name="reader">The file.</param>
    /// <param name="page">The page.</param>
    /// <param name="visit">Receives a draw, or <see langword="null"/> for an inline image; returns whether to go on.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/> for one of its own.</param>
    /// <returns>
    /// <see langword="false"/> when the content of the page or of one of its forms cannot be decoded, or when walking it uses
    /// up the budget (twenty forms that each draw the next one ten times are 10^20 draws).
    /// </returns>
    public static bool Visit(PdfFileReader reader, PdfDictionary page, Func<PdfDraw?, bool> visit, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(visit);
        budget ??= PdfWorkBudget.ForContent(reader.Data.Length, reader.Cancellation);
        var forms = new HashSet<int>();
        var stopped = false;
        try
        {
            return reader.GetPageContent(page, budget) is { } content
                && Walk(content, reader.ResolveDictionary(reader.GetInherited(page, "Resources")), null, 0);
        }
        catch (NotSupportedException)
        {
            return false;
        }

        bool Walk(byte[] data, PdfDictionary? resources, PdfDraw? container, int depth)
        {
            foreach (var operation in PdfContentParser.Parse(data, budget))
            {
                if (operation.Operator == "BI")
                {
                    stopped = !visit(null);
                }
                else if (operation.Operator == "Do" && operation.Operands is [PdfName name]
                    && reader.ResolveDictionary(resources?["XObject"])?[name.Value] is PdfReference reference
                    && reader.GetObject(reference.Number) is PdfStream stream)
                {
                    budget.Spend(8);
                    var draw = new PdfDraw(container, operation.NameStart, operation.NameEnd, reference, stream);
                    stopped = !visit(draw);
                    if (!stopped && stream.Dictionary.GetName("Subtype") == "Form" && depth < MaxFormDepth && forms.Add(reference.Number))
                    {
                        var decoded = PdfFilters.Decode(stream, reader.Resolve, budget);
                        var walked = decoded is not null && Walk(decoded, reader.ResolveDictionary(stream.Dictionary["Resources"]) ?? resources, draw, depth + 1);
                        forms.Remove(reference.Number);
                        if (!walked)
                        {
                            return false;
                        }
                    }
                }

                if (stopped)
                {
                    return true;
                }
            }

            return true;
        }
    }

    /// <summary>
    /// Returns whether changing an XObject would change more than one placement: it is drawn more than once in the document
    /// (a form drawn twice draws its images twice), or something other than page content uses it (an annotation's
    /// appearance, a pattern, a Type 3 font, a soft mask). Content that cannot be read counts as another use.
    /// </summary>
    /// <param name="reader">The file.</param>
    /// <param name="number">The object number of the XObject.</param>
    /// <param name="budget">The budget of the operation, or <see langword="null"/> for one of its own.</param>
    /// <returns>Whether it is shared; also <see langword="true"/> when finding out would take too long.</returns>
    public static bool IsShared(PdfFileReader reader, int number, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(reader);
        budget ??= PdfWorkBudget.ForContent(reader.Data.Length, reader.Cancellation);
        try
        {
            return IsUsedAgain(reader, number, budget);
        }
        catch (NotSupportedException)
        {
            return true; // A copy is changed then, which is right for an image that is not shared, too.
        }
    }

    private static bool IsUsedAgain(PdfFileReader reader, int number, PdfWorkBudget budget)
    {
        var reachByResources = new Dictionary<PdfDictionary, Reach>(ReferenceEqualityComparer.Instance);
        var draws = 0;
        foreach (var page in reader.GetPages())
        {
            budget.Spend();
            if (AnnotationsUse(reader, page, number, budget))
            {
                return true;
            }

            if (reader.ResolveDictionary(reader.GetInherited(page, "Resources")) is not { } resources)
            {
                continue;
            }

            if (!reachByResources.TryGetValue(resources, out var reach))
            {
                reach = GetReach(reader, resources, number, budget);
                reachByResources[resources] = reach;
            }

            if (reach == Reach.Indirect)
            {
                return true;
            }

            if (reach == Reach.Drawable)
            {
                var readable = Visit(reader, page, draw => (draws += draw?.Target.Number == number ? 1 : 0) < 2, budget);
                if (!readable || draws > 1)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool AnnotationsUse(PdfFileReader reader, PdfDictionary page, int number, PdfWorkBudget budget)
    {
        if (reader.Resolve(page["Annots"]) is not PdfArray annotations)
        {
            return false;
        }

        foreach (var item in annotations.Items)
        {
            budget.Spend();
            if (reader.ResolveDictionary(reader.ResolveDictionary(item)?["AP"]) is not { } appearances)
            {
                continue;
            }

            foreach (var (_, appearance) in appearances.Entries)
            {
                // An appearance is a form, or a dictionary with one form per state.
                IEnumerable<PdfObject> forms = reader.Resolve(appearance) is PdfDictionary states ? states.Entries.Select(e => e.Value) : [appearance];
                if (forms.Any(f => FormUses(reader, f, number, budget)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Returns whether a form is the XObject, or its resources lead to it.</summary>
    private static bool FormUses(PdfFileReader reader, PdfObject form, int number, PdfWorkBudget budget)
        => (form is PdfReference reference && reference.Number == number)
           || (reader.Resolve(form) is PdfStream stream
               && reader.ResolveDictionary(stream.Dictionary["Resources"]) is { } resources
               && GetReach(reader, resources, number, budget) != Reach.None);

    /// <summary>Follows every resource a dictionary leads to and returns the strongest way it reaches the XObject.</summary>
    private static Reach GetReach(PdfFileReader reader, PdfDictionary resources, int number, PdfWorkBudget budget)
    {
        // The same dictionary can be reached both ways (a pattern that shares the resources of its page), so each way
        // is followed once.
        var visited = new Dictionary<PdfDictionary, Reach>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<(PdfDictionary Resources, Reach Way)>();
        var result = Reach.None;
        Enter(resources, Reach.Drawable);
        while (result != Reach.Indirect && pending.TryPop(out var next))
        {
            var (current, way) = next;
            foreach (var value in Values(current, "Pattern").Concat(Values(current, "Font")))
            {
                // Tiling patterns and Type 3 fonts have resources of their own; neither is drawn with Do.
                Enter(Unwrap(value)?["Resources"], Reach.Indirect);
            }

            foreach (var value in Values(current, "ExtGState"))
            {
                Use(reader.ResolveDictionary(Unwrap(value)?["SMask"])?["G"], Reach.Indirect);
            }

            foreach (var value in Values(current, "XObject"))
            {
                Use(value, way);
                Use(Unwrap(value)?["SMask"], Reach.Indirect);
                Use(Unwrap(value)?["Mask"], Reach.Indirect);
            }
        }

        return result;

        void Use(PdfObject? xobject, Reach way)
        {
            if (xobject is PdfReference reference && reference.Number == number && way > result)
            {
                result = way;
            }

            if (reader.Resolve(xobject) is PdfStream stream && stream.Dictionary.GetName("Subtype") == "Form")
            {
                Enter(stream.Dictionary["Resources"], way);
            }
        }

        void Enter(PdfObject? value, Reach way)
        {
            if (reader.ResolveDictionary(value) is { } dictionary && (!visited.TryGetValue(dictionary, out var known) || way > known))
            {
                visited[dictionary] = way;
                pending.Push((dictionary, way));
            }
        }

        PdfDictionary? Unwrap(PdfObject value) => reader.Resolve(value) switch
        {
            PdfStream s => s.Dictionary,
            PdfDictionary d => d,
            _ => null,
        };

        IEnumerable<PdfObject> Values(PdfDictionary dictionary, string category)
        {
            var entries = reader.ResolveDictionary(dictionary[category])?.Entries ?? [];
            budget.Spend(1 + entries.Count);
            return entries.Select(e => e.Value);
        }
    }
}
