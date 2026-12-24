namespace PreviewClone.Pdf.Interop;

/// <summary>Constants copied from the PDFium public headers (values are part of the stable ABI).</summary>
internal static class PdfiumConstants
{
    // fpdfview.h — FPDF_GetLastError
    public const uint ErrSuccess = 0;
    public const uint ErrUnknown = 1;
    public const uint ErrFile = 2;
    public const uint ErrFormat = 3;
    public const uint ErrPassword = 4;
    public const uint ErrSecurity = 5;
    public const uint ErrPage = 6;

    // fpdfview.h — render flags
    public const int Annot = 0x01;
    public const int LcdText = 0x02;
    public const int Grayscale = 0x08;
    public const int Printing = 0x800;
    public const int RenderNoSmoothText = 0x1000;
    public const int RenderNoSmoothImage = 0x2000;
    public const int RenderNoSmoothPath = 0x4000;

    // fpdfview.h — bitmap formats
    public const int BitmapGray = 1;
    public const int BitmapBgr = 2;
    public const int BitmapBgrx = 3;
    public const int BitmapBgra = 4;

    // fpdf_save.h
    public const uint SaveIncremental = 1 << 0;
    public const uint SaveNoIncremental = 1 << 1;
    public const uint SaveRemoveSecurity = 1 << 2;

    // fpdf_doc.h — action types
    public const uint ActionGoTo = 1;
    public const uint ActionRemoteGoTo = 2;
    public const uint ActionUri = 3;

    // fpdf_flatten.h
    public const int FlattenFail = 0;
    public const int FlattenSuccess = 1;
    public const int FlattenNothingToDo = 2;
    public const int FlatPrint = 1;

    // fpdf_formfill.h
    public const int FormTypeNone = 0;
    public const int FormFieldUnknown = 0;
    public const int FormFieldPushButton = 1;
    public const int FormFieldCheckBox = 2;
    public const int FormFieldRadioButton = 3;
    public const int FormFieldComboBox = 4;
    public const int FormFieldListBox = 5;
    public const int FormFieldTextField = 6;
    public const int FormFieldSignature = 7;

    // fpdf_annot.h — subtypes
    public const int AnnotUnknown = 0;
    public const int AnnotText = 1;
    public const int AnnotLink = 2;
    public const int AnnotFreeText = 3;
    public const int AnnotLine = 4;
    public const int AnnotSquare = 5;
    public const int AnnotCircle = 6;
    public const int AnnotPolygon = 7;
    public const int AnnotPolyline = 8;
    public const int AnnotHighlight = 9;
    public const int AnnotUnderline = 10;
    public const int AnnotSquiggly = 11;
    public const int AnnotStrikeOut = 12;
    public const int AnnotStamp = 13;
    public const int AnnotInk = 15;
    public const int AnnotPopup = 16;
    public const int AnnotWidget = 20;
    public const int AnnotRedact = 28;

    /// <summary><c>FPDF_ANNOT_APPEARANCEMODE_NORMAL</c>; clearing it clears every appearance mode.</summary>
    public const int AnnotAppearanceNormal = 0;

    /// <summary><c>FPDF_COLORSPACE_UNKNOWN</c>: an image without a colour space (a stencil mask).</summary>
    public const int ColorspaceUnknown = 0;

    // fpdf_annot.h — flags and colours
    public const int AnnotFlagInvisible = 1 << 0;
    public const int AnnotFlagHidden = 1 << 1;
    public const int AnnotFlagPrint = 1 << 2;
    public const int AnnotFlagNoView = 1 << 5;
    public const int AnnotColorStroke = 0;
    public const int AnnotColorInterior = 1;
    public const int FormFlagReadOnly = 1 << 0;
    public const int FormFlagRequired = 1 << 1;
    /// <summary><c>/Ff</c> bit 13 of a text field: multiline.</summary>
    public const int FormFlagTextMultiline = 1 << 12;

    /// <summary><c>/Ff</c> bit 14 of a text field: password.</summary>
    public const int FormFlagTextPassword = 1 << 13;

    /// <summary><c>/Ff</c> bit 15 of a button: radio group without the "all off" state.</summary>
    public const int FormFlagButtonNoToggleToOff = 1 << 14;

    /// <summary><c>/Ff</c> bit 19 of a choice field: editable combo box.</summary>
    public const int FormFlagChoiceEdit = 1 << 18;

    /// <summary><c>/Ff</c> bit 22 of a choice field: multiple selection.</summary>
    public const int FormFlagChoiceMultiSelect = 1 << 21;

    /// <summary><c>/Ff</c> bit 24 of a text field: do not scroll.</summary>
    public const int FormFlagTextDoNotScroll = 1 << 23;

    /// <summary><c>/Ff</c> bit 25 of a text field: comb (one character per cell; needs <c>/MaxLen</c>).</summary>
    public const int FormFlagTextComb = 1 << 24;

    /// <summary><c>FPDF_OBJECT_STRING</c>: the value of a mark's parameter is a string.</summary>
    public const int ObjectString = 3;

    // fpdf_edit.h: FPDF_PAGEOBJ_*
    public const int PageObjUnknown = 0;
    public const int PageObjText = 1;
    public const int PageObjPath = 2;
    public const int PageObjImage = 3;
    public const int PageObjShading = 4;
    public const int PageObjForm = 5;

    // fpdf_edit.h: FPDF_SEGMENT_* and FPDF_FILLMODE_*
    public const int SegmentUnknown = -1;
    public const int SegmentLineTo = 0;
    public const int SegmentBezierTo = 1;
    public const int SegmentMoveTo = 2;
    public const int FillModeNone = 0;
    public const int FillModeAlternate = 1;
    public const int FillModeWinding = 2;

    // fpdfview.h: FPDF_TEXT_RENDERMODE
    public const int TextRenderModeUnknown = -1;
    public const int TextRenderModeInvisible = 3;
    public const int TextRenderModeFillClip = 4;
}
