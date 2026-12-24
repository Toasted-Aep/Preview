using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Engine;
using PreviewClone.Pdf.Interop;
using PreviewClone.Pdf.Syntax;

namespace PreviewClone.Pdf.Redaction;

/// <summary>
/// Permanently removes the content of one page under a set of redaction rectangles (M2-DESIGN §4), entirely through
/// PDFium's page-object API on the worker thread: intersecting annotations are removed, form XObjects are hoisted, glyphs
/// are removed and partially covered text objects rebuilt from their exact character codes, paths are removed or cut,
/// image pixels are zeroed, unsafe content is reported, black boxes are painted, and the regenerated content is
/// re-parsed until every surviving glyph sits exactly where it was.
/// </summary>
internal sealed unsafe class PageRedactor
{
    /// <summary>How far a surviving glyph origin may move, in points (PDFium writes coordinates with limited precision).</summary>
    public const double PositionTolerance = 0.05;

    private const int MaxRefinementPasses = 6;
    private const int MaxHoistPasses = 32;
    private const double VerifyInset = 0.5;

    private readonly NativeDocument _document;
    private readonly nint _page;
    private readonly int _pageIndex;
    private readonly IReadOnlyList<RectD> _rects;
    private readonly RedactionOptions _options;
    /// <summary>From how many removed glyphs without a known character on the text counts as unreadable (a bullet does not).</summary>
    private const int MinUnreadableGlyphs = 3;

    private static readonly string[] s_annotationTextKeys = ["V", "DV", "Contents", "RC", "TU", "T", "Subj", "NM"];

    /// <summary>Entries of marked content that say in plain text what its glyphs show.</summary>
    private static readonly string[] s_replacementTextKeys = ["ActualText", "Alt", "E"];

    private readonly List<string> _warnings = [];
    private readonly HashSet<nint> _blackBoxes = [];
    private readonly Dictionary<nint, TextRecord> _records = [];
    private int _glyphsRemoved;
    private int _textObjectsRebuilt;
    private int _pathsRemoved;
    private int _pathsClipped;
    private int _imagesModified;
    private bool _unsafe;
    private int _unreadableGlyphs;
    private bool _canonicalized;
    private bool _unicodeFallbackWarned;

    /// <summary>Initializes a redactor for one loaded page.</summary>
    /// <param name="document">The document.</param>
    /// <param name="page">The loaded <c>FPDF_PAGE</c> (kept loaded by the caller).</param>
    /// <param name="pageIndex">The page index.</param>
    /// <param name="rects">The redaction rectangles in PDF user space.</param>
    /// <param name="options">The options.</param>
    public PageRedactor(NativeDocument document, nint page, int pageIndex, IReadOnlyList<RectD> rects, RedactionOptions options)
    {
        _document = document;
        _page = page;
        _pageIndex = pageIndex;
        _rects = rects;
        _options = options;
    }

    /// <summary>Gets the text this redactor removed (glyph runs and form field values), for scrubbing repeats on save.</summary>
    public List<string> RedactedText { get; } = [];

    /// <summary>Runs the redaction. The page content is regenerated before this returns.</summary>
    /// <param name="ct">A cancellation token, checked between phases (a cancelled pass leaves the page partially redacted).</param>
    /// <returns>The page's report.</returns>
    public RedactionReport Run(CancellationToken ct)
    {
        RemoveAnnotations();

        // Inline images are identified while the stored content still matches the object tree, and converted once the
        // forms under a redaction are expanded (an inline image inside a hoisted form lands on the page).
        var inline = FindInlineImages();
        HoistForms();
        ConvertInlineImages(inline);
        RemoveReplacementText();

        // Glyph positions are recorded even when text is kept: edits to paths or images regenerate the content stream, and
        // Refine must realign text that PDFium's writer moves.
        AnalyzeText();

        ct.ThrowIfCancellationRequested();
        ProcessGraphics(ct);
        if (_options.RemoveText)
        {
            ProcessText();
        }

        ct.ThrowIfCancellationRequested();
        PaintBlackBoxes();
        Refine(ct);
        CheckImagesKept();
        var verified = _options.Verify && Verify() && !_unsafe;
        if (_unreadableGlyphs < MinUnreadableGlyphs)
        {
            return new RedactionReport(_glyphsRemoved, _textObjectsRebuilt, _pathsRemoved, _pathsClipped, _imagesModified, _warnings.ToArray(), verified);
        }

        _warnings.Add($"page {_pageIndex + 1}: the font of removed text does not say which characters it shows, so copies of the text elsewhere in the file could not be looked for.");
        return new RedactionReport(_glyphsRemoved, _textObjectsRebuilt, _pathsRemoved, _pathsClipped, _imagesModified, _warnings.ToArray(), Verified: false) { AreasVerified = verified };
    }

    // ------------------------------------------------------------------ annotations and forms

    private void RemoveAnnotations()
    {
        var count = PdfiumNative.FPDFPage_GetAnnotCount(_page);
        var remove = new SortedSet<int>();
        var popups = new List<(int Index, int Parent)>();
        for (var i = 0; i < count; i++)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(_page, i);
            if (annot == 0)
            {
                continue;
            }

            try
            {
                var subtype = PdfiumNative.FPDFAnnot_GetSubtype(annot);
                if (subtype == PdfiumConstants.AnnotPopup)
                {
                    popups.Add((i, LinkedIndex(annot, "Parent")));
                    continue;
                }

                FsRectF rect;
                if (PdfiumNative.FPDFAnnot_GetRect(annot, &rect) == 0)
                {
                    continue;
                }

                var bounds = RectD.FromLTRB(rect.Left, rect.Bottom, rect.Right, rect.Top);
                if (!HitsAny(bounds))
                {
                    continue;
                }

                remove.Add(i);
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(annot);
            }
        }

        foreach (var (index, parent) in popups)
        {
            if (parent >= 0 && remove.Contains(parent))
            {
                remove.Add(index);
            }
        }

        foreach (var index in remove.Reverse())
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(_page, index);
            if (annot != 0)
            {
                try
                {
                    ScrubAnnotation(annot);
                }
                finally
                {
                    PdfiumNative.FPDFPage_CloseAnnot(annot);
                }
            }

