using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

/// <remarks>
/// <para><b>Annotation exchange.</b> PDFium can only <em>create</em> circle, file attachment, free text, highlight, ink,
/// link, popup, square, squiggly, stamp, strikeout, text and underline annotations, and it cannot write array values such
/// as <c>/L</c> or <c>/Vertices</c>. Lines, arrows and polygons are therefore written as standards-conforming
/// <c>/Ink</c> annotations (arrows carry their head as two extra strokes) and staged redaction marks as <c>/Square</c>
/// annotations; a private <c>/PreviewCloneKind</c> string records the original kind so they read back unchanged. Every
/// viewer renders them correctly.</para>
/// <para>PDFium refuses to read or write <c>/C</c> once an annotation has an appearance stream (it generates one the first
/// time a page is rendered with annotations), so the colours are mirrored in private <c>/PreviewCloneStroke</c> and
/// <c>/PreviewCloneFill</c> strings (<c>#RRGGBBAA</c>). Our <see cref="Guid"/> is stored in the standard <c>/NM</c>.</para>
/// <para>Only the subtypes this engine reads are replaced by <see cref="ReplaceMarkupAnnotations"/>; links, widgets,
/// popups of untouched annotations and every other subtype (squiggly, polyline, caret, file attachment, native redact,
/// …) are preserved as they are.</para>
/// </remarks>
internal sealed unsafe partial class NativeDocument
{
    private const string KindKey = "PreviewCloneKind";
    private const string StrokeKey = "PreviewCloneStroke";
    private const string FillKey = "PreviewCloneFill";
    private const string IdKey = "PreviewCloneId";
    private const string DefaultFreeTextFont = "Helv";
    private const double DefaultFreeTextFontSize = 12;
    private const double NoteIconSize = 20;
    private const string SignatureIdKey = "PreviewCloneSignatureId";
    private const string VectorFillKey = "PreviewCloneVectorFill";
    private const string ApRectKey = "PreviewCloneApRect";
    private const string FontSizeKey = "PreviewCloneFontSize";
    private const string CombCellsKey = "PreviewCloneCombCells";
    private const string BorderKey = "PreviewCloneBorder";
    private const string NoBorder = "none";
    private const string StrokeWidthKey = "PreviewCloneStrokeWidth";
    private const string BorderColorKey = "PreviewCloneBorderColor";
    private const string TextLayoutKey = "PreviewCloneTextLayout";
    private const string BorderDashKey = "PreviewCloneBorderDash";

    /// <summary>Reads the markup annotations of a page (links, widgets and unsupported subtypes excluded).</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The records.</returns>
    public IReadOnlyList<AnnotationRecord> ReadAnnotations(int index)
    {
        var page = GetPage(index);
        PrepareForReading(index);
        var records = new List<AnnotationRecord>();
        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (var i = 0; i < count; i++)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == 0)
            {
                continue;
            }

            try
            {
                if (ReadAnnotation(annot, index, i) is { } record)
                {
                    records.Add(record);
                }
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }

