namespace PreviewClone.Pdf.Syntax;

/// <summary>One content-stream operation: an operator with its operands (ISO 32000-1 §7.8.2).</summary>
/// <param name="Operator">The operator, e.g. <c>TJ</c>.</param>
/// <param name="Operands">The operands in order.</param>
internal sealed record PdfContentOperation(string Operator, IReadOnlyList<PdfObject> Operands)
{
    /// <summary>Gets the offset of the last operand when it is a name (its solidus), otherwise -1.</summary>
    public int NameStart { get; init; } = -1;

    /// <summary>Gets the offset behind the last operand when it is a name, otherwise -1.</summary>
    public int NameEnd { get; init; } = -1;
}

/// <summary>Splits a decoded content stream into operations; inline image data (<c>BI … ID … EI</c>) is skipped.</summary>
internal static class PdfContentParser
{
    /// <summary>Beyond this many operands without an operator the oldest are dropped (operators take 6 at most; readers keep fewer).</summary>
    private const int MaxOperands = 4096;

    /// <summary>Parses a content stream.</summary>
    /// <param name="content">The decoded content.</param>
    /// <param name="budget">The budget of the walk, or <see langword="null"/>.</param>
    /// <returns>The operations in order.</returns>
    public static IEnumerable<PdfContentOperation> Parse(byte[] content, PdfWorkBudget? budget = null)
    {
        ArgumentNullException.ThrowIfNull(content);
        var lexer = new PdfLexer(content, budget: budget);
        var operands = new List<PdfObject>();
        var (nameStart, nameEnd) = (-1, -1);
        while (true)
        {
            var before = lexer.Position;
            var value = lexer.ReadObject();
            if (value is null)
            {
                if (lexer.Position >= lexer.End)
                {
                    yield break;
                }

                continue; // Stray closing token.
            }

            if (value is not PdfKeyword keyword)
            {
                if (operands.Count == MaxOperands)
                {
                    operands.RemoveRange(0, MaxOperands / 2);
                }

                operands.Add(value);

                // White space and comments may come before the name; a name itself holds no raw solidus.
                (nameStart, nameEnd) = value is PdfName
                    ? (before + content.AsSpan(before, lexer.Position - before).LastIndexOf((byte)'/'), lexer.Position)
                    : (-1, -1);
                continue;
            }

            if (keyword.Text == "BI")
            {
                SkipInlineImage(lexer);
                operands.Clear();
                (nameStart, nameEnd) = (-1, -1);
                yield return new PdfContentOperation("BI", []);
                continue;
            }

            yield return new PdfContentOperation(keyword.Text, operands.ToArray()) { NameStart = nameStart, NameEnd = nameEnd };
            operands.Clear();
            (nameStart, nameEnd) = (-1, -1);
        }
    }

    private static void SkipInlineImage(PdfLexer lexer)
    {
        // Skip the key/value pairs up to ID, then the binary data up to a white-space-delimited EI.
        while (lexer.Next() != PdfTokenKind.End)
        {
            if (lexer.Kind == PdfTokenKind.Keyword && lexer.Text == "ID")
            {
                break;
            }
        }

        var data = lexer.Data;
        var p = lexer.Position + 1;
        while (p + 1 < lexer.End)
        {
            if (data[p] == 'E' && data[p + 1] == 'I' && PdfLexer.IsWhite(data[p - 1]) && (p + 2 >= lexer.End || PdfLexer.IsWhite(data[p + 2]) || PdfLexer.IsDelimiter(data[p + 2])))
            {
                lexer.Position = p + 2;
                return;
            }

            p++;
        }

        lexer.Position = lexer.End;
    }
}