            PdfiumNative.FPDFPage_RemoveAnnot(_page, index);
        }
    }

    /// <summary>
    /// Empties an annotation that is about to leave the page and stamps it for deletion: <c>FPDFPage_RemoveAnnot</c> only
    /// drops it from <c>/Annots</c>, while AcroForm <c>/Fields</c>, the structure tree (<c>OBJR</c>, <c>/ParentTree</c>),
    /// <c>/IRT</c> and <c>/Popup</c> may still reference the dictionary. The sanitized save deletes every stamped
    /// dictionary and what only it references (<see cref="PdfSanitizer.RedactedMarkerKey"/>); clearing the appearance
    /// streams and text entries here keeps an unsanitized copy (snapshot, undo) from carrying them either.
    /// </summary>
    private void ScrubAnnotation(nint annot)
    {
        var form = _document.FormHandle;
        if (form != 0 && PdfiumNative.FPDFAnnot_GetSubtype(annot) == PdfiumConstants.AnnotWidget)
        {
            // The (possibly inherited) field value is scrubbed wherever the save finds it repeated.
            var value = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetFormFieldValue(form, annot, (char*)buffer, length));
            if (!string.IsNullOrWhiteSpace(value))
            {
                RedactedText.Add(value);
            }
        }

        else if (PdfiumNative.FPDFAnnot_GetSubtype(annot) == PdfiumConstants.AnnotFreeText)
        {
            // The text of a text box is text of the page like any other.
            fixed (byte* contents = "Contents\0"u8)
            {
                var key = contents;
                var text = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFAnnot_GetStringValue(annot, key, (char*)buffer, length));
                if (!string.IsNullOrWhiteSpace(text))
                {
                    RedactedText.Add(text);
                }
            }
        }

        // Clearing the normal appearance clears every appearance mode.
        PdfiumNative.FPDFAnnot_SetAP(annot, PdfiumConstants.AnnotAppearanceNormal, null);
        foreach (var key in s_annotationTextKeys)
        {
            var name = NativeText.Utf8Z(key);
            fixed (byte* k = name)
            fixed (char* empty = "\0")
            {
                if (PdfiumNative.FPDFAnnot_HasKey(annot, k) != 0)
                {
                    PdfiumNative.FPDFAnnot_SetStringValue(annot, k, empty);
                }
            }
        }

        var marker = NativeText.Utf8Z(PdfSanitizer.RedactedMarkerKey);
        fixed (byte* k = marker)
        fixed (char* yes = "1\0")
        {
            PdfiumNative.FPDFAnnot_SetStringValue(annot, k, yes);
        }
    }

    private int LinkedIndex(nint annot, string key)
    {
        var name = NativeText.Utf8Z(key);
        fixed (byte* k = name)
        {
            var linked = PdfiumNative.FPDFAnnot_GetLinkedAnnot(annot, k);
            if (linked == 0)
            {
                return -1;
            }

            try
            {
                return PdfiumNative.FPDFPage_GetAnnotIndex(_page, linked);
            }
            finally
            {
                PdfiumNative.FPDFPage_CloseAnnot(linked);
            }
        }
    }

    private void HoistForms()
    {
        for (var pass = 0; pass < MaxHoistPasses; pass++)
        {
            var hoisted = false;
            foreach (var form in TopLevelObjects().Where(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjForm).ToArray())
            {
                if (HitsAny(GetBounds(form)) && Hoist(form))
                {
                    hoisted = true;
                }
            }

            if (!hoisted)
            {
                return;
            }
        }
    }

    private bool Hoist(nint form)
    {
        var index = IndexOf(form);
        var matrix = NativeDocument.GetObjectMatrix(form);
        var children = new List<nint>();
        var count = PdfiumNative.FPDFFormObj_CountObjects(form);
        for (var i = 0; i < count; i++)
        {
            var child = PdfiumNative.FPDFFormObj_GetObject(form, (uint)i);
            if (child != 0)
            {
                children.Add(child);
            }
        }

        for (var i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (PdfiumNative.FPDFFormObj_RemoveObject(form, child) == 0)
            {
                Unsafe($"page {_pageIndex + 1}: a form XObject under a redaction could not be expanded.");
                return false;
            }

            // The child's clip path (which includes the form's /BBox clip) and its general state (soft-mask matrix) are in
            // form space too; FPDFPageObj_Transform moves only the object itself (shadings carry their clip along).
            PdfiumNative.FPDFPageObj_Transform(child, matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.OffsetX, matrix.OffsetY);
            PdfiumNative.FPDFPageObj_TransformClipPath(child, matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.OffsetX, matrix.OffsetY);

            // Inserting before the form (which is still in the list) keeps the child in the form's content stream position.
            if (PdfiumNative.FPDFPage_InsertObjectAtIndex(_page, child, (nuint)(index + i)) == 0)
            {
                PdfiumNative.FPDFPageObj_Destroy(child);
                Unsafe($"page {_pageIndex + 1}: a form XObject under a redaction could not be expanded.");
                return false;
            }
        }

        // The (now empty) form object leaves the page; PDFium prunes its resource entry when the content is regenerated.
        if (PdfiumNative.FPDFPage_RemoveObject(_page, form) != 0)
        {
            PdfiumNative.FPDFPageObj_Destroy(form);
        }

        return true;
    }

    // ------------------------------------------------------------------ text

    /// <summary>
    /// Removes the text that marked content under a redaction carries besides its glyphs (<c>/ActualText</c>, <c>/Alt</c>,
    /// <c>/E</c>): it stays in the content stream as long as one glyph of the marked content does. PDFium also reports it
    /// instead of the glyphs, so the glyphs that a redaction covers would not be known.
    /// </summary>
    private void RemoveReplacementText()
    {
        var marks = new Dictionary<nint, (nint Object, bool IsCovered)>();
        foreach (var item in TopLevelObjects())
        {
            var count = PdfiumNative.FPDFPageObj_CountMarks(item);
            for (var i = 0; i < count; i++)
            {
                if (PdfiumNative.FPDFPageObj_GetMark(item, (uint)i) is not 0 and var mark && s_replacementTextKeys.Any(k => ReadMark(mark, k) is not null))
                {
                    var bounds = GetBounds(item);
                    var isCovered = _rects.Any(r => r.Inflate(1).Contains(bounds));
                    var isHit = isCovered || HitsAny(bounds);
                    var known = marks.TryGetValue(mark, out var other);
                    marks[mark] = (isHit ? item : other.Object, isCovered && (!known || other.IsCovered));
                }
            }
        }

        foreach (var (mark, (item, isCovered)) in marks)
        {
            if (item == 0)
            {
                continue;
            }

            foreach (var key in s_replacementTextKeys)
            {
                if (ReadMark(mark, key) is not { } text)
                {
                    continue;
                }

                if (isCovered && key != "Alt" && !string.IsNullOrWhiteSpace(text))
                {
                    // Everything the text stands for is removed. When only a part is, the glyphs tell which.
                    RedactedText.Add(text);
                }

                fixed (byte* k = NativeText.Utf8Z(key))
                {
                    if (PdfiumNative.FPDFPageObjMark_RemoveParam(item, mark, k) == 0)
                    {
                        Unsafe($"page {_pageIndex + 1}: the replacement text of marked content under a redaction could not be removed.");
                    }
                }
            }
        }

        static string? ReadMark(nint mark, string key)
        {
            fixed (byte* k = NativeText.Utf8Z(key))
            {
                if (PdfiumNative.FPDFPageObjMark_GetParamValueType(mark, k) != PdfiumConstants.ObjectString)
                {
                    return null;
                }

                // The getter for text takes every string for UTF-8.
                uint length = 0;
                PdfiumNative.FPDFPageObjMark_GetParamBlobValue(mark, k, null, 0, &length);
                var bytes = new byte[length];
                fixed (byte* buffer = bytes)
                {
                    return length > 0 && PdfiumNative.FPDFPageObjMark_GetParamBlobValue(mark, k, buffer, length, &length) != 0 ? PdfTextEncoding.Decode(bytes) : string.Empty;
                }
            }
        }
    }

    private void AnalyzeText()
    {
        var textPage = PdfiumNative.FPDFText_LoadPage(_page);
        if (textPage == 0)
        {
            Unsafe($"page {_pageIndex + 1}: the text could not be analysed.");
            return;
        }

        try
        {
            foreach (var (handle, slots) in ReadSlots(textPage, handle => handle))
            {
                foreach (var slot in slots)
                {
                    slot.Removed = SlotHits(slot);
                }

                _records[handle] = new TextRecord(handle, slots);
            }
        }
        finally
        {
            PdfiumNative.FPDFText_ClosePage(textPage);
        }
    }

    /// <summary>
    /// Records the removed text of the page in reading order, one run per stretch of consecutive removed glyphs (glyphs of
    /// neighbouring text objects join; a line change, or a gap between the advance boxes wider than a fifth of the glyph
    /// height, becomes a space). Advance boxes are used because tight boxes leave wide gaps around narrow glyphs such as
    /// "1" or "-", which would split "4111-2222" into words.
    /// </summary>
    private void CollectRemovedText()
    {
        var run = new System.Text.StringBuilder();
        Slot? previous = null;
        foreach (var slot in _records.Values.SelectMany(r => r.Slots))
        {
            if (!slot.Removed || slot.IsUnreadable)
            {
                _unreadableGlyphs += slot.Removed ? 1 : 0;
                Flush();
                continue;
            }

            if (previous is not null && run.Length > 0 && run[^1] != ' ')
            {
                var height = Math.Max(1, Math.Max(previous.Box.Height, slot.Box.Height));
                var previousBox = previous.LooseBox.IsEmpty ? previous.Box : previous.LooseBox;
                var box = slot.LooseBox.IsEmpty ? slot.Box : slot.LooseBox;
                if (Math.Abs(slot.Origin.Y - previous.Origin.Y) > height / 2 || box.Left - previousBox.Right > height / 5)
                {
                    run.Append(' ');
                }
            }

            run.Append(slot.Text);
            previous = slot;
        }

        Flush();

        void Flush()
        {
            if (run.Length > 0 && !string.IsNullOrWhiteSpace(run.ToString()))
            {
                RedactedText.Add(run.ToString());
            }

            run.Clear();
            previous = null;
        }
    }

    private void ProcessText()
    {
        CollectRemovedText();
        var affected = _records.Values.Where(r => r.Slots.Any(s => s.Removed)).ToList();
        if (affected.Count == 0)
        {
            return;
        }

        var partial = affected.Where(r => r.Slots.Any(s => !s.Removed)).ToList();
        if (partial.Count > 0)
        {
            EnsureCodes(partial);
        }

        foreach (var record in affected)
        {
            var removed = record.Slots.Count(s => s.Removed);
            _glyphsRemoved += removed;
            if (record.FontSubtype == "Type3")
            {
                Unsafe($"page {_pageIndex + 1}: Type 3 glyphs under a redaction were removed by their reported boxes; check the result visually.");
            }

            if (removed == record.Slots.Count)
            {
                RemoveObject(record.Handle);
                _records.Remove(record.Handle);
                continue;
            }

            var runs = new List<List<Slot>>();
            foreach (var slot in record.Slots)
            {
                if (slot.Removed)
                {
                    if (runs.Count > 0 && runs[^1].Count > 0)
                    {
                        runs.Add([]);
                    }

                    continue;
                }

                if (runs.Count == 0)
                {
                    runs.Add([]);
                }

                runs[^1].Add(slot);
            }

            Replace(record, runs.Where(r => r.Count > 0).ToList());
            _textObjectsRebuilt++;
        }
    }

    /// <summary>Fills <see cref="TextRecord.Codes"/> from the page's content stream (see <see cref="TextShowReader"/>).</summary>
    private void EnsureCodes(IReadOnlyList<TextRecord> needed)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (needed.All(r => r.Codes is not null))
            {
                return;
            }

            using (var snapshot = PageSnapshot.Take(_document, _page, _pageIndex))
            {
                var shows = snapshot.ReadTextShows();
                var objects = TopLevelObjects().Where(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjText).ToList();
                if (shows is not null && shows.Count == objects.Count)
                {
                    for (var k = 0; k < objects.Count; k++)
                    {
                        if (_records.TryGetValue(objects[k], out var record) && record.Codes is null)
                        {
                            record.FontSubtype = shows[k].FontSubtype;
                            if (shows[k].Codes is { } codes && codes.Length == record.Slots.Count)
                            {
                                record.Codes = codes;
                                for (var i = 0; i < codes.Length; i++)
                                {
                                    record.Slots[i].Code = codes[i];
                                }
                            }
                        }
                    }
                }
            }

            if (needed.All(r => r.Codes is not null) || _canonicalized)
            {
                return;
            }

            // The original content did not map one-to-one (unusual operators, empty strings, ...): let PDFium rewrite
            // every text object in its canonical one-TJ-per-object form and read again. Positions are restored by Refine.
            foreach (var text in TopLevelObjects().Where(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjText))
            {
                FsMatrix m;
                if (PdfiumNative.FPDFPageObj_GetMatrix(text, &m) != 0)
                {
                    PdfiumNative.FPDFPageObj_SetMatrix(text, &m);
                }
            }

            _canonicalized = true;
        }
    }

    /// <summary>Replaces a text object by one new text object per run of slots, each anchored at its first glyph origin.</summary>
    private void Replace(TextRecord record, IReadOnlyList<List<Slot>> runs)
    {
        var original = record.Handle;
        var template = TextTemplate.Read(original);
        var index = IndexOf(original);
        var inserted = 0;
        foreach (var run in runs)
        {
            var created = CreateRun(template, run);
            if (created == 0)
            {
                continue;
            }

            if (PdfiumNative.FPDFPage_InsertObjectAtIndex(_page, created, (nuint)(index + inserted)) == 0)
            {
                PdfiumNative.FPDFPageObj_Destroy(created);
                continue;
            }

            inserted++;
            _records[created] = new TextRecord(created, run) { IsRun = true, FontSubtype = record.FontSubtype, Codes = run.All(s => s.Code is not null) ? run.Select(s => s.Code!.Value).ToArray() : null };
        }

        RemoveObject(original);
        _records.Remove(original);
    }

    private nint CreateRun(TextTemplate template, IReadOnlyList<Slot> run)
    {
        var text = PdfiumNative.FPDFPageObj_CreateTextObj(_document.Handle, template.Font, template.FontSize);
        if (text == 0)
        {
            Unsafe($"page {_pageIndex + 1}: surviving text next to a redaction could not be recreated.");
            return 0;
        }

        bool encoded;
        if (run.All(s => s.Code is not null))
        {
            var codes = run.Select(s => s.Code!.Value).ToArray();
            fixed (uint* c = codes)
            {
                encoded = PdfiumNative.FPDFText_SetCharcodes(text, c, (nuint)codes.Length) != 0;
            }
        }
        else
        {
            if (!_unicodeFallbackWarned)
            {
                _unicodeFallbackWarned = true;
                _warnings.Add($"page {_pageIndex + 1}: some surviving text was re-encoded from Unicode because its character codes could not be read; check its appearance.");
            }

            var unicode = string.Concat(run.Select(s => s.Text)) + "\0";
            fixed (char* u = unicode)
            {
                encoded = PdfiumNative.FPDFText_SetText(text, u) != 0;
            }
        }

        if (!encoded)
        {
            PdfiumNative.FPDFPageObj_Destroy(text);
            Unsafe($"page {_pageIndex + 1}: surviving text next to a redaction could not be recreated.");
            return 0;
        }

        template.ApplyTo(text, run[0].Origin);
        return text;
    }

    // ------------------------------------------------------------------ paths, images, shadings, leftovers

    private void ProcessGraphics(CancellationToken ct)
    {
        foreach (var item in TopLevelObjects().ToArray())
        {
            ct.ThrowIfCancellationRequested();
            switch (PdfiumNative.FPDFPageObj_GetType(item))
            {
                case PdfiumConstants.PageObjPath when _options.ClipPaths:
                    ProcessPath(item);
                    break;
                case PdfiumConstants.PageObjImage when _options.ZeroImagePixels:
                    ProcessImage(item);
                    break;
                case PdfiumConstants.PageObjShading:
                    if (HitsAny(GetBounds(item)))
                    {
                        Unsafe($"page {_pageIndex + 1}: a shading crosses a redaction and cannot be cut; it is painted over.");
                    }

                    break;
                case PdfiumConstants.PageObjForm:
                    if (HitsAny(GetBounds(item)))
                    {
                        Unsafe($"page {_pageIndex + 1}: a form XObject crosses a redaction and could not be expanded; it is painted over.");
                    }

                    break;
                case PdfiumConstants.PageObjText when _options.RemoveText && !_records.ContainsKey(item):
                    // Text objects the text page ignores (duplicates drawn for fake bold, unmappable glyphs) are removed
                    // whole when they touch a redaction.
                    if (GetBounds(item) is var area && HitsAny(area))
                    {
                        if (!_records.Values.Any(r => r.Slots.Any(s => s.Removed && RedactionGeometry.Overlaps(s.Box, area))))
                        {
                            _unreadableGlyphs += MinUnreadableGlyphs;
                        }

                        RemoveObject(item);
                    }

                    break;
            }
        }
    }

    private void ProcessPath(nint path)
    {
        var bounds = GetBounds(path);
        var hits = _rects.Where(r => RedactionGeometry.Overlaps(r, bounds)).ToList();
        if (hits.Count == 0)
        {
            return;
        }

        if (hits.Any(r => RedactionGeometry.ContainsRect(r, bounds)))
        {
            RemoveObject(path);
            _pathsRemoved++;
            return;
        }

        int fillMode, stroke;
        if (PdfiumNative.FPDFPath_GetDrawMode(path, &fillMode, &stroke) == 0)
        {
            Unsafe($"page {_pageIndex + 1}: a path crossing a redaction could not be read; it is painted over.");
            return;
        }

        uint fr = 0, fg = 0, fb = 0, fa = 255, sr = 0, sg = 0, sb = 0, sa = 255;
        if ((fillMode != 0 && PdfiumNative.FPDFPageObj_GetFillColor(path, &fr, &fg, &fb, &fa) == 0)
            || (stroke != 0 && PdfiumNative.FPDFPageObj_GetStrokeColor(path, &sr, &sg, &sb, &sa) == 0))
        {
            Unsafe($"page {_pageIndex + 1}: a pattern-filled path crosses a redaction and cannot be cut; it is painted over.");
            return;
        }

        var matrix = NativeDocument.GetObjectMatrix(path);
        var subpaths = RedactionGeometry.Flatten(ReadSegments(path, matrix));
        var clip = ReadClipBounds(path);
        var replacements = new List<nint>();
        if (fillMode != 0)
        {
            var polygons = RedactionGeometry.SubtractFromFill(subpaths, hits);
            if (clip is { } c)
            {
                polygons = polygons.Select(p => RedactionGeometry.ClipPolygon(p, c)).Where(p => p.Count >= 3).ToList();
            }

            if (polygons.Count > 0)
            {
                var created = CreatePath(polygons.Select(p => new Polyline(p, true)));
                PdfiumNative.FPDFPath_SetDrawMode(created, fillMode, 0);
                PdfiumNative.FPDFPageObj_SetFillColor(created, fr, fg, fb, fa);
                replacements.Add(created);
            }
        }

        if (stroke != 0)
        {
            var scale = Math.Sqrt(Math.Abs(matrix.Determinant));
            float width;
            if (PdfiumNative.FPDFPageObj_GetStrokeWidth(path, &width) == 0)
            {
                width = 1;
            }

            var pageWidth = width * scale;
            var reach = (Math.Max(pageWidth, 1) * 0.75) + 0.25;
            var lines = RedactionGeometry.SubtractFromStroke(subpaths, hits.Select(r => r.Inflate(reach)).ToList());
            if (clip is { } c)
            {
                lines = ClipLines(lines, c);
            }

            if (lines.Count > 0)
            {
                var created = CreatePath(lines);
                PdfiumNative.FPDFPath_SetDrawMode(created, PdfiumConstants.FillModeNone, 1);
                PdfiumNative.FPDFPageObj_SetStrokeColor(created, sr, sg, sb, sa);
                PdfiumNative.FPDFPageObj_SetStrokeWidth(created, (float)pageWidth);
                PdfiumNative.FPDFPageObj_SetLineJoin(created, PdfiumNative.FPDFPageObj_GetLineJoin(path));
                PdfiumNative.FPDFPageObj_SetLineCap(created, PdfiumNative.FPDFPageObj_GetLineCap(path));
                CopyDash(path, created, scale);
                replacements.Add(created);
            }
        }

        var index = IndexOf(path);
        for (var i = 0; i < replacements.Count; i++)
        {
            if (PdfiumNative.FPDFPage_InsertObjectAtIndex(_page, replacements[i], (nuint)(index + i)) == 0)
            {
                PdfiumNative.FPDFPageObj_Destroy(replacements[i]);
            }
        }

        RemoveObject(path);
        if (replacements.Count > 0)
        {
            _pathsClipped++;
        }
        else
        {
            _pathsRemoved++;
        }
    }

    // ------------------------------------------------------------------ inline images and stencil masks

    /// <summary>
    /// Re-creates every inline image (<c>BI … ID … EI</c>) of the page as an image XObject at the same place in the
    /// painting order. PDFium's content generator skips inline images, so without this a regenerated page silently loses
    /// them (logos, scanned strips, figures) even far from every redaction. Inline images are exactly the image objects a
    /// regenerated copy of the page no longer contains; the copy keeps the others in order, so they are matched in sequence.
    /// </summary>
    /// <summary>
    /// Identifies the inline images (<c>BI … ID … EI</c>) of the page, including those inside form XObjects, before anything
    /// on the page changes. PDFium's content generator silently drops inline images from every content stream it rewrites
    /// (and an unmodified stream is not rewritten, so a regenerated copy cannot tell them apart up front). The page's stored
    /// content is parsed in step with PDFium's object tree instead: within each content stream, image objects appear in
    /// the order of the stream's <c>BI</c> and image <c>Do</c> operators, and form objects in the order of its form
    /// <c>Do</c> operators.
    /// </summary>
    /// <returns>The inline image objects, or <see langword="null"/> when the content and the object tree disagree.</returns>
    private HashSet<nint>? FindInlineImages()
    {
        var top = TopLevelObjects().ToList();
        if (!ContainsImages(top, 0))
        {
            return [];
        }

        try
        {
            using var snapshot = PageSnapshot.Take(_document, _page, _pageIndex);
            var reader = PdfFileReader.Open(snapshot.SaveToArray());
            var budget = PdfWorkBudget.ForContent(reader.Data.Length);
            var pages = reader.GetPages();
            if (pages.Count != 1 || reader.GetPageContent(pages[0], budget) is not { } content)
            {
                return null;
            }

            var inline = new HashSet<nint>();
            var resources = reader.ResolveDictionary(reader.GetInherited(pages[0], "Resources"));
            return MatchContent(reader, content, resources, top, 0, inline, budget) ? inline : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ContainsImages(IEnumerable<nint> objects, int depth)
        => objects.Any(o => PdfiumNative.FPDFPageObj_GetType(o) switch
        {
            PdfiumConstants.PageObjImage => true,
            PdfiumConstants.PageObjForm => depth < MaxHoistPasses && ContainsImages(FormChildren(o), depth + 1),
            _ => false,
        });

    private static List<nint> FormChildren(nint form)
    {
        var children = new List<nint>();
        var count = PdfiumNative.FPDFFormObj_CountObjects(form);
        for (var i = 0; i < count; i++)
        {
            var child = PdfiumNative.FPDFFormObj_GetObject(form, (uint)i);
            if (child != 0)
            {
                children.Add(child);
            }
        }

        return children;
    }

    /// <summary>Walks one content stream in step with the PDFium objects it produced, collecting inline images.</summary>
    private static bool MatchContent(PdfFileReader reader, byte[] content, PdfDictionary? resources, IReadOnlyList<nint> objects, int depth, HashSet<nint> inline, PdfWorkBudget budget)
    {
        var images = objects.Where(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjImage).ToList();
        var forms = objects.Where(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjForm).ToList();
        var xobjects = reader.ResolveDictionary(resources?["XObject"]);
        int nextImage = 0, nextForm = 0;
        foreach (var operation in PdfContentParser.Parse(content, budget))
        {
            if (operation.Operator == "BI")
            {
                if (nextImage >= images.Count)
                {
                    return false;
                }

                inline.Add(images[nextImage++]);
                continue;
            }

            if (operation.Operator != "Do" || operation.Operands.Count != 1 || operation.Operands[0] is not PdfName name
                || reader.Resolve(xobjects?[name.Value]) is not PdfStream xobject)
            {
                continue;
            }

            switch (xobject.Dictionary.GetName("Subtype"))
            {
                case "Image":
                    if (nextImage++ >= images.Count)
                    {
                        return false;
                    }

                    break;
                case "Form":
                    if (nextForm >= forms.Count)
                    {
                        return false;
                    }

                    var children = FormChildren(forms[nextForm++]);
                    if (!ContainsImages(children, depth + 1))
                    {
                        break;
                    }

                    if (depth >= MaxHoistPasses || PdfFilters.Decode(xobject, reader.Resolve, budget) is not { } formContent)
                    {
                        return false;
                    }

                    var formResources = reader.ResolveDictionary(xobject.Dictionary["Resources"]) ?? resources;
                    if (!MatchContent(reader, formContent, formResources, children, depth + 1, inline, budget))
                    {
                        return false;
                    }

                    break;
            }
        }

        return nextImage == images.Count && nextForm == forms.Count;
    }

    /// <summary>
    /// Checks that every image object still on the page survives the regenerated content (a reader sees it after the
    /// save); a missing one is reported, since content outside the redactions must not silently disappear.
    /// </summary>
    private void CheckImagesKept()
    {
        var expected = TopLevelObjects().Count(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjImage);
        if (expected == 0)
        {
            return;
        }

        List<ImageKey>? observed;
        try
        {
            using var snapshot = PageSnapshot.Take(_document, _page, _pageIndex);
            observed = snapshot.ObserveImages();
        }
        catch (InvalidOperationException)
        {
            observed = null;
        }

        var missing = expected - (observed?.Count ?? 0);
        if (missing > 0)
        {
            _warnings.Add($"page {_pageIndex + 1}: {missing} image(s) outside the redactions could not be kept and are missing after the redaction.");
        }
    }

    /// <summary>Re-creates the inline images now at the top level of the page (hoisted ones included) as image XObjects.</summary>
    private void ConvertInlineImages(HashSet<nint>? inline)
    {
        if (inline is null)
        {
            _warnings.Add($"page {_pageIndex + 1}: the inline images of the page could not be identified; check that none is missing after the redaction.");
            return;
        }

        if (inline.Count == 0)
        {
            return;
        }

        foreach (var image in TopLevelObjects().Where(inline.Contains).ToList())
        {
            ConvertToXObject(image);
        }
    }

    private void ConvertToXObject(nint image)
    {
        var matrix = NativeDocument.GetObjectMatrix(image);
        var bitmap = IsStencil(image) ? StencilToBgra(image) : PdfiumNative.FPDFImageObj_GetBitmap(image);
        if (bitmap == 0)
        {
            _warnings.Add($"page {_pageIndex + 1}: an inline image could not be decoded and is missing after the redaction.");
            return;
        }

        try
        {
            var page = _page;
            var replacement = PdfiumNative.FPDFPageObj_NewImageObj(_document.Handle);
            if (replacement == 0)
            {
                _warnings.Add($"page {_pageIndex + 1}: an inline image could not be re-created and is missing after the redaction.");
                return;
            }

            if (PdfiumNative.FPDFImageObj_SetBitmap(&page, 1, replacement, bitmap) == 0
                || PdfiumNative.FPDFImageObj_SetMatrix(replacement, matrix.M11, matrix.M12, matrix.M21, matrix.M22, matrix.OffsetX, matrix.OffsetY) == 0
                || PdfiumNative.FPDFPage_InsertObjectAtIndex(_page, replacement, (nuint)IndexOf(image)) == 0)
            {
                PdfiumNative.FPDFPageObj_Destroy(replacement);
                _warnings.Add($"page {_pageIndex + 1}: an inline image could not be re-created and is missing after the redaction.");
                return;
            }

            RemoveObject(image);
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(bitmap);
        }
    }

    /// <summary>Returns whether an image is a stencil mask (<c>/ImageMask true</c>: 1 bit per pixel, no colour space).</summary>
    private bool IsStencil(nint image)
    {
        FpdfImageObjMetadata metadata;
        return PdfiumNative.FPDFImageObj_GetImageMetadata(image, _page, &metadata) != 0
            && metadata.BitsPerPixel == 1
            && metadata.Colorspace == PdfiumConstants.ColorspaceUnknown;
    }

    /// <summary>
    /// Converts a stencil mask to a BGRA bitmap painted in the object's fill colour, with the mask as alpha. Writing it back
    /// (<c>FPDFImageObj_SetBitmap</c>) yields an RGB image with an <c>/SMask</c> that paints exactly where the stencil did;
    /// writing the mask itself back would turn it into an opaque grey image that hides what lies behind it.
    /// </summary>
    /// <returns>The bitmap (destroy it), or 0 when the mask cannot be decoded.</returns>
    private nint StencilToBgra(nint image)
    {
        var mask = PdfiumNative.FPDFImageObj_GetBitmap(image);
        if (mask == 0)
        {
            return 0;
        }

        try
        {
            var width = PdfiumNative.FPDFBitmap_GetWidth(mask);
            var height = PdfiumNative.FPDFBitmap_GetHeight(mask);
            var source = (byte*)PdfiumNative.FPDFBitmap_GetBuffer(mask);
            var sourceStride = PdfiumNative.FPDFBitmap_GetStride(mask);
            if (PdfiumNative.FPDFBitmap_GetFormat(mask) != PdfiumConstants.BitmapGray || source is null || width <= 0 || height <= 0)
            {
                return 0;
            }

            uint r, g, b, a;
            if (PdfiumNative.FPDFPageObj_GetFillColor(image, &r, &g, &b, &a) == 0)
            {
                (r, g, b, a) = (0, 0, 0, 255);
                _warnings.Add($"page {_pageIndex + 1}: a stencil mask under a redaction is painted with a pattern; it was kept in black.");
            }

            var result = PdfiumNative.FPDFBitmap_CreateEx(width, height, PdfiumConstants.BitmapBgra, null, 0);
            if (result == 0)
            {
                return 0;
            }

            var target = (byte*)PdfiumNative.FPDFBitmap_GetBuffer(result);
            var targetStride = PdfiumNative.FPDFBitmap_GetStride(result);
            for (var y = 0; y < height; y++)
            {
                var s = source + ((long)y * sourceStride);
                var t = target + ((long)y * targetStride);
                for (var x = 0; x < width; x++)
                {
                    // PDFium decodes a stencil (with its /Decode array applied) to coverage: 255 where it paints.
                    t[(x * 4) + 0] = (byte)b;
                    t[(x * 4) + 1] = (byte)g;
                    t[(x * 4) + 2] = (byte)r;
                    t[(x * 4) + 3] = (byte)(s[x] * a / 255);
                }
            }

            return result;
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(mask);
        }
    }

    /// <summary>An image object's placement and pixel size, used to pair objects of a page with those of its regenerated copy.</summary>
    internal readonly record struct ImageKey(Matrix2D Matrix, uint Width, uint Height)
    {
        /// <summary>Reads the key of an image object.</summary>
        public static ImageKey Read(nint image)
        {
            uint width, height;
            if (PdfiumNative.FPDFImageObj_GetImagePixelSize(image, &width, &height) == 0)
            {
                width = height = 0;
            }

            return new ImageKey(NativeDocument.GetObjectMatrix(image), width, height);
        }

        /// <summary>Returns whether two keys describe the same image (PDFium writes matrices with limited precision).</summary>
        public bool Matches(ImageKey other)
            => Width == other.Width && Height == other.Height
                && Close(Matrix.M11, other.Matrix.M11) && Close(Matrix.M12, other.Matrix.M12)
                && Close(Matrix.M21, other.Matrix.M21) && Close(Matrix.M22, other.Matrix.M22)
                && Close(Matrix.OffsetX, other.Matrix.OffsetX) && Close(Matrix.OffsetY, other.Matrix.OffsetY);

        private static bool Close(double a, double b) => Math.Abs(a - b) <= 0.01 + (1e-4 * Math.Max(Math.Abs(a), Math.Abs(b)));
    }

    private void ProcessImage(nint image)
    {
        var matrix = NativeDocument.GetObjectMatrix(image);
        if (Math.Abs(matrix.Determinant) < 1e-12 || !matrix.TryInvert(out var inverse))
        {
            return;
        }

        var quad = NativeDocument.UnitSquareQuad(matrix);
        var hits = _rects.Where(r => RedactionGeometry.ConvexIntersectsBox(quad, r.Left, r.Top, r.Right, r.Bottom)).ToList();
        if (hits.Count == 0)
        {
            return;
        }

        if (hits.Any(r => quad.All(r.Contains)))
        {
            RemoveObject(image);
            _imagesModified++;
            return;
        }

        var stencil = IsStencil(image);
        var bitmap = stencil ? StencilToBgra(image) : PdfiumNative.FPDFImageObj_GetBitmap(image);
        if (bitmap == 0)
        {
            Unsafe($"page {_pageIndex + 1}: an image under a redaction could not be decoded; it is painted over.");
            return;
        }

        try
        {
            var hadTransparency = !stencil && PdfiumNative.FPDFPageObj_HasTransparency(image) != 0;
            if (!ZeroPixels(bitmap, inverse, hits))
            {
                Unsafe($"page {_pageIndex + 1}: an image under a redaction has an unsupported pixel format; it is painted over.");
                return;
            }

            var page = _page;
            if (PdfiumNative.FPDFImageObj_SetBitmap(&page, 1, image, bitmap) == 0)
            {
                Unsafe($"page {_pageIndex + 1}: the redacted pixels of an image could not be written back; it is painted over.");
                return;
            }

            if (hadTransparency)
            {
                _warnings.Add($"page {_pageIndex + 1}: an image under a redaction lost its transparency mask when its pixels were zeroed.");
            }

            _imagesModified++;
        }
        finally
        {
            PdfiumNative.FPDFBitmap_Destroy(bitmap);
        }
    }

    /// <summary>Zeroes every pixel whose footprint intersects a redaction (mapped into image space by the inverse matrix).</summary>
    internal static bool ZeroPixels(nint bitmap, Matrix2D pageToImage, IReadOnlyList<RectD> rects)
    {
        var width = PdfiumNative.FPDFBitmap_GetWidth(bitmap);
        var height = PdfiumNative.FPDFBitmap_GetHeight(bitmap);
        var stride = PdfiumNative.FPDFBitmap_GetStride(bitmap);
        var format = PdfiumNative.FPDFBitmap_GetFormat(bitmap);
        var buffer = (byte*)PdfiumNative.FPDFBitmap_GetBuffer(bitmap);
        var bytesPerPixel = format switch
        {
            PdfiumConstants.BitmapGray => 1,
            PdfiumConstants.BitmapBgr => 3,
            PdfiumConstants.BitmapBgrx or PdfiumConstants.BitmapBgra => 4,
            _ => 0,
        };
        if (bytesPerPixel == 0 || buffer is null || width <= 0 || height <= 0)
        {
            return false;
        }

        foreach (var rect in rects)
        {
            PointD[] polygon =
            [
                pageToImage.Transform(new PointD(rect.Left, rect.Top)),
                pageToImage.Transform(new PointD(rect.Right, rect.Top)),
                pageToImage.Transform(new PointD(rect.Right, rect.Bottom)),
                pageToImage.Transform(new PointD(rect.Left, rect.Bottom)),
            ];
            var x0 = Math.Clamp((int)Math.Floor(polygon.Min(p => p.X) * width), 0, width);
            var x1 = Math.Clamp((int)Math.Ceiling(polygon.Max(p => p.X) * width), 0, width);
            var y0 = Math.Clamp((int)Math.Floor((1 - polygon.Max(p => p.Y)) * height), 0, height);
            var y1 = Math.Clamp((int)Math.Ceiling((1 - polygon.Min(p => p.Y)) * height), 0, height);
            for (var y = y0; y < y1; y++)
            {
                var row = buffer + ((long)y * stride);
                for (var x = x0; x < x1; x++)
                {
                    if (!RedactionGeometry.PixelIntersects(polygon, x, y, width, height))
                    {
                        continue;
                    }

                    var p = row + (x * bytesPerPixel);
                    for (var c = 0; c < Math.Min(bytesPerPixel, 3); c++)
                    {
                        p[c] = 0;
                    }

                    if (bytesPerPixel == 4)
                    {
                        p[3] = 255;
                    }
                }
            }
        }

        return true;
    }

    private void PaintBlackBoxes()
    {
        foreach (var rect in _rects)
        {
            var box = PdfiumNative.FPDFPageObj_CreateNewRect((float)rect.Left, (float)rect.Top, (float)rect.Width, (float)rect.Height);
            if (box == 0)
            {
                continue;
            }

            PdfiumNative.FPDFPageObj_SetFillColor(box, 0, 0, 0, 255);
            PdfiumNative.FPDFPath_SetDrawMode(box, PdfiumConstants.FillModeAlternate, 0);
            if (PdfiumNative.FPDFPage_InsertObject(_page, box) != 0)
            {
                _blackBoxes.Add(box);
            }
            else
            {
                PdfiumNative.FPDFPageObj_Destroy(box);
            }
        }
    }

    // ------------------------------------------------------------------ position refinement and verification

    /// <summary>
    /// Regenerates the content and re-parses it until every surviving glyph is where it was: PDFium's content writer drops
    /// character and word spacing, and new text objects carry no kerning, so drifting objects are rebuilt from their
    /// codes, translated, or split into finer runs anchored at their original origins.
    /// </summary>
    private void Refine(CancellationToken ct)
    {
        for (var pass = 0; pass <= MaxRefinementPasses; pass++)
        {
            ct.ThrowIfCancellationRequested();
            List<(TextRecord Record, int Mismatch, PointD Delta)> drifted;
            using (var snapshot = PageSnapshot.Take(_document, _page, _pageIndex))
            {
                var objects = TopLevelObjects().Where(o => PdfiumNative.FPDFPageObj_GetType(o) == PdfiumConstants.PageObjText).ToList();
                var observed = snapshot.ObserveText();
                if (observed is null || observed.Count != objects.Count)
                {
                    _warnings.Add($"page {_pageIndex + 1}: the positions of the remaining text could not be verified.");
                    return;
                }

                drifted = [];
                for (var k = 0; k < objects.Count; k++)
                {
                    if (!_records.TryGetValue(objects[k], out var record) || record.Slots.Count == 0 || observed[k].Count == 0)
                    {
                        continue;
                    }

                    var mismatch = FindMismatch(record.Slots, observed[k], out var delta);
                    if (mismatch >= 0)
                    {
                        drifted.Add((record, mismatch, delta));
                    }
                }
            }

            if (drifted.Count == 0)
            {
                return;
            }

            if (pass == MaxRefinementPasses)
            {
                _warnings.Add($"page {_pageIndex + 1}: {drifted.Count} text object(s) next to a redaction moved slightly and could not be realigned.");
                return;
            }

            var needCodes = drifted.Where(d => !d.Record.IsRun && d.Record.Codes is null).Select(d => d.Record).ToList();
            if (needCodes.Count > 0)
            {
                EnsureCodes(needCodes);
            }

            var finalPasses = pass >= MaxRefinementPasses - 2;
            foreach (var (record, mismatch, delta) in drifted)
            {
                if (!record.IsRun)
                {
                    Replace(record, [record.Slots.ToList()]);
                }
                else if (mismatch == 0 && !record.Translated && !finalPasses)
                {
                    FsMatrix m;
                    if (PdfiumNative.FPDFPageObj_GetMatrix(record.Handle, &m) != 0)
                    {
                        m.E += (float)delta.X;
                        m.F += (float)delta.Y;
                        PdfiumNative.FPDFPageObj_SetMatrix(record.Handle, &m);
                    }

                    record.Translated = true;
                }
                else if (finalPasses || mismatch == 0)
                {
                    Replace(record, record.Slots.Select(s => new List<Slot> { s }).ToList());
                }
                else
                {
                    Replace(record, [record.Slots.Take(mismatch).ToList(), record.Slots.Skip(mismatch).ToList()]);
                }
            }
        }
    }

    private static int FindMismatch(IReadOnlyList<Slot> expected, IReadOnlyList<Slot> observed, out PointD delta)
    {
        delta = new PointD(expected[0].Origin.X - observed[0].Origin.X, expected[0].Origin.Y - observed[0].Origin.Y);
        var count = Math.Min(expected.Count, observed.Count);
        for (var i = 0; i < count; i++)
        {
            if (Math.Abs(expected[i].Origin.X - observed[i].Origin.X) > PositionTolerance || Math.Abs(expected[i].Origin.Y - observed[i].Origin.Y) > PositionTolerance)
            {
                return i;
            }
        }

        return expected.Count == observed.Count ? -1 : count;
    }

    private bool Verify()
    {
        var clean = true;
        var textPage = PdfiumNative.FPDFText_LoadPage(_page);
        if (textPage == 0)
        {
            return false;
        }

        try
        {
            foreach (var (_, slots) in ReadSlots(textPage, handle => handle))
            {
                if (slots.Any(SlotHits))
                {
                    clean = false;
                }
            }
        }
        finally
        {
            PdfiumNative.FPDFText_ClosePage(textPage);
        }

        foreach (var item in TopLevelObjects())
        {
            if (_blackBoxes.Contains(item))
            {
                continue;
            }

            var type = PdfiumNative.FPDFPageObj_GetType(item);
            var bounds = GetBounds(item);
            var cores = _rects.Where(r => r.Width > 2 * VerifyInset && r.Height > 2 * VerifyInset).Select(r => r.Inflate(-VerifyInset)).Where(r => RedactionGeometry.Overlaps(r, bounds)).ToList();
            if (cores.Count == 0)
            {
                continue;
            }

            // A cut path keeps all its pieces in one object, so its bounds still span the redaction: test its geometry.
            // Zeroed images legitimately stay under the box; kept ones (ZeroImagePixels off) do not count as clean.
            if (type is PdfiumConstants.PageObjForm or PdfiumConstants.PageObjShading
                || (type == PdfiumConstants.PageObjPath && cores.Any(r => PathIntersects(item, r)))
                || (type == PdfiumConstants.PageObjImage && !_options.ZeroImagePixels))
            {
                clean = false;
            }
        }

        var annotations = PdfiumNative.FPDFPage_GetAnnotCount(_page);
        for (var i = 0; i < annotations; i++)
        {
            var annot = PdfiumNative.FPDFPage_GetAnnot(_page, i);
            if (annot == 0)
            {
                continue;
            }

            FsRectF rect;
            if (PdfiumNative.FPDFAnnot_GetSubtype(annot) != PdfiumConstants.AnnotPopup && PdfiumNative.FPDFAnnot_GetRect(annot, &rect) != 0
                && HitsAny(RectD.FromLTRB(rect.Left, rect.Bottom, rect.Right, rect.Top)))
            {
                clean = false;
            }

            PdfiumNative.FPDFPage_CloseAnnot(annot);
        }

        return clean;
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Returns whether a path's painted geometry (fill area or stroke centre line) enters a rectangle.</summary>
    /// <param name="path">The path object.</param>
    /// <param name="rect">The rectangle in page space.</param>
    /// <returns>Whether the path paints inside the rectangle.</returns>
    internal static bool PathIntersects(nint path, RectD rect)
    {
        int fillMode, stroke;
        if (PdfiumNative.FPDFPath_GetDrawMode(path, &fillMode, &stroke) == 0)
        {
            return true;
        }

        var subpaths = RedactionGeometry.Flatten(ReadSegments(path, NativeDocument.GetObjectMatrix(path)));
        if (fillMode != 0 && subpaths.Any(s => s.Points.Count >= 3 && Math.Abs(RedactionGeometry.SignedArea(RedactionGeometry.ClipPolygon(s.Points, rect))) > 1e-6))
        {
            return true;
        }

        if (stroke != 0)
        {
            foreach (var subpath in subpaths)
            {
                var points = subpath.Closed ? [.. subpath.Points, subpath.Points[0]] : subpath.Points;
                for (var i = 0; i + 1 < points.Count; i++)
                {
                    var outside = RedactionGeometry.SubtractSegment(points[i], points[i + 1], [rect]);
                    var length = points[i].DistanceTo(points[i + 1]);
                    if (length - outside.Sum(o => o.A.DistanceTo(o.B)) > 1e-6)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>Reads the text page's characters as glyph slots grouped by (mapped) text object, in text-page order.</summary>
    internal static List<(nint Object, List<Slot> Slots)> ReadSlots(nint textPage, Func<nint, nint> mapObject)
    {
        var groups = new List<(nint Object, List<Slot> Slots)>();
        var byObject = new Dictionary<nint, List<Slot>>();
        var count = PdfiumNative.FPDFText_CountChars(textPage);
        Slot? previous = null;
        var previousObject = (nint)0;
        for (var i = 0; i < count; i++)
        {
            if (PdfiumNative.FPDFText_IsGenerated(textPage, i) == 1)
            {
                continue;
            }

            var handle = PdfiumNative.FPDFText_GetTextObject(textPage, i);
            var mapped = handle == 0 ? 0 : mapObject(handle);
            if (mapped == 0)
            {
                continue;
            }

            double x, y, left, right, bottom, top;
            PdfiumNative.FPDFText_GetCharOrigin(textPage, i, &x, &y);
            var tight = PdfiumNative.FPDFText_GetCharBox(textPage, i, &left, &right, &bottom, &top) != 0
                ? RectD.FromLTRB(left, bottom, right, top)
                : RectD.Empty;
            FsRectF loose;
            var looseBox = PdfiumNative.FPDFText_GetLooseCharBox(textPage, i, &loose) != 0
                ? RectD.FromLTRB(loose.Left, loose.Bottom, loose.Right, loose.Top)
                : tight;
            var unicode = PdfiumNative.FPDFText_GetUnicode(textPage, i);
            var text = unicode is > 0 and <= 0x10FFFF and not (>= 0xD800 and <= 0xDFFF)
                ? char.ConvertFromUtf32((int)unicode)
                : unicode is >= 0xD800 and <= 0xDFFF ? ((char)unicode).ToString() : string.Empty;
            var origin = new PointD(x, y);

            // Several characters from one code (ligature expansion, surrogate halves) share origin and box: one slot.
            if (previous is not null && previousObject == mapped && previous.Origin.IsNear(origin, 1e-6) && previous.Box.IsNear(tight, 1e-6))
            {
                previous.Text += text;
                continue;
            }

            if (!byObject.TryGetValue(mapped, out var slots))
            {
                slots = [];
                byObject[mapped] = slots;
                groups.Add((mapped, slots));
            }

            previous = new Slot(origin, tight, looseBox, text) { IsUnreadable = text.Length == 0 || PdfiumNative.FPDFText_HasUnicodeMapError(textPage, i) == 1 };
            previousObject = mapped;
            slots.Add(previous);
        }

        return groups;
    }

    private bool SlotHits(Slot slot)
    {
        if (!slot.Box.IsEmpty)
        {
            return HitsAny(slot.Box);
        }

        // Blank glyphs (spaces) have no ink box: use the centre of their advance box.
        var center = slot.LooseBox.IsEmpty ? slot.Origin : slot.LooseBox.Center;
        return _rects.Any(r => r.Contains(center));
    }

    private bool HitsAny(RectD bounds) => _rects.Any(r => RedactionGeometry.Overlaps(r, bounds));

    private IEnumerable<nint> TopLevelObjects()
    {
        var count = PdfiumNative.FPDFPage_CountObjects(_page);
        for (var i = 0; i < count; i++)
        {
            var item = PdfiumNative.FPDFPage_GetObject(_page, i);
            if (item != 0)
            {
                yield return item;
            }
        }
    }

    private int IndexOf(nint pageObject)
    {
        var count = PdfiumNative.FPDFPage_CountObjects(_page);
        for (var i = 0; i < count; i++)
        {
            if (PdfiumNative.FPDFPage_GetObject(_page, i) == pageObject)
            {
                return i;
            }
        }

        return count;
    }

    private void RemoveObject(nint pageObject)
    {
        if (PdfiumNative.FPDFPage_RemoveObject(_page, pageObject) != 0)
        {
            PdfiumNative.FPDFPageObj_Destroy(pageObject);
        }
    }

    private static RectD GetBounds(nint pageObject)
    {
        float left, bottom, right, top;
        return PdfiumNative.FPDFPageObj_GetBounds(pageObject, &left, &bottom, &right, &top) != 0
            ? RectD.FromLTRB(left, bottom, right, top)
            : RectD.Empty;
    }

    /// <summary>Reads a path object's segments, mapped by <paramref name="matrix"/> (cubic Béziers carry their controls).</summary>
    /// <param name="path">The path object.</param>
    /// <param name="matrix">Maps path space to the target space (usually page space).</param>
    /// <returns>The segments.</returns>
    internal static List<PathSegment> ReadSegments(nint path, Matrix2D matrix)
    {
        var segments = new List<PathSegment>();
        var count = PdfiumNative.FPDFPath_CountSegments(path);
        for (var i = 0; i < count; i++)
        {
            var (type, point, close) = ReadSegment(path, i, matrix);
            switch (type)
            {
                case PdfiumConstants.SegmentMoveTo:
                    segments.Add(new PathSegment(PathSegmentKind.MoveTo, point, default, default, close));
                    break;
                case PdfiumConstants.SegmentLineTo:
                    segments.Add(new PathSegment(PathSegmentKind.LineTo, point, default, default, close));
                    break;
                case PdfiumConstants.SegmentBezierTo when i + 2 < count:
                    // PDFium stores a cubic as three consecutive BEZIERTO points: control 1, control 2, end.
                    var (_, c2, _) = ReadSegment(path, i + 1, matrix);
                    var (_, end, endClose) = ReadSegment(path, i + 2, matrix);
                    segments.Add(new PathSegment(PathSegmentKind.BezierTo, end, point, c2, endClose));
                    i += 2;
                    break;
            }
        }

        return segments;
    }

    private static (int Type, PointD Point, bool Close) ReadSegment(nint path, int index, Matrix2D matrix)
    {
        var segment = PdfiumNative.FPDFPath_GetPathSegment(path, index);
        float x = 0, y = 0;
        if (segment == 0 || PdfiumNative.FPDFPathSegment_GetPoint(segment, &x, &y) == 0)
        {
            return (PdfiumConstants.SegmentUnknown, default, false);
        }

        return (PdfiumNative.FPDFPathSegment_GetType(segment), matrix.Transform(new PointD(x, y)), PdfiumNative.FPDFPathSegment_GetClose(segment) != 0);
    }

    private static RectD? ReadClipBounds(nint pageObject)
    {
        var clip = PdfiumNative.FPDFPageObj_GetClipPath(pageObject);
        if (clip == 0)
        {
            return null;
        }

        var paths = PdfiumNative.FPDFClipPath_CountPaths(clip);
        var points = new List<PointD>();
        for (var p = 0; p < paths; p++)
        {
            var segments = PdfiumNative.FPDFClipPath_CountPathSegments(clip, p);
            for (var s = 0; s < segments; s++)
            {
                var segment = PdfiumNative.FPDFClipPath_GetPathSegment(clip, p, s);
                float x, y;
                if (segment != 0 && PdfiumNative.FPDFPathSegment_GetPoint(segment, &x, &y) != 0)
                {
                    points.Add(new PointD(x, y));
                }
            }
        }

        return points.Count >= 2 ? RectD.BoundingBox(points) : null;
    }

    private static List<Polyline> ClipLines(List<Polyline> lines, RectD clip)
    {
        var bands = RedactionGeometry.Bands(clip);
        var result = new List<Polyline>();
        foreach (var piece in RedactionGeometry.SubtractFromStroke(lines, bands))
        {
            result.Add(piece);
        }

        return result;
    }

    private static nint CreatePath(IEnumerable<Polyline> subpaths)
    {
        nint path = 0;
        foreach (var subpath in subpaths)
        {
            if (subpath.Points.Count == 0)
            {
                continue;
            }

            var first = subpath.Points[0];
            if (path == 0)
            {
                path = PdfiumNative.FPDFPageObj_CreateNewPath((float)first.X, (float)first.Y);
            }
            else
            {
                PdfiumNative.FPDFPath_MoveTo(path, (float)first.X, (float)first.Y);
            }

            for (var i = 1; i < subpath.Points.Count; i++)
            {
                PdfiumNative.FPDFPath_LineTo(path, (float)subpath.Points[i].X, (float)subpath.Points[i].Y);
            }

            if (subpath.Closed)
            {
                PdfiumNative.FPDFPath_Close(path);
            }
        }

        return path;
    }

    private static void CopyDash(nint source, nint target, double scale)
    {
        var count = PdfiumNative.FPDFPageObj_GetDashCount(source);
        if (count <= 0)
        {
            return;
        }

        var dashes = new float[count];
        float phase = 0;
        fixed (float* d = dashes)
        {
            if (PdfiumNative.FPDFPageObj_GetDashArray(source, d, (nuint)count) == 0)
            {
                return;
            }

            PdfiumNative.FPDFPageObj_GetDashPhase(source, &phase);
            for (var i = 0; i < count; i++)
            {
                d[i] = (float)(d[i] * scale);
            }

            PdfiumNative.FPDFPageObj_SetDashArray(target, d, (nuint)count, (float)(phase * scale));
        }
    }

    private void Unsafe(string warning)
    {
        _unsafe = true;
        _warnings.Add(warning);
    }

    /// <summary>One glyph position (one character code) of a text object.</summary>
    internal sealed class Slot(PointD origin, RectD box, RectD looseBox, string text)
    {
        /// <summary>Gets the baseline origin in page space.</summary>
        public PointD Origin { get; } = origin;

        /// <summary>Gets the tight glyph box (empty for blank glyphs).</summary>
        public RectD Box { get; } = box;

        /// <summary>Gets the advance (loose) box.</summary>
        public RectD LooseBox { get; } = looseBox;

        /// <summary>Gets or sets the Unicode text of the code.</summary>
        public string Text { get; set; } = text;

        /// <summary>Gets a value indicating whether the font does not say which character the glyph shows.</summary>
        public bool IsUnreadable { get; init; }

        /// <summary>Gets or sets the character code, once known.</summary>
        public uint? Code { get; set; }

        /// <summary>Gets or sets a value indicating whether the glyph intersects a redaction.</summary>
        public bool Removed { get; set; }
    }

    /// <summary>A live text object with its expected glyph positions.</summary>
    private sealed class TextRecord(nint handle, List<Slot> slots)
    {
        public nint Handle { get; } = handle;

        public List<Slot> Slots { get; } = slots;

        public uint[]? Codes { get; set; }

        public string? FontSubtype { get; set; }

        public bool IsRun { get; init; }

        public bool Translated { get; set; }
    }

    /// <summary>The state copied from a text object to its replacement runs.</summary>
    private sealed class TextTemplate
    {
        public nint Font { get; private init; }

        public float FontSize { get; private init; }

        public int RenderMode { get; private init; }

        public FsMatrix Matrix { get; private init; }

        public (uint R, uint G, uint B, uint A)? Fill { get; private init; }

        public (uint R, uint G, uint B, uint A)? Stroke { get; private init; }

        public float? StrokeWidth { get; private init; }

        public static TextTemplate Read(nint text)
        {
            float size, width;
            FsMatrix matrix;
            uint r, g, b, a, sr, sg, sb, sa;
            if (PdfiumNative.FPDFPageObj_GetMatrix(text, &matrix) == 0)
            {
                matrix = new FsMatrix(1, 0, 0, 1, 0, 0);
            }

            return new TextTemplate
            {
                Font = PdfiumNative.FPDFTextObj_GetFont(text),
                FontSize = PdfiumNative.FPDFTextObj_GetFontSize(text, &size) != 0 ? size : 12,
                RenderMode = PdfiumNative.FPDFTextObj_GetTextRenderMode(text),
                Matrix = matrix,
                Fill = PdfiumNative.FPDFPageObj_GetFillColor(text, &r, &g, &b, &a) != 0 ? (r, g, b, a) : null,
                Stroke = PdfiumNative.FPDFPageObj_GetStrokeColor(text, &sr, &sg, &sb, &sa) != 0 ? (sr, sg, sb, sa) : null,
                StrokeWidth = PdfiumNative.FPDFPageObj_GetStrokeWidth(text, &width) != 0 ? width : null,
            };
        }

        public void ApplyTo(nint text, PointD origin)
        {
            if (RenderMode >= 0)
            {
                PdfiumNative.FPDFTextObj_SetTextRenderMode(text, RenderMode);
            }

            if (Fill is { } f)
            {
                PdfiumNative.FPDFPageObj_SetFillColor(text, f.R, f.G, f.B, f.A);
            }

            if (Stroke is { } s)
            {
                PdfiumNative.FPDFPageObj_SetStrokeColor(text, s.R, s.G, s.B, s.A);
            }

            if (StrokeWidth is { } w)
            {
                PdfiumNative.FPDFPageObj_SetStrokeWidth(text, w);
            }

            var m = new FsMatrix(Matrix.A, Matrix.B, Matrix.C, Matrix.D, (float)origin.X, (float)origin.Y);
            PdfiumNative.FPDFPageObj_SetMatrix(text, &m);
        }
    }
}