        return records;
    }

    /// <summary>
    /// Makes the markup annotations of a page match <paramref name="records"/> with the fewest native changes: an
    /// existing annotation whose identifier and content match its record is left untouched (its appearance stream,
    /// rich text, reply links and every key this engine does not model survive byte for byte); annotations without a
    /// record are removed with their popups; changed and new records are written. See the type remarks for what is
    /// never touched.
    /// </summary>
    /// <param name="index">The page index.</param>
    /// <param name="records">The annotations the page must carry (coordinates in PDF user space).</param>
    /// <returns>
    /// The generated FreeText appearances whose resources (a font, opacities) still have to be added by a file-structure edit
    /// (PDFium's <c>FPDFAnnot_SetAP</c> cannot write <c>/Resources</c>); empty when none were written, or only opaque outlines.
    /// </returns>
    public IReadOnlyList<PendingAppearanceResources> ReplaceMarkupAnnotations(int index, IReadOnlyList<AnnotationRecord> records)
    {
        ArgumentNullException.ThrowIfNull(records);
        var wanted = new Dictionary<Guid, AnnotationRecord>();
        foreach (var record in records)
        {
            ArgumentNullException.ThrowIfNull(record, nameof(records));
            Validate(record);
            wanted[record.Id] = record;
        }

        var page = GetPage(index);
        var pending = new List<PendingAppearanceResources>();
        try
        {
            PrepareForReading(index);
            var kept = RemoveChangedMarkupAnnotations(page, index, wanted);
            foreach (var record in records)
            {
                if (kept.Add(record.Id) && WriteAnnotation(page, record) is { } resources)
                {
                    pending.Add(resources);
                }
            }
        }
        finally
        {
            InvalidatePages();
        }

        return pending;
    }

    /// <summary>Returns whether a native subtype is one this engine reads (and therefore replaces).</summary>
    /// <param name="subtype">The <c>FPDF_ANNOT_*</c> subtype.</param>
    /// <returns>Whether it is managed.</returns>
    internal static bool IsManagedSubtype(int subtype) => subtype is PdfiumConstants.AnnotText or PdfiumConstants.AnnotFreeText
        or PdfiumConstants.AnnotLine or PdfiumConstants.AnnotSquare or PdfiumConstants.AnnotCircle or PdfiumConstants.AnnotPolygon
        or PdfiumConstants.AnnotHighlight or PdfiumConstants.AnnotUnderline or PdfiumConstants.AnnotStrikeOut
        or PdfiumConstants.AnnotStamp or PdfiumConstants.AnnotInk;

    private static void Validate(AnnotationRecord record)
    {
        if (!double.IsFinite(record.StrokeWidth) || record.StrokeWidth < 0)
        {
            throw new ArgumentException($"Annotation {record.Id} has an invalid stroke width.", nameof(record));
        }

        var needsPoints = record.Kind is AnnotationKind.Ink or AnnotationKind.Line or AnnotationKind.Arrow or AnnotationKind.Polygon;
        if (needsPoints && GetPoints(record).Count == 0)
        {
            throw new ArgumentException($"The {record.Kind} annotation {record.Id} has no points.", nameof(record));
        }

        if (!needsPoints && !record.IsTextMarkup && record.Kind != AnnotationKind.Note && record.Bounds.Normalize().IsEmpty
            && !(record.Kind == AnnotationKind.Stamp && record.VectorAppearance is not null))
        {
            throw new ArgumentException($"The {record.Kind} annotation {record.Id} has empty bounds.", nameof(record));
        }
    }

    private static List<IReadOnlyList<PointD>> GetPoints(AnnotationRecord record)
    {
        var strokes = new List<IReadOnlyList<PointD>>();
        if (record.Kind == AnnotationKind.Ink)
        {
            foreach (var path in record.InkPaths ?? [])
            {
                if (path is { Count: > 0 })
                {
                    strokes.Add(path);
                }
            }
        }
        else if (record.Vertices is { Count: > 0 } vertices)
        {
            strokes.Add(vertices);
        }

        return strokes;
    }

    /// <summary>Removes the managed annotations that have no matching record; returns the identifiers of those kept.</summary>
    private HashSet<Guid> RemoveChangedMarkupAnnotations(nint page, int pageIndex, IReadOnlyDictionary<Guid, AnnotationRecord> wanted)
    {
        // Popups belong to the markup annotation that references them through /Popup: remove both, then the indices in
        // descending order so earlier removals never shift the ones still pending.
        var kept = new HashSet<Guid>();
        var doomed = new SortedSet<int>();
        var count = PdfiumNative.FPDFPage_GetAnnotCount(page);
        for (var i = 0; i < count; i++)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(page, i);
            if (annot == 0)
            {
                continue;
            }

            try
            {
                if (!IsManagedSubtype(PdfiumNative.FPDFAnnot_GetSubtype(annot)))
                {
                    continue;
                }

                if (ReadAnnotation(annot, pageIndex, i) is { } existing
                    && !kept.Contains(existing.Id)
                    && wanted.TryGetValue(existing.Id, out var record)
                    && AnnotationRecordMatcher.SameContent(existing, record))
                {
                    kept.Add(existing.Id);
                    continue;
                }

                doomed.Add(i);
                nint popup;
                fixed (byte* key = "Popup"u8)
                {
                    popup = PdfiumNative.FPDFAnnot_GetLinkedAnnot(annot, key);
                }

                if (popup != 0)
                {
                    var popupIndex = PdfiumNative.FPDFPage_GetAnnotIndex(page, popup);
                    PdfiumNative.FPDFPage_CloseAnnot(popup);
                    if (popupIndex >= 0)
                    {
                        doomed.Add(popupIndex);
                    }
                }
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }

        // By index as well, so before the list changes.
        ReleaseGeneratedAppearances(page);
        foreach (var index in doomed.Reverse())
        {
            PdfiumNative.FPDFPage_RemoveAnnot(page, index);
        }

        return kept;
    }

    /// <summary>
    /// Returns whether a FreeText record gets an appearance generated by this engine: a text box that says how its text is set
    /// (every one of the overlay), M3 form text, a text box whose border has its own colour (<c>/DA</c> has room for one colour
    /// only, so other viewers could not draw both), and a text box with characters outside WinAnsi, which viewers that draw
    /// the box from <c>/DA</c> with Helvetica leave out.
    /// </summary>
    private static bool UsesGeneratedFreeTextAppearance(AnnotationRecord record)
        => IsLaidOutTextBox(record) || IsFormText(record)
           || (record.Kind == AnnotationKind.FreeText && (GetOwnBorderColor(record) is not null || !AppearanceStreams.IsWinAnsi(record.Contents)));

    /// <summary>Returns whether a record is a text box that says how its text is set.</summary>
    private static bool IsLaidOutTextBox(AnnotationRecord record)
        => record is { Kind: AnnotationKind.FreeText, TextLayout: not null, HasBorder: true, CombCells: 0 } && record.PrivateMarker != AnnotationPrivateMarkers.FormText;

    /// <summary>Returns whether a FreeText record is a form value: one line in a field, not a box of wrapped text.</summary>
    private static bool IsFormText(AnnotationRecord record)
        => record.Kind == AnnotationKind.FreeText && !IsLaidOutTextBox(record) && GetOwnBorderColor(record) is null
           && (record.PrivateMarker == AnnotationPrivateMarkers.FormText || !record.HasBorder || record.CombCells > 0 || record.FontSize is not null);

    /// <summary>Returns the border colour of a text box when it draws a border in another colour than its text.</summary>
    private static ColorRgba? GetOwnBorderColor(AnnotationRecord record)
        => record is { Kind: AnnotationKind.FreeText, HasBorder: true, StrokeWidth: > 0, BorderColor: { A: > 0 } border } && !IsTextColor(border, record.Stroke, IsLaidOutTextBox(record)) ? border : null;

    /// <summary>Returns whether a border has the colour of the text; the opacity only counts in a box that says how it is set.</summary>
    private static bool IsTextColor(ColorRgba border, ColorRgba text, bool isLaidOut) => (border.R, border.G, border.B) == (text.R, text.G, text.B) && (!isLaidOut || border.A == text.A);

    private static PendingAppearanceResources? WriteAnnotation(nint page, AnnotationRecord record)
    {
        var textLayout = IsLaidOutTextBox(record) ? record.TextLayout : null;
        var (subtype, privateKind) = record.Kind switch
        {
            AnnotationKind.Highlight => (PdfiumConstants.AnnotHighlight, null),
            AnnotationKind.Underline => (PdfiumConstants.AnnotUnderline, null),
            AnnotationKind.StrikeOut => (PdfiumConstants.AnnotStrikeOut, null),
            AnnotationKind.Ink => (PdfiumConstants.AnnotInk, null),
            AnnotationKind.Line => (PdfiumConstants.AnnotInk, "Line"),
            AnnotationKind.Arrow => (PdfiumConstants.AnnotInk, "Arrow"),
            AnnotationKind.Polygon => (PdfiumConstants.AnnotInk, "Polygon"),
            AnnotationKind.Square => (PdfiumConstants.AnnotSquare, null),
            AnnotationKind.Circle => (PdfiumConstants.AnnotCircle, null),
            AnnotationKind.FreeText => (PdfiumConstants.AnnotFreeText, null),
            AnnotationKind.Note => (PdfiumConstants.AnnotText, null),
            AnnotationKind.Stamp => (PdfiumConstants.AnnotStamp, null),
            AnnotationKind.Redact => (PdfiumConstants.AnnotSquare, "Redact"),
            _ => throw new NotSupportedException($"Annotation kind {record.Kind} is not supported."),
        };

        var annot = PdfiumNative.FPDFPage_CreateAnnot(page, subtype);
        if (annot == 0)
        {
            throw new InvalidOperationException($"PDFium could not create a {record.Kind} annotation.");
        }

        try
        {
            SetString(annot, "NM", record.Id.ToString("D"));
            if (privateKind is not null)
            {
                SetString(annot, KindKey, privateKind);
            }

            if (!string.IsNullOrEmpty(record.PrivateMarker))
            {
                SetString(annot, AnnotationPrivateMarkers.Key, record.PrivateMarker);
            }

            // The vault id of a signature is not written: it would link every document signed with the same signature.
            // Files from earlier builds may still carry /PreviewCloneSignatureId; it is read but never written again.

            if (record.Kind is AnnotationKind.Note)
            {
                // A note is an icon anchored at the top-left of its bounds.
                var anchor = record.Bounds.Normalize();
                SetRect(annot, new RectD(anchor.X, anchor.Bottom - NoteIconSize, NoteIconSize, NoteIconSize));
            }

            var stroke = record.Stroke;
            if (record.IsTextMarkup)
            {
                var quads = record.QuadRects is { Count: > 0 } q ? q : [record.Bounds];
                foreach (var quad in quads)
                {
                    // Quad order (de facto, as written by Acrobat): upper-left, upper-right, lower-left, lower-right.
                    // RectD is y-up here, so Bottom is the larger y (the visual top edge).
                    var r = quad.Normalize();
                    var points = new FsQuadPointsF
                    {
                        X1 = (float)r.Left, Y1 = (float)r.Bottom, X2 = (float)r.Right, Y2 = (float)r.Bottom,
                        X3 = (float)r.Left, Y3 = (float)r.Top, X4 = (float)r.Right, Y4 = (float)r.Top,
                    };
                    PdfiumNative.FPDFAnnot_AppendAttachmentPoints(annot, &points);
                }

                SetRect(annot, Union(quads));
            }
            else if (subtype == PdfiumConstants.AnnotInk)
            {
                var strokes = GetPoints(record);
                if (record.Kind == AnnotationKind.Polygon && strokes[0].Count > 1)
                {
                    strokes[0] = [.. strokes[0], strokes[0][0]];
                }
                else if (record.Kind == AnnotationKind.Arrow && strokes[0].Count >= 2)
                {
                    strokes.AddRange(ArrowHead(strokes[0][^2], strokes[0][^1], Math.Max(1, record.StrokeWidth)));
                }

                var all = new List<PointD>();
                foreach (var points in strokes)
                {
                    var native = new FsPointF[points.Count];
                    for (var p = 0; p < points.Count; p++)
                    {
                        native[p] = new FsPointF((float)points[p].X, (float)points[p].Y);
                        all.Add(points[p]);
                    }

                    fixed (FsPointF* n = native)
                    {
                        if (PdfiumNative.FPDFAnnot_AddInkStroke(annot, n, (nuint)native.Length) < 0)
                        {
                            throw new InvalidOperationException("PDFium could not add an ink stroke.");
                        }
                    }
                }

                var pad = Math.Max(1, record.StrokeWidth);
                SetRect(annot, RectD.BoundingBox(all).Inflate(pad));
            }
            else if (record.Kind == AnnotationKind.Stamp && record.VectorAppearance is { } vector)
            {
                SetRect(annot, AppearanceStreams.StampRect(record.Bounds, vector));
            }
            else if (record.Kind is not AnnotationKind.Note)
            {
                SetRect(annot, textLayout is null ? record.Bounds.Normalize() : TextBoxAppearance.AnnotationRect(record.Bounds, record.StrokeWidth));
            }

            var generatedFreeText = UsesGeneratedFreeTextAppearance(record);
            var borderColor = GetOwnBorderColor(record);
            var isFormText = IsFormText(record);
            FreeTextAppearance? textAppearance = null;
            if (textLayout is not null)
            {
                textAppearance = TextBoxAppearance.Build(record.Bounds, record.Contents, textLayout, stroke, record.Fill, record.StrokeWidth, borderColor ?? stroke, record.BorderDash);
            }
            else if (generatedFreeText)
            {
                FsRectF placed;
                PdfiumNative.FPDFAnnot_GetRect(annot, &placed);
                textAppearance = AppearanceStreams.FreeText(
                    RectD.FromLTRB(placed.Left, placed.Bottom, placed.Right, placed.Top),
                    record.Contents,
                    isFormText ? record.FontSize : record.FontSize ?? DefaultFreeTextFontSize,
                    record.CombCells,
                    stroke,
                    record.Fill,
                    record.HasBorder ? record.StrokeWidth : 0,
                    borderColor,
                    wrap: !isFormText);
            }

            if (record.Kind == AnnotationKind.FreeText)
            {
                // /DA is required for free text; the text colour is the stroke colour. It names the font of the appearance,
                // if that has one.
                var fontSize = textLayout?.FontSize ?? (record.FontSize is { } size && size > 0 ? size : DefaultFreeTextFontSize);
                SetString(annot, "DA", string.Create(
                    CultureInfo.InvariantCulture,
                    $"/{(isFormText && textAppearance?.FontResourceName is { } font ? font : DefaultFreeTextFont)} {fontSize:0.##} Tf {stroke.R / 255.0:0.###} {stroke.G / 255.0:0.###} {stroke.B / 255.0:0.###} rg"));
                if (record.Fill is { } background)
                {
                    PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumConstants.AnnotColorStroke, background.R, background.G, background.B, background.A);
                }

                if (record.FontSize is { } explicitSize)
                {
                    SetString(annot, FontSizeKey, explicitSize.ToString("R", CultureInfo.InvariantCulture));
                }

                if (record.CombCells > 0)
                {
                    SetString(annot, CombCellsKey, record.CombCells.ToString(CultureInfo.InvariantCulture));
                }

                if (borderColor is { } border)
                {
                    SetString(annot, BorderColorKey, border.ToHex());
                }

                if (textLayout is not null)
                {
                    // For editors that set the text anew: /DA names one of the standard fonts, the style string the real one.
                    SetString(annot, "DS", FormatStyle(textLayout, stroke));
                    SetString(annot, TextLayoutKey, FormatTextLayout(textLayout));
                    if (record is { BorderDash.Count: > 0, StrokeWidth: > 0 })
                    {
                        SetString(annot, BorderDashKey, string.Join(' ', record.BorderDash.Select(d => d.ToString("R", CultureInfo.InvariantCulture))));
                    }
                }

                if (!record.HasBorder)
                {
                    // /Border [0 0 0] makes viewers draw no frame; the record's width survives in a private key.
                    SetString(annot, BorderKey, NoBorder);
                    SetString(annot, StrokeWidthKey, record.StrokeWidth.ToString("R", CultureInfo.InvariantCulture));
                }
            }
            else if (record.Kind == AnnotationKind.Stamp && record.VectorAppearance is { } vectorColor)
            {
                // /CA carries the fill opacity; FPDFAnnot_SetAP turns /CA < 1 into an ExtGState of the appearance.
                var c = vectorColor.Fill;
                PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumConstants.AnnotColorStroke, c.R, c.G, c.B, c.A);
                SetString(annot, VectorFillKey, c.ToHex());
            }
            else
            {
                PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumConstants.AnnotColorStroke, stroke.R, stroke.G, stroke.B, stroke.A);
                // A staged redaction (Milestone 1: nothing is removed yet) is written as an outline only, so no viewer
                // shows an opaque box that looks like content was removed; its fill survives in the private key.
                if (record.Fill is { } fill && subtype is PdfiumConstants.AnnotSquare or PdfiumConstants.AnnotCircle && record.Kind != AnnotationKind.Redact)
                {
                    PdfiumNative.FPDFAnnot_SetColor(annot, PdfiumConstants.AnnotColorInterior, fill.R, fill.G, fill.B, fill.A);
                }
            }

            SetString(annot, StrokeKey, stroke.ToHex());
            if (record.Fill is { } f)
            {
                SetString(annot, FillKey, f.ToHex());
            }

            if (!record.IsTextMarkup && record.Kind is not AnnotationKind.Note)
            {
                PdfiumNative.FPDFAnnot_SetBorder(annot, 0, 0, record.HasBorder ? (float)record.StrokeWidth : 0f);
            }

            if (!string.IsNullOrEmpty(record.Contents))
            {
                SetString(annot, "Contents", record.Contents);
            }
            else if (record.Kind == AnnotationKind.Redact)
            {
                SetString(annot, "Subj", "Staged redaction (not applied; the content underneath is still in the file)");
            }

            if (!string.IsNullOrEmpty(record.Author))
            {
                SetString(annot, "T", record.Author);
            }

            SetString(annot, "M", PdfDate.Format(record.Modified ?? DateTimeOffset.Now));
            PdfiumNative.FPDFAnnot_SetFlags(annot, PdfiumConstants.AnnotFlagPrint);

            // Appearance streams last: PDFium stops reading and writing /C once an annotation has one.
            if (record.Kind == AnnotationKind.Stamp && record.VectorAppearance is { } paths)
            {
                FsRectF placed;
                PdfiumNative.FPDFAnnot_GetRect(annot, &placed);
                SetString(annot, ApRectKey, FormatRect(RectD.FromLTRB(placed.Left, placed.Bottom, placed.Right, placed.Top)));
                SetAppearance(annot, AppearanceStreams.VectorFill(paths));
                return null;
            }

            if (textAppearance is null)
            {
                // Another kind of annotation, or a text no font here can show: a viewer that has one draws it from /Contents.
                return null;
            }

            SetAppearance(annot, textAppearance.Content);
            return textAppearance is { FontResourceName: null, Alphas.Count: 0 }
                ? null
                : new PendingAppearanceResources(
                    PdfiumNative.FPDFPage_GetAnnotIndex(page, annot),
                    textAppearance.FontResourceName is null ? null : textAppearance.Differences,
                    textAppearance.Alphas);
        }
        finally
        {
            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }
    }

    private static void SetAppearance(nint annot, string content)
    {
        fixed (char* value = content)
        {
            if (PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumConstants.AnnotAppearanceNormal, value) == 0)
            {
                throw new InvalidOperationException("PDFium could not write the annotation appearance stream.");
            }
        }
    }

    /// <summary>Writes a text layout as <c>size rotation alignment padding family</c>.</summary>
    /// <param name="layout">The layout.</param>
    /// <returns>The text; <see cref="ParseTextLayout"/> reads it.</returns>
    internal static string FormatTextLayout(AnnotationTextLayout layout)
        => string.Create(CultureInfo.InvariantCulture, $"{layout.FontSize:R} {layout.RotationDegrees} {layout.Alignment} {layout.Padding:R} {layout.FontFamily}");

    /// <summary>Reads what <see cref="FormatTextLayout"/> writes.</summary>
    /// <param name="text">The text, or <see langword="null"/>.</param>
    /// <returns>The layout, or <see langword="null"/> when the text is none.</returns>
    internal static AnnotationTextLayout? ParseTextLayout(string? text)
    {
        // The family comes last because its name can have spaces. The file can say anything.
        const int MaxFamilyLength = 256;
        const double MaxLength = 100_000;
        var parts = text?.Split(' ', 5);
        return parts is { Length: 5 }
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var size) && size is > 0 and <= MaxLength
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rotation) && rotation is 0 or 90 or 180 or 270
            && Enum.TryParse<AnnotationTextAlignment>(parts[2], out var alignment) && Enum.IsDefined(alignment)
            && double.TryParse(parts[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var padding) && padding is >= 0 and <= MaxLength
            && !string.IsNullOrWhiteSpace(parts[4]) && parts[4].Length <= MaxFamilyLength && !parts[4].Any(char.IsControl)
                ? new AnnotationTextLayout(parts[4], size, rotation, alignment, padding)
                : null;
    }

    private static double[]? ParseDash(string? text)
    {
        const int MaxDashes = 16;
        var parts = text?.Split(' ', MaxDashes + 1, StringSplitOptions.RemoveEmptyEntries) ?? [];
        var dash = new double[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out dash[i]) || dash[i] is not (>= 0 and <= 1000))
            {
                return null;
            }
        }

        return dash.Length is > 0 and <= MaxDashes ? dash : null;
    }

    /// <summary>Returns the default style string (<c>/DS</c>) of a text box: the CSS attributes PDF allows there.</summary>
    private static string FormatStyle(AnnotationTextLayout layout, ColorRgba color)
    {
        var family = layout.FontFamily.Replace("'", string.Empty, StringComparison.Ordinal).Replace("\"", string.Empty, StringComparison.Ordinal).Replace(";", string.Empty, StringComparison.Ordinal);
        var alignment = layout.Alignment switch
        {
            AnnotationTextAlignment.Center => "center",
            AnnotationTextAlignment.Right => "right",
            _ => "left",
        };
        return string.Create(
            CultureInfo.InvariantCulture,
            $"font-family:'{family}'; font-size:{layout.FontSize:0.##}pt; text-align:{alignment}; color:#{color.R:X2}{color.G:X2}{color.B:X2}");
    }

    private static string FormatRect(RectD rect)
        => string.Create(CultureInfo.InvariantCulture, $"{rect.Left:R} {rect.Top:R} {rect.Right:R} {rect.Bottom:R}");

    private static RectD? ParseRect(string? text)
    {
        var parts = text?.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts is not { Length: 4 })
        {
            return null;
        }

        var values = new double[4];
        for (var i = 0; i < 4; i++)
        {
            if (!double.TryParse(parts[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) || !double.IsFinite(values[i]))
            {
                return null;
            }
        }

        return RectD.FromLTRB(values[0], values[1], values[2], values[3]);
    }

    private static List<IReadOnlyList<PointD>> ArrowHead(PointD from, PointD tip, double strokeWidth)
    {
        var dx = tip.X - from.X;
        var dy = tip.Y - from.Y;
        var length = Math.Sqrt((dx * dx) + (dy * dy));
        if (length < 1e-6)
        {
            return [];
        }

        var headLength = Math.Max(8, strokeWidth * 4);
        var angle = Math.Atan2(dy, dx);
        const double spread = Math.PI / 7;
        PointD Wing(double side) => new(tip.X - (headLength * Math.Cos(angle + side)), tip.Y - (headLength * Math.Sin(angle + side)));
        return [new[] { Wing(spread), tip }, new[] { Wing(-spread), tip }];
    }

    private static RectD Union(IReadOnlyList<RectD> rects)
    {
        var union = rects[0].Normalize();
        for (var i = 1; i < rects.Count; i++)
        {
            union = union.Union(rects[i].Normalize());
        }

        return union;
    }

    private static void SetRect(nint annot, RectD rect)
    {
        var native = new FsRectF((float)rect.Left, (float)rect.Bottom, (float)rect.Right, (float)rect.Top);
        if (PdfiumNative.FPDFAnnot_SetRect(annot, &native) == 0)
        {
            throw new InvalidOperationException("PDFium could not set the annotation rectangle.");
        }
    }

    private static void SetString(nint annot, string key, string value)
    {
        var keyBytes = NativeText.Utf8Z(key);
        fixed (byte* k = keyBytes)
        fixed (char* v = value)
        {
            PdfiumNative.FPDFAnnot_SetStringValue(annot, k, v);
        }
    }

    private static string? GetString(nint annot, string key)
    {
        var keyBytes = NativeText.Utf8Z(key);
        fixed (byte* k = keyBytes)
        {
            var keyPointer = k;
            if (PdfiumNative.FPDFAnnot_HasKey(annot, keyPointer) == 0)
            {
                return null;
            }

            var value = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetStringValue(annot, keyPointer, (char*)buffer, length));
            return value.Length == 0 ? null : value;
        }
    }

    private static ColorRgba? GetColor(nint annot, int type)
    {
        uint r, g, b, a;
        return PdfiumNative.FPDFAnnot_GetColor(annot, type, &r, &g, &b, &a) != 0
            ? new ColorRgba((byte)r, (byte)g, (byte)b, (byte)a)
            : null;
    }

    /// <summary>
    /// Returns the identity of an annotation: its <c>/NM</c> when that is a GUID, otherwise a private
    /// <c>/PreviewCloneId</c>, which is derived deterministically and stored on first read so the identity survives
    /// later index shifts (other annotations removed, pages moved) for the lifetime of the document.
    /// </summary>
    private static Guid ResolveId(nint annot, int pageIndex, int annotIndex, int subtype, RectD bounds)
    {
        var name = GetString(annot, "NM");
        if (Guid.TryParse(name, out var id) || Guid.TryParse(GetString(annot, IdKey), out id))
        {
            return id;
        }

        id = StableId(name, pageIndex, annotIndex, subtype, bounds);
        SetString(annot, IdKey, id.ToString("D"));
        return id;
    }

    private static Guid StableId(string? name, int pageIndex, int annotIndex, int subtype, RectD bounds)
    {
        if (Guid.TryParse(name, out var id))
        {
            return id;
        }

        // Deterministic so repeated reads of the same unchanged annotation agree.
        var key = string.Create(CultureInfo.InvariantCulture, $"{name}|{pageIndex}|{annotIndex}|{subtype}|{bounds.X:R}|{bounds.Y:R}|{bounds.Width:R}|{bounds.Height:R}");
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(key), hash);
        return new Guid(hash[..16]);
    }

    private AnnotationRecord? ReadAnnotation(nint annot, int pageIndex, int annotIndex)
    {
        var subtype = PdfiumNative.FPDFAnnot_GetSubtype(annot);
        if (!IsManagedSubtype(subtype))
        {
            return null;
        }

        var privateKind = GetString(annot, KindKey);
        var kind = (subtype, privateKind) switch
        {
            (PdfiumConstants.AnnotHighlight, _) => AnnotationKind.Highlight,
            (PdfiumConstants.AnnotUnderline, _) => AnnotationKind.Underline,
            (PdfiumConstants.AnnotStrikeOut, _) => AnnotationKind.StrikeOut,
            (PdfiumConstants.AnnotInk, "Line") => AnnotationKind.Line,
            (PdfiumConstants.AnnotInk, "Arrow") => AnnotationKind.Arrow,
            (PdfiumConstants.AnnotInk, "Polygon") => AnnotationKind.Polygon,
            (PdfiumConstants.AnnotInk, _) => AnnotationKind.Ink,
            (PdfiumConstants.AnnotLine, _) => AnnotationKind.Line,
            (PdfiumConstants.AnnotPolygon, _) => AnnotationKind.Polygon,
            (PdfiumConstants.AnnotSquare, "Redact") => AnnotationKind.Redact,
            (PdfiumConstants.AnnotSquare, _) => AnnotationKind.Square,
            (PdfiumConstants.AnnotCircle, _) => AnnotationKind.Circle,
            (PdfiumConstants.AnnotFreeText, _) => AnnotationKind.FreeText,
            (PdfiumConstants.AnnotText, _) => AnnotationKind.Note,
            _ => AnnotationKind.Stamp,
        };

        FsRectF rect;
        var bounds = PdfiumNative.FPDFAnnot_GetRect(annot, &rect) != 0
            ? RectD.FromLTRB(rect.Left, rect.Bottom, rect.Right, rect.Top)
            : RectD.Empty;

        float hr, vr, width;
        var hasBorderArray = PdfiumNative.FPDFAnnot_GetBorder(annot, &hr, &vr, &width) != 0;
        var strokeWidth = hasBorderArray ? width : 1.0;

        // A foreign free-text annotation keeps its text colour in /DA and its background in /C (or, once it has an
        // appearance stream, in the appearance's background fill): the record's stroke is the text colour, its fill the
        // background, like this engine writes them.
        var ownStroke = ColorRgba.TryParse(GetString(annot, StrokeKey), out var storedStroke);
        var stroke = ownStroke
            ? storedStroke
            : kind == AnnotationKind.FreeText
                ? ReadFreeTextColor(annot)
                : GetColor(annot, PdfiumConstants.AnnotColorStroke)
                  ?? ReadAppearanceColor(annot, kind)
                  ?? kind switch
                  {
                      AnnotationKind.Highlight => ColorRgba.HighlightYellow,
                      AnnotationKind.Note => ColorRgba.Transparent, // the overlay's default note colour
                      _ => ColorRgba.Black,
                  };
        ColorRgba? fill = ColorRgba.TryParse(GetString(annot, FillKey), out var storedFill)
            ? storedFill
            : kind switch
            {
                AnnotationKind.Square or AnnotationKind.Circle => GetColor(annot, PdfiumConstants.AnnotColorInterior) ?? ReadAppearanceInteriorColor(annot),
                AnnotationKind.FreeText when !ownStroke => GetColor(annot, PdfiumConstants.AnnotColorStroke)
                    ?? ReadAppearanceInteriorColor(annot, skipFrame: HasPdfiumFreeTextAppearance(annot)),
                _ => null,
            };

        List<IReadOnlyList<PointD>>? inkPaths = null;
        List<PointD>? vertices = null;
        List<RectD>? quads = null;
        switch (subtype)
        {
            case PdfiumConstants.AnnotHighlight or PdfiumConstants.AnnotUnderline or PdfiumConstants.AnnotStrikeOut:
                quads = ReadQuads(annot);
                break;
            case PdfiumConstants.AnnotInk:
                inkPaths = ReadInk(annot);
                if (kind != AnnotationKind.Ink)
                {
                    vertices = inkPaths.Count > 0 ? [.. inkPaths[0]] : [];
                    if (kind == AnnotationKind.Polygon && vertices.Count > 2 && vertices[0].IsNear(vertices[^1], 1e-3))
                    {
                        vertices.RemoveAt(vertices.Count - 1);
                    }

                    inkPaths = null;
                }

                break;
            case PdfiumConstants.AnnotLine:
                FsPointF start, end;
                if (PdfiumNative.FPDFAnnot_GetLine(annot, &start, &end) != 0)
                {
                    vertices = [new PointD(start.X, start.Y), new PointD(end.X, end.Y)];
                }

                break;
            case PdfiumConstants.AnnotPolygon:
                vertices = ReadVertices(annot);
                break;
        }

        DateTimeOffset? modified = PdfDate.TryParse(GetString(annot, "M"), out var m) ? m : null;
        var marker = GetString(annot, AnnotationPrivateMarkers.Key);
        Guid? signatureId = Guid.TryParse(GetString(annot, SignatureIdKey), out var sid) ? sid : null;
        AnnotationVectorAppearance? vectorAppearance = null;
        if (kind == AnnotationKind.Stamp && marker == AnnotationPrivateMarkers.Signature)
        {
            vectorAppearance = ReadVectorAppearance(annot, bounds);
        }

        var textLayout = kind == AnnotationKind.FreeText && ownStroke ? ParseTextLayout(GetString(annot, TextLayoutKey)) : null;
        double? fontSize = double.TryParse(GetString(annot, FontSizeKey), NumberStyles.Float, CultureInfo.InvariantCulture, out var fsz) && double.IsFinite(fsz) ? fsz : null;
        var combCells = int.TryParse(GetString(annot, CombCellsKey), NumberStyles.Integer, CultureInfo.InvariantCulture, out var comb) && comb > 0 ? comb : 0;
        var hasBorder = GetString(annot, BorderKey) != NoBorder;
        if (!hasBorder)
        {
            strokeWidth = double.TryParse(GetString(annot, StrokeWidthKey), NumberStyles.Float, CultureInfo.InvariantCulture, out var sw) && double.IsFinite(sw) && sw >= 0 ? sw : 0;
        }
        else if (kind == AnnotationKind.FreeText && !ownStroke)
        {
            strokeWidth = ReadForeignFreeTextBorderWidth(annot, strokeWidth);
        }
        else if (!hasBorderArray && kind is (AnnotationKind.Square or AnnotationKind.Circle or AnnotationKind.Line or AnnotationKind.Polygon or AnnotationKind.Ink))
        {
            // Other applications write the line width to /BS, which PDFium does not report; their appearance strokes with it.
            strokeWidth = ReadAppearanceStrokeWidth(annot) ?? strokeWidth;
        }

        ColorRgba? borderColor = null;
        if (kind == AnnotationKind.FreeText && hasBorder && strokeWidth > 0)
        {
            borderColor = ownStroke
                ? ColorRgba.TryParse(GetString(annot, BorderColorKey), out var storedBorder) ? storedBorder : null
                : ReadForeignFreeTextBorderColor(annot);
            if (borderColor is { } ownBorder && IsTextColor(ownBorder, stroke, textLayout is not null))
            {
                borderColor = null;
            }
        }

        return new AnnotationRecord(
            ResolveId(annot, pageIndex, annotIndex, subtype, bounds),
            kind,
            pageIndex,
            textLayout is null ? bounds : TextBoxAppearance.BoxOf(bounds, strokeWidth),
            stroke,
            fill,
            strokeWidth,
            GetString(annot, "Contents"),
            GetString(annot, "T"),
            modified,
            inkPaths,
            vertices,
            quads,
            false)
        {
            PrivateMarker = marker,
            SignatureId = signatureId,
            VectorAppearance = vectorAppearance,
            FontSize = kind == AnnotationKind.FreeText ? fontSize : null,
            CombCells = kind == AnnotationKind.FreeText ? combCells : 0,
            HasBorder = hasBorder,
            BorderColor = borderColor,
            BorderDash = textLayout is not null && strokeWidth > 0 ? ParseDash(GetString(annot, BorderDashKey)) : null,
            TextLayout = textLayout,
        };
    }

    /// <summary>
    /// Reads the filled paths of a signature stamp back from its appearance objects (path points transformed by their
    /// matrices; when another application moved or resized the annotation rectangle without regenerating the appearance,
    /// the paths follow the rectangle the appearance was written for).
    /// </summary>
    private static AnnotationVectorAppearance? ReadVectorAppearance(nint annot, RectD bounds)
    {
        var count = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
        var contours = new List<BezierContour>();
        ColorRgba? color = null;
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
            if (obj == 0 || PdfiumNative.FPDFPageObj_GetType(obj) != PdfiumConstants.PageObjPath)
            {
                continue;
            }

            uint r, g, b, a;
            if (color is null && PdfiumNative.FPDFPageObj_GetFillColor(obj, &r, &g, &b, &a) != 0)
            {
                color = new ColorRgba((byte)r, (byte)g, (byte)b, 255);
            }

            contours.AddRange(ReadContours(obj, GetObjectMatrix(obj)));
        }

        if (contours.Count == 0)
        {
            return null;
        }

        if (ParseRect(GetString(annot, ApRectKey)) is { } written && !written.IsEmpty && !bounds.IsEmpty
            && (Math.Abs(written.X - bounds.X) > 0.01 || Math.Abs(written.Y - bounds.Y) > 0.01
                || Math.Abs(written.Width - bounds.Width) > 0.01 || Math.Abs(written.Height - bounds.Height) > 0.01))
        {
            var sx = bounds.Width / written.Width;
            var sy = bounds.Height / written.Height;
            var follow = new Matrix2D(sx, 0, 0, sy, bounds.X - (written.X * sx), bounds.Y - (written.Y * sy));
            contours = [.. contours.Select(c => c.Transform(follow))];
        }

        var fill = ColorRgba.TryParse(GetString(annot, VectorFillKey), out var stored) ? stored : color ?? ColorRgba.Black;
        return new AnnotationVectorAppearance(contours, fill);
    }

    /// <summary>Splits a path object into closed Bézier contours (lines become straight cubic segments).</summary>
    internal static List<BezierContour> ReadContours(nint path, Matrix2D matrix)
    {
        var contours = new List<BezierContour>();
        var segments = new List<CubicBezier>();
        var start = default(PointD);
        var current = default(PointD);
        var pending = new List<PointD>(3);
        var count = PdfiumNative.FPDFPath_CountSegments(path);

        void Flush()
        {
            if (segments.Count > 0)
            {
                if (!segments[^1].P3.IsNear(start, 1e-4))
                {
                    segments.Add(CubicBezier.Line(segments[^1].P3, start));
                }

                try
                {
                    contours.Add(new BezierContour(segments.ToArray()));
                }
                catch (ArgumentException)
                {
                    // A degenerate subpath (non-finite or broken) is skipped.
                }
            }

            segments.Clear();
            pending.Clear();
        }

        for (var i = 0; i < count; i++)
        {
            var segment = PdfiumNative.FPDFPath_GetPathSegment(path, i);
            float x, y;
            if (segment == 0 || PdfiumNative.FPDFPathSegment_GetPoint(segment, &x, &y) == 0)
            {
                continue;
            }

            var point = matrix.Transform(new PointD(x, y));
            switch (PdfiumNative.FPDFPathSegment_GetType(segment))
            {
                case PdfiumConstants.SegmentMoveTo:
                    Flush();
                    start = current = point;
                    break;
                case PdfiumConstants.SegmentLineTo:
                    if (!point.IsNear(current, 1e-9))
                    {
                        segments.Add(CubicBezier.Line(current, point));
                    }

                    current = point;
                    break;
                case PdfiumConstants.SegmentBezierTo:
                    pending.Add(point);
                    if (pending.Count == 3)
                    {
                        segments.Add(new CubicBezier(current, pending[0], pending[1], pending[2]));
                        current = pending[2];
                        pending.Clear();
                    }

                    break;
            }
        }

        Flush();
        return contours;
    }

    /// <summary>
    /// Reads the annotation colour from its appearance stream. PDFium's <c>FPDFAnnot_GetColor</c> refuses to report
    /// <c>/C</c> once an annotation has an appearance stream, which is how Acrobat, macOS Preview and most editors write
    /// every highlight. The colour is then the paint of the first path object: the fill of a filled path (a highlight band,
    /// an underline or strike-out drawn as a thin rectangle), otherwise its stroke (ink, lines, stroked underlines).
    /// A highlight prefers the fill even when the band is also stroked; a note takes the fill of its icon body.
    /// </summary>
    private static ColorRgba? ReadAppearanceColor(nint annot, AnnotationKind kind)
    {
        var count = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
        if (count <= 0)
        {
            return null;
        }

        if (kind == AnnotationKind.Note)
        {
            // A note icon is a body filled with the note colour, usually outlined in a dark stroke.
            return ReadAppearanceInteriorColor(annot);
        }

        uint r, g, b, a;
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
            if (obj == 0 || PdfiumNative.FPDFPageObj_GetType(obj) != PdfiumConstants.PageObjPath)
            {
                continue;
            }

            int fillMode, stroke;
            if (PdfiumNative.FPDFPath_GetDrawMode(obj, &fillMode, &stroke) == 0)
            {
                continue;
            }

            var filled = fillMode != PdfiumConstants.FillModeNone;
            var stroked = stroke != 0;
            if (filled && (kind == AnnotationKind.Highlight || !stroked)
                && PdfiumNative.FPDFPageObj_GetFillColor(obj, &r, &g, &b, &a) != 0)
            {
                return new ColorRgba((byte)r, (byte)g, (byte)b, (byte)a);
            }

            if (stroked && PdfiumNative.FPDFPageObj_GetStrokeColor(obj, &r, &g, &b, &a) != 0)
            {
                return new ColorRgba((byte)r, (byte)g, (byte)b, (byte)a);
            }
        }

        // No painted path (an image or text stamp): the first object's stroke colour.
        var first = PdfiumNative.FPDFAnnot_GetObject(annot, 0);
        return first != 0 && PdfiumNative.FPDFPageObj_GetStrokeColor(first, &r, &g, &b, &a) != 0
            ? new ColorRgba((byte)r, (byte)g, (byte)b, (byte)a)
            : null;
    }

    /// <summary>
    /// Reads the text colour of a free-text annotation written by another application: the colour of its style string
    /// (<c>/DS</c>), otherwise the fill colour set in its default appearance string (<c>/DA</c>), otherwise the fill colour of
    /// the first text object of its appearance stream, otherwise black. Never the background: an appearance usually starts
    /// with the box's background fill (often white).
    /// </summary>
    private static ColorRgba ReadFreeTextColor(nint annot)
        => TryParseStyleColor(GetString(annot, "DS"), out var color) || TryParseDefaultAppearanceColor(GetString(annot, "DA"), out color)
            ? color
            : ReadAppearanceTextColor(annot) ?? ColorRgba.Black;

    /// <summary>
    /// Reads the border colour of a free-text annotation written by another application: what its appearance stream strokes.
    /// Without one, the stroking colour of <c>/DA</c>, or its fill colour when the style string (<c>/DS</c>) names the text
    /// colour (Adobe draws the border in the colour of <c>/DA</c>). <see langword="null"/> when nothing says so: the border
    /// then has the text colour.
    /// </summary>
    private static ColorRgba? ReadForeignFreeTextBorderColor(nint annot)
    {
        if (PdfiumNative.FPDFAnnot_GetObjectCount(annot) > 0 && !HasPdfiumFreeTextAppearance(annot))
        {
            return ReadAppearanceStrokeColor(annot);
        }

        var defaultAppearance = GetString(annot, "DA");
        return TryParseDefaultAppearanceColor(defaultAppearance, out var color, stroking: true)
            || (TryParseStyleColor(GetString(annot, "DS"), out _) && TryParseDefaultAppearanceColor(defaultAppearance, out color))
                ? color
                : null;
    }

    /// <summary>Reads the colour of the first stroked path of an annotation's appearance stream.</summary>
    private static ColorRgba? ReadAppearanceStrokeColor(nint annot)
    {
        var count = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
            int fillMode, stroke;
            uint r, g, b, a;
            if (obj != 0 && PdfiumNative.FPDFPageObj_GetType(obj) == PdfiumConstants.PageObjPath
                && PdfiumNative.FPDFPath_GetDrawMode(obj, &fillMode, &stroke) != 0 && stroke != 0)
            {
                return PdfiumNative.FPDFPageObj_GetStrokeColor(obj, &r, &g, &b, &a) != 0 ? new ColorRgba((byte)r, (byte)g, (byte)b, 255) : null;
            }
        }

        return null;
    }

    [GeneratedRegex(@"(?<![-\w])color\s*:\s*#([0-9a-fA-F]{6})(?![0-9a-fA-F])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex StyleColorRegex();

    /// <summary>Parses the text colour of a style string such as <c>font: Helvetica 12pt; color:#E52237</c> (<c>/DS</c>).</summary>
    /// <param name="style">The style string, or <see langword="null"/>.</param>
    /// <param name="color">The colour (opaque).</param>
    /// <returns>Whether the string names a text colour.</returns>
    internal static bool TryParseStyleColor(string? style, out ColorRgba color)
    {
        color = default;
        if (string.IsNullOrEmpty(style) || StyleColorRegex().Match(style) is not { Success: true } match)
        {
            return false;
        }

        var value = int.Parse(match.Groups[1].ValueSpan, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        color = new ColorRgba((byte)(value >> 16), (byte)(value >> 8), (byte)value, 255);
        return true;
    }

    /// <summary>
    /// Parses the text (non-stroking) colour of a default appearance string such as <c>/Helv 12 Tf 0 0 1 rg</c>: the last
    /// <c>g</c> (grey), <c>rg</c> (RGB) or <c>k</c> (CMYK) operator with valid operands. Components are clamped to 0..1.
    /// </summary>
    /// <param name="defaultAppearance">The <c>/DA</c> string, or <see langword="null"/>.</param>
    /// <param name="color">The colour (opaque).</param>
    /// <param name="stroking">Whether to read the stroking colour (<c>G</c>, <c>RG</c>, <c>K</c>) instead.</param>
    /// <returns>Whether a colour operator was found.</returns>
    internal static bool TryParseDefaultAppearanceColor(string? defaultAppearance, out ColorRgba color, bool stroking = false)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(defaultAppearance))
        {
            return false;
        }

        var tokens = defaultAppearance.Split([' ', '\t', '\r', '\n', '\f', '\0'], StringSplitOptions.RemoveEmptyEntries);
        var found = false;
        for (var i = 0; i < tokens.Length; i++)
        {
            var operands = stroking
                ? tokens[i] switch { "G" => 1, "RG" => 3, "K" => 4, _ => 0 }
                : tokens[i] switch { "g" => 1, "rg" => 3, "k" => 4, _ => 0 };
            if (operands == 0 || i < operands)
            {
                continue;
            }

            var values = new double[operands];
            var valid = true;
            for (var j = 0; j < operands && valid; j++)
            {
                valid = double.TryParse(tokens[i - operands + j], NumberStyles.Float, CultureInfo.InvariantCulture, out values[j]) && double.IsFinite(values[j]);
                values[j] = Math.Clamp(values[j], 0, 1);
            }

            if (!valid)
            {
                continue;
            }

            color = operands switch
            {
                1 => FromUnit(values[0], values[0], values[0]),
                3 => FromUnit(values[0], values[1], values[2]),
                _ => FromUnit((1 - values[0]) * (1 - values[3]), (1 - values[1]) * (1 - values[3]), (1 - values[2]) * (1 - values[3])),
            };
            found = true;
        }

        return found;

        static ColorRgba FromUnit(double r, double g, double b)
            => new((byte)Math.Round(r * 255), (byte)Math.Round(g * 255), (byte)Math.Round(b * 255), 255);
    }

    /// <summary>
    /// Reads the border width of a free-text annotation written by another application: none for typewriter text
    /// (<c>/IT /FreeTextTypeWriter</c>); with an appearance stream, the width of its first stroked path, or none when it
    /// strokes nothing; otherwise <paramref name="borderWidth"/> (from <c>/Border</c>, which defaults to 1).
    /// </summary>
    private static double ReadForeignFreeTextBorderWidth(nint annot, double borderWidth)
    {
        if (string.Equals(GetString(annot, "IT"), "FreeTextTypeWriter", StringComparison.Ordinal))
        {
            return 0;
        }

        return PdfiumNative.FPDFAnnot_GetObjectCount(annot) <= 0 || HasPdfiumFreeTextAppearance(annot)
            ? borderWidth
            : ReadAppearanceStrokeWidth(annot) ?? 0;
    }

    /// <summary>
    /// Returns whether the appearance of a free-text annotation is the one PDFium generates while loading a page when the
    /// file has none. It draws the border as a filled frame (even-odd, in the text colour) instead of a stroke, so it says
    /// nothing that <c>/DA</c>, <c>/C</c> and <c>/Border</c> do not say better.
    /// </summary>
    private static bool HasPdfiumFreeTextAppearance(nint annot)
    {
        const string Start = "/GS gs q";
        const string Text = "/Tx BMC";
        var appearance = GetAppearance(annot);
        return appearance is not null && appearance.StartsWith(Start, StringComparison.Ordinal)
            && (appearance.Contains(Text, StringComparison.Ordinal) || HasKey(annot, PdfiumMarkerKey)); // it can leave the whole text out
    }

    /// <summary>Reads the normal appearance stream of an annotation, or <see langword="null"/> when it has none.</summary>
    private static string? GetAppearance(nint annot)
    {
        var bytes = PdfiumNative.FPDFAnnot_GetAP(annot, PdfiumConstants.AnnotAppearanceNormal, null, 0);
        if (bytes <= sizeof(char))
        {
            return null;
        }

        var buffer = new char[(bytes + 1) / sizeof(char)];
        fixed (char* target = buffer)
        {
            bytes = Math.Min(bytes, PdfiumNative.FPDFAnnot_GetAP(annot, PdfiumConstants.AnnotAppearanceNormal, target, bytes));
        }

        return new string(buffer, 0, (int)(bytes / sizeof(char))).TrimEnd('\0');
    }

    /// <summary>Reads the width of the first stroked path of an annotation's appearance stream, or <see langword="null"/> when it strokes nothing.</summary>
    private static double? ReadAppearanceStrokeWidth(nint annot)
    {
        var count = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
            int fillMode, stroke;
            float width;
            if (obj != 0 && PdfiumNative.FPDFPageObj_GetType(obj) == PdfiumConstants.PageObjPath
                && PdfiumNative.FPDFPath_GetDrawMode(obj, &fillMode, &stroke) != 0 && stroke != 0
                && PdfiumNative.FPDFPageObj_GetStrokeWidth(obj, &width) != 0 && float.IsFinite(width) && width >= 0)
            {
                return width;
            }
        }

        return null;
    }

    /// <summary>Reads the fill colour of the first text object of an annotation's appearance stream.</summary>
    private static ColorRgba? ReadAppearanceTextColor(nint annot)
    {
        var count = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
        uint r, g, b, a;
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
            if (obj != 0 && PdfiumNative.FPDFPageObj_GetType(obj) == PdfiumConstants.PageObjText
                && PdfiumNative.FPDFPageObj_GetFillColor(obj, &r, &g, &b, &a) != 0)
            {
                return new ColorRgba((byte)r, (byte)g, (byte)b, 255);
            }
        }

        return null;
    }

    /// <summary>
    /// Reads the interior colour of a square or oval from its appearance stream (the fill of the first filled path), for
    /// the same reason as <see cref="ReadAppearanceColor"/>: <c>/IC</c> is not reported once an appearance exists.
    /// Returns <see langword="null"/> when the appearance only strokes the outline.
    /// </summary>
    /// <param name="annot">The annotation.</param>
    /// <param name="skipFrame">Whether paths filled with the even-odd rule are a border frame, not the interior.</param>
    private static ColorRgba? ReadAppearanceInteriorColor(nint annot, bool skipFrame = false)
    {
        var count = PdfiumNative.FPDFAnnot_GetObjectCount(annot);
        uint r, g, b, a;
        for (var i = 0; i < count; i++)
        {
            var obj = PdfiumNative.FPDFAnnot_GetObject(annot, i);
            int fillMode, stroke;
            if (obj != 0 && PdfiumNative.FPDFPageObj_GetType(obj) == PdfiumConstants.PageObjPath
                && PdfiumNative.FPDFPath_GetDrawMode(obj, &fillMode, &stroke) != 0 && fillMode != PdfiumConstants.FillModeNone
                && !(skipFrame && fillMode == PdfiumConstants.FillModeAlternate)
                && PdfiumNative.FPDFPageObj_GetFillColor(obj, &r, &g, &b, &a) != 0)
            {
                return new ColorRgba((byte)r, (byte)g, (byte)b, (byte)a);
            }
        }

        return null;
    }

    private static List<RectD> ReadQuads(nint annot)
    {
        var count = (int)Math.Min(PdfiumNative.FPDFAnnot_CountAttachmentPoints(annot), 100_000);
        var quads = new List<RectD>(count);
        for (var q = 0; q < count; q++)
        {
            FsQuadPointsF points;
            if (PdfiumNative.FPDFAnnot_GetAttachmentPoints(annot, (nuint)q, &points) != 0)
            {
                quads.Add(RectD.BoundingBox([
                    new PointD(points.X1, points.Y1), new PointD(points.X2, points.Y2),
                    new PointD(points.X3, points.Y3), new PointD(points.X4, points.Y4)]));
            }
        }

        return quads;
    }

    private static List<IReadOnlyList<PointD>> ReadInk(nint annot)
    {
        var paths = new List<IReadOnlyList<PointD>>();
        var count = PdfiumNative.FPDFAnnot_GetInkListCount(annot);
        for (uint p = 0; p < count; p++)
        {
            var length = PdfiumNative.FPDFAnnot_GetInkListPath(annot, p, null, 0);
            if (length == 0 || length > 1_000_000)
            {
                continue;
            }

            var buffer = new FsPointF[length];
            fixed (FsPointF* b = buffer)
            {
                length = Math.Min(length, PdfiumNative.FPDFAnnot_GetInkListPath(annot, p, b, length));
            }

            paths.Add(buffer.Take((int)length).Select(pt => new PointD(pt.X, pt.Y)).ToArray());
        }

        return paths;
    }

    private static List<PointD> ReadVertices(nint annot)
    {
        var length = PdfiumNative.FPDFAnnot_GetVertices(annot, null, 0);
        if (length == 0 || length > 1_000_000)
        {
            return [];
        }

        var buffer = new FsPointF[length];
        fixed (FsPointF* b = buffer)
        {
            length = Math.Min(length, PdfiumNative.FPDFAnnot_GetVertices(annot, b, length));
        }

        return [.. buffer.Take((int)length).Select(pt => new PointD(pt.X, pt.Y))];
    }
}
