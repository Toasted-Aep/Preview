using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;
using PreviewClone.Pdf.Interop;

namespace PreviewClone.Pdf.Engine;

internal sealed unsafe partial class NativeDocument
{
    /// <summary>Outline nesting limit (malformed files can contain cycles or absurd depth).</summary>
    private const int MaxOutlineDepth = 64;

    /// <summary>Outline size limit.</summary>
    private const int MaxOutlineNodes = 20_000;

    /// <summary>Reads the document outline (bookmarks) as a tree.</summary>
    /// <returns>The top-level nodes.</returns>
    public IReadOnlyList<PdfOutlineNode> ReadOutline()
    {
        EnsureAlive();
        var visited = new HashSet<nint>();
        var budget = MaxOutlineNodes;
        return ReadOutlineLevel(0, 0, visited, ref budget);
    }

    /// <summary>Reads the link annotations of a page.</summary>
    /// <param name="index">The page index.</param>
    /// <returns>The links with an internal destination or a URI.</returns>
    public IReadOnlyList<PdfLinkInfo> ReadLinks(int index)
    {
        // Resolving a destination can load other pages; the pin keeps this page alive during the enumeration.
        using var pin = PinPage(index);
        var page = pin.Page;
        var links = new List<PdfLinkInfo>();
        var position = 0;
        nint link;
        while (PdfiumNative.FPDFLink_Enumerate(page, &position, &link) != 0)
        {
            FsRectF rect;
            if (link == 0 || PdfiumNative.FPDFLink_GetAnnotRect(link, &rect) == 0)
            {
                continue;
            }

            var bounds = RectD.FromLTRB(rect.Left, rect.Bottom, rect.Right, rect.Top);
            var dest = PdfiumNative.FPDFLink_GetDest(Handle, link);
            string? uri = null;
            if (dest == 0)
            {
                var action = PdfiumNative.FPDFLink_GetAction(link);
                if (action != 0)
                {
                    var type = PdfiumNative.FPDFAction_GetType(action);
                    if (type == PdfiumConstants.ActionGoTo)
                    {
                        dest = PdfiumNative.FPDFAction_GetDest(Handle, action);
                    }
                    else if (type == PdfiumConstants.ActionUri)
                    {
                        var document = Handle;
                        uri = NativeText.ReadUtf8((buffer, length) => PdfiumNative.FPDFAction_GetURIPath(document, action, buffer, length));
                    }
                }
            }

            if (dest != 0 && ResolveDestination(dest) is { } target)
            {
                links.Add(new PdfLinkInfo(bounds, target.PageIndex, target.Location, null));
            }
            else if (!string.IsNullOrEmpty(uri))
            {
                links.Add(new PdfLinkInfo(bounds, null, null, uri));
            }
        }

        return links;
    }

    /// <summary>Gets a value indicating whether the document has an interactive form (AcroForm or XFA) that can be used.</summary>
    public bool HasForms
    {
        get
        {
            EnsureAlive();
            return !IsWithoutForms && PdfiumNative.FPDF_GetFormType(Handle) != PdfiumConstants.FormTypeNone;
        }
    }

    /// <summary>Gets a value indicating whether the document is encrypted (with or without an open password).</summary>
    public bool IsEncrypted
    {
        get
        {
            EnsureAlive();
            return PdfiumNative.FPDF_GetSecurityHandlerRevision(Handle) >= 0;
        }
    }

    /// <summary>Reads the security state.</summary>
    /// <param name="hasOpenPassword">Whether the document needs a password to open (determined by the loader).</param>
    /// <returns>The security information.</returns>
    public PdfSecurityInfo ReadSecurity(bool hasOpenPassword)
    {
        EnsureAlive();
        var revision = PdfiumNative.FPDF_GetSecurityHandlerRevision(Handle);
        if (revision < 0)
        {
            return PdfSecurityInfo.Unencrypted;
        }

        var permissions = MapPermissions(PdfiumNative.FPDF_GetDocPermissions(Handle), revision);
        var method = revision switch
        {
            2 => "RC4 40-bit",
            3 => "RC4 128-bit",
            4 => "RC4/AES 128-bit",
            5 or 6 => "AES-256",
            _ => $"Standard security handler revision {revision}",
        };

        // The standard security handler always stores an owner password (it may equal the open password).
        return new PdfSecurityInfo(true, hasOpenPassword, true, permissions, method);
    }

    /// <summary>Maps the <c>/P</c> bits (ISO 32000-1 table 22) to engine-neutral permissions.</summary>
    /// <param name="bits">The bits from <c>FPDF_GetDocPermissions</c>.</param>
    /// <param name="revision">The security handler revision.</param>
    /// <returns>The permissions.</returns>
    internal static PdfPermissions MapPermissions(uint bits, int revision)
    {
        static bool Bit(uint value, int number) => (value & (1u << (number - 1))) != 0;

        var result = PdfPermissions.None;
        if (Bit(bits, 3))
        {
            result |= PdfPermissions.Print;
        }

        if (Bit(bits, 4))
        {
            result |= PdfPermissions.Modify;
        }

        if (Bit(bits, 5))
        {
            result |= PdfPermissions.Copy;
        }

        if (Bit(bits, 6))
        {
            result |= PdfPermissions.Annotate;
        }

        if (revision >= 3)
        {
            result |= Bit(bits, 9) ? PdfPermissions.FillForms : PdfPermissions.None;
            result |= Bit(bits, 10) ? PdfPermissions.ExtractForAccessibility : PdfPermissions.None;
            result |= Bit(bits, 11) ? PdfPermissions.Assemble : PdfPermissions.None;
            result |= Bit(bits, 12) ? PdfPermissions.PrintHighQuality : PdfPermissions.None;
        }
        else
        {
            // Revision 2 has no separate bits: they follow the related base permission.
            result |= Bit(bits, 3) ? PdfPermissions.PrintHighQuality : PdfPermissions.None;
            result |= Bit(bits, 4) ? PdfPermissions.Assemble : PdfPermissions.None;
            result |= Bit(bits, 5) ? PdfPermissions.ExtractForAccessibility : PdfPermissions.None;
            result |= Bit(bits, 6) ? PdfPermissions.FillForms : PdfPermissions.None;
        }

        return result;
    }

    internal static PdfFormFieldKind MapFieldKind(int type) => type switch
    {
        PdfiumConstants.FormFieldPushButton => PdfFormFieldKind.PushButton,
        PdfiumConstants.FormFieldCheckBox => PdfFormFieldKind.CheckBox,
        PdfiumConstants.FormFieldRadioButton => PdfFormFieldKind.RadioButton,
        PdfiumConstants.FormFieldComboBox => PdfFormFieldKind.ComboBox,
        PdfiumConstants.FormFieldListBox => PdfFormFieldKind.ListBox,
        PdfiumConstants.FormFieldTextField => PdfFormFieldKind.TextField,
        PdfiumConstants.FormFieldSignature => PdfFormFieldKind.Signature,
        _ => PdfFormFieldKind.Unknown,
    };

    private List<PdfOutlineNode> ReadOutlineLevel(nint parent, int depth, HashSet<nint> visited, ref int budget)
    {
        var nodes = new List<PdfOutlineNode>();
        if (depth >= MaxOutlineDepth)
        {
            return nodes;
        }

        var bookmark = PdfiumNative.FPDFBookmark_GetFirstChild(Handle, parent);
        while (bookmark != 0 && budget > 0 && visited.Add(bookmark))
        {
            budget--;
            var current = bookmark;
            var title = NativeText.ReadUtf16((buffer, length) => PdfiumNative.FPDFBookmark_GetTitle(current, buffer, length));
            var dest = PdfiumNative.FPDFBookmark_GetDest(Handle, current);
            if (dest == 0)
            {
                var action = PdfiumNative.FPDFBookmark_GetAction(current);
                if (action != 0 && PdfiumNative.FPDFAction_GetType(action) == PdfiumConstants.ActionGoTo)
                {
                    dest = PdfiumNative.FPDFAction_GetDest(Handle, action);
                }
            }

            var target = dest != 0 ? ResolveDestination(dest) : null;
            var children = ReadOutlineLevel(current, depth + 1, visited, ref budget);
            nodes.Add(new PdfOutlineNode(title, target?.PageIndex ?? -1, children, target?.Location));
            bookmark = PdfiumNative.FPDFBookmark_GetNextSibling(Handle, current);
        }

        return nodes;
    }

    /// <summary>Resolves an <c>FPDF_DEST</c> to a page index and optional point (user space).</summary>
    private (int PageIndex, PointD? Location)? ResolveDestination(nint dest)
    {
        var pageIndex = PdfiumNative.FPDFDest_GetDestPageIndex(Handle, dest);
        if (pageIndex < 0 || pageIndex >= PageCount)
        {
            return null;
        }

        int hasX, hasY, hasZoom;
        float x, y, zoom;
        if (PdfiumNative.FPDFDest_GetLocationInPage(dest, &hasX, &hasY, &hasZoom, &x, &y, &zoom) == 0 || (hasX == 0 && hasY == 0))
        {
            return (pageIndex, null);
        }

        // A missing coordinate means "keep the current one"; the left edge / top edge of the page is the neutral choice.
        double locationX = x, locationY = y;
        if (hasX == 0 || hasY == 0)
        {
            var box = ReadGeometry(pageIndex).EffectiveBox;
            locationX = hasX != 0 ? x : box.Left;
            locationY = hasY != 0 ? y : box.Bottom;
        }

        return (pageIndex, new PointD(locationX, locationY));
    }
}
