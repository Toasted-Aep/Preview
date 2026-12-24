using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PreviewClone.Pdf.Interop;

/// <summary>
/// Hand-written bindings for the subset of the PDFium C API Preview Clone uses. Signatures follow the headers shipped in
/// <c>bblanchon.PDFium.Win32</c> (build/native/include/pdfium): handles are <see cref="nint"/>, <c>FPDF_BOOL</c>/<c>int</c> are
/// <see cref="int"/>, <c>unsigned long</c> is <see cref="uint"/> (Windows LLP64), <c>size_t</c> is <see cref="nuint"/>, byte strings
/// are NUL-terminated UTF-8 and wide strings are NUL-terminated UTF-16LE. Every parameter is blittable.
/// </summary>
/// <remarks>
/// <para><b>PDFium is not thread-safe.</b> Only code running on the <see cref="Engine.PdfiumWorker"/> thread may call these
/// methods. Exported functions use <c>FPDF_CALLCONV</c> (<c>__stdcall</c> on x86, the platform default elsewhere), which is what
/// <c>delegate* unmanaged</c> uses.</para>
/// <para>The functions are called through the table of the <see cref="PdfiumLibrary"/> the thread was given and not through
/// <see cref="LibraryImportAttribute"/>, which binds a method to one module for the life of the process: when a call never
/// returns, the other documents go on with a second copy of the library on another thread. The two counters of
/// <see cref="PdfiumCalls"/> tell the watchdog whether a call is running and whether it is still the same one.</para>
/// <para>To add a function: add its name to <see cref="Fn"/> and a method that calls <see cref="Enter"/> and Leave.</para>
/// </remarks>
internal static unsafe class PdfiumNative
{
    /// <summary>The native library name (pdfium.dll from the runtimes/&lt;rid&gt;/native folder of the package).</summary>
    public const string LibraryName = "pdfium";

    [ThreadStatic]
    private static PdfiumCalls* t_calls;

    /// <summary>The functions in use; the names are those of the exports.</summary>
    internal enum Fn
    {
        FPDF_InitLibraryWithConfig,
        FPDF_DestroyLibrary,
        FPDF_LoadMemDocument64,
        FPDF_GetLastError,
        FPDF_CloseDocument,
        FPDF_GetFileVersion,
        FPDF_GetDocPermissions,
        FPDF_GetDocUserPermissions,
        FPDF_GetSecurityHandlerRevision,
        FPDF_GetPageCount,
        FPDF_LoadPage,
        FPDF_ClosePage,
        FPDF_GetPageWidthF,
        FPDF_GetPageBoundingBox,
        FPDF_GetPageHeightF,
        FPDF_GetPageSizeByIndexF,
        FPDF_RenderPageBitmapWithMatrix,
        FPDFBitmap_CreateEx,
        FPDFBitmap_FillRect,
        FPDFBitmap_GetBuffer,
        FPDFBitmap_GetStride,
        FPDFBitmap_Destroy,
        FPDF_CreateNewDocument,
        FPDFPage_New,
        FPDFPage_Delete,
        FPDF_MovePages,
        FPDFPage_GetRotation,
        FPDFPage_SetRotation,
        FPDFPage_InsertObject,
        FPDFPage_CountObjects,
        FPDFPage_GenerateContent,
        FPDFPageObj_Destroy,
        FPDFPageObj_Transform,
        FPDFPageObj_TransformClipPath,
        FPDFPageObj_SetFillColor,
        FPDFPageObj_SetStrokeColor,
        FPDFPageObj_GetFillColor,
        FPDFPageObj_GetStrokeColor,
        FPDFPageObj_SetStrokeWidth,
        FPDFPageObj_CreateNewRect,
        FPDFPageObj_CreateNewPath,
        FPDFPath_LineTo,
        FPDFPath_Close,
        FPDFPath_SetDrawMode,
        FPDFPageObj_NewImageObj,
        FPDFImageObj_SetBitmap,
        FPDFImageObj_SetMatrix,
        FPDFPageObj_NewTextObj,
        FPDFText_SetText,
        FPDF_SaveAsCopy,
        FPDF_ImportPagesByIndex,
        FPDF_CopyViewerPreferences,
        FPDFPage_GetMediaBox,
        FPDFPage_GetCropBox,
        FPDFPage_SetCropBox,
        FPDFText_LoadPage,
        FPDFText_ClosePage,
        FPDFText_CountChars,
        FPDFText_GetUnicode,
        FPDFText_GetCharIndexAtPos,
        FPDFText_CountRects,
        FPDFText_GetRect,
        FPDFBookmark_GetFirstChild,
        FPDFBookmark_GetNextSibling,
        FPDFBookmark_GetTitle,
        FPDFBookmark_GetDest,
        FPDFBookmark_GetAction,
        FPDFAction_GetType,
        FPDFAction_GetDest,
        FPDFAction_GetURIPath,
        FPDFDest_GetDestPageIndex,
        FPDFDest_GetLocationInPage,
        FPDFLink_Enumerate,
        FPDFLink_GetDest,
        FPDFLink_GetAction,
        FPDFLink_GetAnnotRect,
        FPDF_GetMetaText,
        FPDF_GetPageLabel,
        FPDFPage_CreateAnnot,
        FPDFPage_GetAnnotCount,
        FPDFPage_GetAnnot,
        FPDFPage_GetAnnotIndex,
        FPDFPage_CloseAnnot,
        FPDFPage_RemoveAnnot,
        FPDFAnnot_GetSubtype,
        FPDFAnnot_GetObjectCount,
        FPDFAnnot_GetObject,
        FPDFAnnot_SetColor,
        FPDFAnnot_GetColor,
        FPDFAnnot_AppendAttachmentPoints,
        FPDFAnnot_CountAttachmentPoints,
        FPDFAnnot_GetAttachmentPoints,
        FPDFAnnot_SetRect,
        FPDFAnnot_GetRect,
        FPDFAnnot_GetVertices,
        FPDFAnnot_GetInkListCount,
        FPDFAnnot_GetInkListPath,
        FPDFAnnot_AddInkStroke,
        FPDFAnnot_GetLine,
        FPDFAnnot_SetBorder,
        FPDFAnnot_GetBorder,
        FPDFAnnot_HasKey,
        FPDFAnnot_SetStringValue,
        FPDFAnnot_SetAP,
        FPDFAnnot_GetStringValue,
        FPDFAnnot_GetLinkedAnnot,
        FPDFAnnot_GetFlags,
        FPDFAnnot_SetFlags,
        FPDFAnnot_GetFormFieldFlags,
        FPDFAnnot_GetFormFieldName,
        FPDFAnnot_GetFormFieldType,
        FPDFAnnot_GetFormFieldValue,
        FPDFAnnot_GetOptionCount,
        FPDFAnnot_GetOptionLabel,
        FPDFAnnot_IsChecked,
        FPDFDOC_InitFormFillEnvironment,
        FPDFDOC_ExitFormFillEnvironment,
        FORM_OnAfterLoadPage,
        FORM_OnBeforeClosePage,
        FPDF_FFLDraw,
        FPDF_GetFormType,
        FPDFPage_Flatten,
        FPDFPage_GetObject,
        FPDFPage_RemoveObject,
        FPDFPage_InsertObjectAtIndex,
        FPDFPageObj_GetType,
        FPDFPageObj_HasTransparency,
        FPDFPageObj_GetMatrix,
        FPDFPageObj_SetMatrix,
        FPDFPageObj_GetBounds,
        FPDFPageObj_GetRotatedBounds,
        FPDFPageObj_GetStrokeWidth,
        FPDFPageObj_GetLineJoin,
        FPDFPageObj_SetLineJoin,
        FPDFPageObj_GetLineCap,
        FPDFPageObj_SetLineCap,
        FPDFPageObj_GetDashCount,
        FPDFPageObj_GetDashArray,
        FPDFPageObj_GetDashPhase,
        FPDFPageObj_SetDashArray,
        FPDFPageObj_GetClipPath,
        FPDFClipPath_CountPaths,
        FPDFClipPath_CountPathSegments,
        FPDFClipPath_GetPathSegment,
        FPDFPath_CountSegments,
        FPDFPath_GetPathSegment,
        FPDFPathSegment_GetPoint,
        FPDFPathSegment_GetType,
        FPDFPathSegment_GetClose,
        FPDFPath_MoveTo,
        FPDFPath_BezierTo,
        FPDFPath_GetDrawMode,
        FPDFImageObj_GetBitmap,
        FPDFImageObj_GetRenderedBitmap,
        FPDFImageObj_GetImagePixelSize,
        FPDFImageObj_GetImageMetadata,
        FPDFBitmap_GetWidth,
        FPDFBitmap_GetHeight,
        FPDFBitmap_GetFormat,
        FPDFPageObj_CreateTextObj,
        FPDFTextObj_GetFont,
        FPDFTextObj_GetFontSize,
        FPDFTextObj_GetTextRenderMode,
        FPDFTextObj_SetTextRenderMode,
        FPDFText_SetCharcodes,
        FPDFTextObj_GetText,
        FPDFFont_GetIsEmbedded,
        FPDFFormObj_CountObjects,
        FPDFFormObj_GetObject,
        FPDFFormObj_RemoveObject,
        FPDFText_GetTextObject,
        FPDFText_IsGenerated,
        FPDFText_GetCharBox,
        FPDFText_GetLooseCharBox,
        FPDFText_GetCharOrigin,
        FPDFText_GetMatrix,
        FORM_SetFocusedAnnot,
        FORM_ForceToKillFocus,
        FORM_SelectAllText,
        FORM_ReplaceSelection,
        FORM_OnChar,
        FORM_SetIndexSelected,
        FORM_IsIndexSelected,
        FPDFAnnot_IsOptionSelected,
        FPDFAnnot_GetFormFieldExportValue,
        FPDFAnnot_GetFormFieldAlternateName,
        FPDFAnnot_GetFontSize,
        FPDFAnnot_GetNumberValue,
        FPDFAnnot_GetFormControlCount,
        FPDFAnnot_GetFormControlIndex,
        FPDFAnnot_SetFormFieldFlags,
        FPDFImageObj_GetImageFilterCount,
        FPDFImageObj_GetImageFilter,
        FPDFAnnot_GetAP,
        FPDFCatalog_IsTagged,
        FPDFPageObj_GetMarkedContentID,
        FPDFPageObj_CountMarks,
        FPDFPageObj_GetMark,
        FPDFPageObjMark_GetParamValueType,
        FPDFPageObjMark_GetParamBlobValue,
        FPDFPageObjMark_RemoveParam,
        FPDFText_HasUnicodeMapError,
        FPDFText_LoadStandardFont,
        FPDFFont_Close,
    }

    /// <summary>Gets the names of the exports in use, in the order of <see cref="Fn"/>.</summary>
    public static IReadOnlyList<string> FunctionNames { get; } = Enum.GetNames<Fn>();

    /// <summary>Lets the calling thread use a loaded library, or none (<see langword="null"/>).</summary>
    /// <param name="calls">The function table.</param>
    public static void UseOnThisThread(PdfiumCalls* calls) => t_calls = calls;

    /// <summary>Tells the watchdog that a running call makes progress (it called back into this process).</summary>
    public static void ReportProgress()
    {
        if (t_calls != null)
        {
            t_calls->Callbacks++;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static nint Enter(Fn function)
    {
        var calls = t_calls;
        if (calls == null || calls->IsAbandoned != 0)
        {
            ThrowUnusable(calls == null);
        }

        calls->Function = (int)function;
        calls->Started++;
        return calls->Functions[(int)function];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Leave() => t_calls->Finished++;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static T Leave<T>(T result)
        where T : unmanaged
    {
        t_calls->Finished++;
        return result;
    }

    [DoesNotReturn]
    private static void ThrowUnusable(bool isOtherThread)
        => throw (isOtherThread
            ? new InvalidOperationException("PDFium may only be called on the PDFium worker thread.")
            : new OperationCanceledException("This work was given up because PDFium did not respond."));

    // ---------------------------------------------------------------- fpdfview.h

    public static void FPDF_InitLibraryWithConfig(FpdfLibraryConfig* config)
    {
        ((delegate* unmanaged<FpdfLibraryConfig*, void>)Enter(Fn.FPDF_InitLibraryWithConfig))(config);
        Leave();
    }

    public static void FPDF_DestroyLibrary()
    {
        ((delegate* unmanaged<void>)Enter(Fn.FPDF_DestroyLibrary))();
        Leave();
    }

    public static nint FPDF_LoadMemDocument64(void* dataBuf, nuint size, byte* password)
        => Leave(((delegate* unmanaged<void*, nuint, byte*, nint>)Enter(Fn.FPDF_LoadMemDocument64))(dataBuf, size, password));

    public static uint FPDF_GetLastError()
        => Leave(((delegate* unmanaged<uint>)Enter(Fn.FPDF_GetLastError))());

    public static void FPDF_CloseDocument(nint document)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDF_CloseDocument))(document);
        Leave();
    }

    public static int FPDF_GetFileVersion(nint document, int* fileVersion)
        => Leave(((delegate* unmanaged<nint, int*, int>)Enter(Fn.FPDF_GetFileVersion))(document, fileVersion));

    public static uint FPDF_GetDocPermissions(nint document)
        => Leave(((delegate* unmanaged<nint, uint>)Enter(Fn.FPDF_GetDocPermissions))(document));

    public static uint FPDF_GetDocUserPermissions(nint document)
        => Leave(((delegate* unmanaged<nint, uint>)Enter(Fn.FPDF_GetDocUserPermissions))(document));

    public static int FPDF_GetSecurityHandlerRevision(nint document)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDF_GetSecurityHandlerRevision))(document));

    public static int FPDF_GetPageCount(nint document)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDF_GetPageCount))(document));

    public static nint FPDF_LoadPage(nint document, int pageIndex)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDF_LoadPage))(document, pageIndex));

    public static void FPDF_ClosePage(nint page)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDF_ClosePage))(page);
        Leave();
    }

    public static float FPDF_GetPageWidthF(nint page)
        => Leave(((delegate* unmanaged<nint, float>)Enter(Fn.FPDF_GetPageWidthF))(page));

    /// <summary>Gets the page's effective box (crop box ∩ media box, both with <c>/Parent</c> inheritance), unrotated.</summary>
    public static int FPDF_GetPageBoundingBox(nint page, FsRectF* rect)
        => Leave(((delegate* unmanaged<nint, FsRectF*, int>)Enter(Fn.FPDF_GetPageBoundingBox))(page, rect));

    public static float FPDF_GetPageHeightF(nint page)
        => Leave(((delegate* unmanaged<nint, float>)Enter(Fn.FPDF_GetPageHeightF))(page));

    public static int FPDF_GetPageSizeByIndexF(nint document, int pageIndex, FsSizeF* size)
        => Leave(((delegate* unmanaged<nint, int, FsSizeF*, int>)Enter(Fn.FPDF_GetPageSizeByIndexF))(document, pageIndex, size));

    public static void FPDF_RenderPageBitmapWithMatrix(nint bitmap, nint page, FsMatrix* matrix, FsRectF* clipping, int flags)
    {
        ((delegate* unmanaged<nint, nint, FsMatrix*, FsRectF*, int, void>)Enter(Fn.FPDF_RenderPageBitmapWithMatrix))(bitmap, page, matrix, clipping, flags);
        Leave();
    }

    public static nint FPDFBitmap_CreateEx(int width, int height, int format, void* firstScan, int stride)
        => Leave(((delegate* unmanaged<int, int, int, void*, int, nint>)Enter(Fn.FPDFBitmap_CreateEx))(width, height, format, firstScan, stride));

    public static int FPDFBitmap_FillRect(nint bitmap, int left, int top, int width, int height, uint color)
        => Leave(((delegate* unmanaged<nint, int, int, int, int, uint, int>)Enter(Fn.FPDFBitmap_FillRect))(bitmap, left, top, width, height, color));

    public static void* FPDFBitmap_GetBuffer(nint bitmap)
        => (void*)Leave((nint)((delegate* unmanaged<nint, void*>)Enter(Fn.FPDFBitmap_GetBuffer))(bitmap));

    public static int FPDFBitmap_GetStride(nint bitmap)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFBitmap_GetStride))(bitmap));

    public static void FPDFBitmap_Destroy(nint bitmap)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDFBitmap_Destroy))(bitmap);
        Leave();
    }

    // ---------------------------------------------------------------- fpdf_edit.h

    public static nint FPDF_CreateNewDocument()
        => Leave(((delegate* unmanaged<nint>)Enter(Fn.FPDF_CreateNewDocument))());

    public static nint FPDFPage_New(nint document, int pageIndex, double width, double height)
        => Leave(((delegate* unmanaged<nint, int, double, double, nint>)Enter(Fn.FPDFPage_New))(document, pageIndex, width, height));

    public static void FPDFPage_Delete(nint document, int pageIndex)
    {
        ((delegate* unmanaged<nint, int, void>)Enter(Fn.FPDFPage_Delete))(document, pageIndex);
        Leave();
    }

    public static int FPDF_MovePages(nint document, int* pageIndices, uint pageIndicesLength, int destPageIndex)
        => Leave(((delegate* unmanaged<nint, int*, uint, int, int>)Enter(Fn.FPDF_MovePages))(document, pageIndices, pageIndicesLength, destPageIndex));

    public static int FPDFPage_GetRotation(nint page)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPage_GetRotation))(page));

    public static void FPDFPage_SetRotation(nint page, int rotate)
    {
        ((delegate* unmanaged<nint, int, void>)Enter(Fn.FPDFPage_SetRotation))(page, rotate);
        Leave();
    }

    public static int FPDFPage_InsertObject(nint page, nint pageObject)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFPage_InsertObject))(page, pageObject));

    public static int FPDFPage_CountObjects(nint page)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPage_CountObjects))(page));

    public static int FPDFPage_GenerateContent(nint page)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPage_GenerateContent))(page));

    public static void FPDFPageObj_Destroy(nint pageObject)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDFPageObj_Destroy))(pageObject);
        Leave();
    }

    public static void FPDFPageObj_Transform(nint pageObject, double a, double b, double c, double d, double e, double f)
    {
        ((delegate* unmanaged<nint, double, double, double, double, double, double, void>)Enter(Fn.FPDFPageObj_Transform))(pageObject, a, b, c, d, e, f);
        Leave();
    }

    public static void FPDFPageObj_TransformClipPath(nint pageObject, double a, double b, double c, double d, double e, double f)
    {
        ((delegate* unmanaged<nint, double, double, double, double, double, double, void>)Enter(Fn.FPDFPageObj_TransformClipPath))(pageObject, a, b, c, d, e, f);
        Leave();
    }

    public static int FPDFPageObj_SetFillColor(nint pageObject, uint r, uint g, uint b, uint a)
        => Leave(((delegate* unmanaged<nint, uint, uint, uint, uint, int>)Enter(Fn.FPDFPageObj_SetFillColor))(pageObject, r, g, b, a));

    public static int FPDFPageObj_SetStrokeColor(nint pageObject, uint r, uint g, uint b, uint a)
        => Leave(((delegate* unmanaged<nint, uint, uint, uint, uint, int>)Enter(Fn.FPDFPageObj_SetStrokeColor))(pageObject, r, g, b, a));

    public static int FPDFPageObj_GetFillColor(nint pageObject, uint* r, uint* g, uint* b, uint* a)
        => Leave(((delegate* unmanaged<nint, uint*, uint*, uint*, uint*, int>)Enter(Fn.FPDFPageObj_GetFillColor))(pageObject, r, g, b, a));

    public static int FPDFPageObj_GetStrokeColor(nint pageObject, uint* r, uint* g, uint* b, uint* a)
        => Leave(((delegate* unmanaged<nint, uint*, uint*, uint*, uint*, int>)Enter(Fn.FPDFPageObj_GetStrokeColor))(pageObject, r, g, b, a));

    public static int FPDFPageObj_SetStrokeWidth(nint pageObject, float width)
        => Leave(((delegate* unmanaged<nint, float, int>)Enter(Fn.FPDFPageObj_SetStrokeWidth))(pageObject, width));

    public static nint FPDFPageObj_CreateNewRect(float x, float y, float w, float h)
        => Leave(((delegate* unmanaged<float, float, float, float, nint>)Enter(Fn.FPDFPageObj_CreateNewRect))(x, y, w, h));

    public static nint FPDFPageObj_CreateNewPath(float x, float y)
        => Leave(((delegate* unmanaged<float, float, nint>)Enter(Fn.FPDFPageObj_CreateNewPath))(x, y));

    public static int FPDFPath_LineTo(nint path, float x, float y)
        => Leave(((delegate* unmanaged<nint, float, float, int>)Enter(Fn.FPDFPath_LineTo))(path, x, y));

    public static int FPDFPath_Close(nint path)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPath_Close))(path));

    public static int FPDFPath_SetDrawMode(nint path, int fillMode, int stroke)
        => Leave(((delegate* unmanaged<nint, int, int, int>)Enter(Fn.FPDFPath_SetDrawMode))(path, fillMode, stroke));

    public static nint FPDFPageObj_NewImageObj(nint document)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFPageObj_NewImageObj))(document));

    public static int FPDFImageObj_SetBitmap(nint* pages, int count, nint imageObject, nint bitmap)
        => Leave(((delegate* unmanaged<nint*, int, nint, nint, int>)Enter(Fn.FPDFImageObj_SetBitmap))(pages, count, imageObject, bitmap));

    public static int FPDFImageObj_SetMatrix(nint imageObject, double a, double b, double c, double d, double e, double f)
        => Leave(((delegate* unmanaged<nint, double, double, double, double, double, double, int>)Enter(Fn.FPDFImageObj_SetMatrix))(imageObject, a, b, c, d, e, f));

    public static nint FPDFPageObj_NewTextObj(nint document, byte* font, float fontSize)
        => Leave(((delegate* unmanaged<nint, byte*, float, nint>)Enter(Fn.FPDFPageObj_NewTextObj))(document, font, fontSize));

    public static int FPDFText_SetText(nint textObject, char* text)
        => Leave(((delegate* unmanaged<nint, char*, int>)Enter(Fn.FPDFText_SetText))(textObject, text));

    // ---------------------------------------------------------------- fpdf_save.h

    public static int FPDF_SaveAsCopy(nint document, FpdfFileWrite* fileWrite, uint flags)
        => Leave(((delegate* unmanaged<nint, FpdfFileWrite*, uint, int>)Enter(Fn.FPDF_SaveAsCopy))(document, fileWrite, flags));

    // ---------------------------------------------------------------- fpdf_ppo.h

    public static int FPDF_ImportPagesByIndex(nint destDoc, nint srcDoc, int* pageIndices, uint length, int index)
        => Leave(((delegate* unmanaged<nint, nint, int*, uint, int, int>)Enter(Fn.FPDF_ImportPagesByIndex))(destDoc, srcDoc, pageIndices, length, index));

    public static int FPDF_CopyViewerPreferences(nint destDoc, nint srcDoc)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDF_CopyViewerPreferences))(destDoc, srcDoc));

    // ---------------------------------------------------------------- fpdf_transformpage.h

    public static int FPDFPage_GetMediaBox(nint page, float* left, float* bottom, float* right, float* top)
        => Leave(((delegate* unmanaged<nint, float*, float*, float*, float*, int>)Enter(Fn.FPDFPage_GetMediaBox))(page, left, bottom, right, top));

    public static int FPDFPage_GetCropBox(nint page, float* left, float* bottom, float* right, float* top)
        => Leave(((delegate* unmanaged<nint, float*, float*, float*, float*, int>)Enter(Fn.FPDFPage_GetCropBox))(page, left, bottom, right, top));

    public static void FPDFPage_SetCropBox(nint page, float left, float bottom, float right, float top)
    {
        ((delegate* unmanaged<nint, float, float, float, float, void>)Enter(Fn.FPDFPage_SetCropBox))(page, left, bottom, right, top);
        Leave();
    }

    // ---------------------------------------------------------------- fpdf_text.h

    public static nint FPDFText_LoadPage(nint page)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFText_LoadPage))(page));

    public static void FPDFText_ClosePage(nint textPage)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDFText_ClosePage))(textPage);
        Leave();
    }

    public static int FPDFText_CountChars(nint textPage)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFText_CountChars))(textPage));

    public static uint FPDFText_GetUnicode(nint textPage, int index)
        => Leave(((delegate* unmanaged<nint, int, uint>)Enter(Fn.FPDFText_GetUnicode))(textPage, index));

    public static int FPDFText_GetCharIndexAtPos(nint textPage, double x, double y, double xTolerance, double yTolerance)
        => Leave(((delegate* unmanaged<nint, double, double, double, double, int>)Enter(Fn.FPDFText_GetCharIndexAtPos))(textPage, x, y, xTolerance, yTolerance));

    public static int FPDFText_CountRects(nint textPage, int startIndex, int count)
        => Leave(((delegate* unmanaged<nint, int, int, int>)Enter(Fn.FPDFText_CountRects))(textPage, startIndex, count));

    public static int FPDFText_GetRect(nint textPage, int rectIndex, double* left, double* top, double* right, double* bottom)
        => Leave(((delegate* unmanaged<nint, int, double*, double*, double*, double*, int>)Enter(Fn.FPDFText_GetRect))(textPage, rectIndex, left, top, right, bottom));

    // ---------------------------------------------------------------- fpdf_doc.h

    public static nint FPDFBookmark_GetFirstChild(nint document, nint bookmark)
        => Leave(((delegate* unmanaged<nint, nint, nint>)Enter(Fn.FPDFBookmark_GetFirstChild))(document, bookmark));

    public static nint FPDFBookmark_GetNextSibling(nint document, nint bookmark)
        => Leave(((delegate* unmanaged<nint, nint, nint>)Enter(Fn.FPDFBookmark_GetNextSibling))(document, bookmark));

    public static uint FPDFBookmark_GetTitle(nint bookmark, void* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, void*, uint, uint>)Enter(Fn.FPDFBookmark_GetTitle))(bookmark, buffer, bufferLength));

    public static nint FPDFBookmark_GetDest(nint document, nint bookmark)
        => Leave(((delegate* unmanaged<nint, nint, nint>)Enter(Fn.FPDFBookmark_GetDest))(document, bookmark));

    public static nint FPDFBookmark_GetAction(nint bookmark)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFBookmark_GetAction))(bookmark));

    public static uint FPDFAction_GetType(nint action)
        => Leave(((delegate* unmanaged<nint, uint>)Enter(Fn.FPDFAction_GetType))(action));

    public static nint FPDFAction_GetDest(nint document, nint action)
        => Leave(((delegate* unmanaged<nint, nint, nint>)Enter(Fn.FPDFAction_GetDest))(document, action));

    public static uint FPDFAction_GetURIPath(nint document, nint action, void* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, nint, void*, uint, uint>)Enter(Fn.FPDFAction_GetURIPath))(document, action, buffer, bufferLength));

    public static int FPDFDest_GetDestPageIndex(nint document, nint dest)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFDest_GetDestPageIndex))(document, dest));

    public static int FPDFDest_GetLocationInPage(nint dest, int* hasX, int* hasY, int* hasZoom, float* x, float* y, float* zoom)
        => Leave(((delegate* unmanaged<nint, int*, int*, int*, float*, float*, float*, int>)Enter(Fn.FPDFDest_GetLocationInPage))(dest, hasX, hasY, hasZoom, x, y, zoom));

    public static int FPDFLink_Enumerate(nint page, int* startPos, nint* linkAnnot)
        => Leave(((delegate* unmanaged<nint, int*, nint*, int>)Enter(Fn.FPDFLink_Enumerate))(page, startPos, linkAnnot));

    public static nint FPDFLink_GetDest(nint document, nint link)
        => Leave(((delegate* unmanaged<nint, nint, nint>)Enter(Fn.FPDFLink_GetDest))(document, link));

    public static nint FPDFLink_GetAction(nint link)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFLink_GetAction))(link));

    public static int FPDFLink_GetAnnotRect(nint linkAnnot, FsRectF* rect)
        => Leave(((delegate* unmanaged<nint, FsRectF*, int>)Enter(Fn.FPDFLink_GetAnnotRect))(linkAnnot, rect));

    public static uint FPDF_GetMetaText(nint document, byte* tag, void* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, byte*, void*, uint, uint>)Enter(Fn.FPDF_GetMetaText))(document, tag, buffer, bufferLength));

    public static uint FPDF_GetPageLabel(nint document, int pageIndex, void* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, int, void*, uint, uint>)Enter(Fn.FPDF_GetPageLabel))(document, pageIndex, buffer, bufferLength));

    // ---------------------------------------------------------------- fpdf_annot.h

    public static nint FPDFPage_CreateAnnot(nint page, int subtype)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDFPage_CreateAnnot))(page, subtype));

    public static int FPDFPage_GetAnnotCount(nint page)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPage_GetAnnotCount))(page));

    public static nint FPDFPage_GetAnnot(nint page, int index)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDFPage_GetAnnot))(page, index));

    public static int FPDFPage_GetAnnotIndex(nint page, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFPage_GetAnnotIndex))(page, annot));

    public static void FPDFPage_CloseAnnot(nint annot)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDFPage_CloseAnnot))(annot);
        Leave();
    }

    public static int FPDFPage_RemoveAnnot(nint page, int index)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFPage_RemoveAnnot))(page, index));

    public static int FPDFAnnot_GetSubtype(nint annot)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFAnnot_GetSubtype))(annot));

    public static int FPDFAnnot_GetObjectCount(nint annot)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFAnnot_GetObjectCount))(annot));

    public static nint FPDFAnnot_GetObject(nint annot, int index)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDFAnnot_GetObject))(annot, index));

    public static int FPDFAnnot_SetColor(nint annot, int type, uint r, uint g, uint b, uint a)
        => Leave(((delegate* unmanaged<nint, int, uint, uint, uint, uint, int>)Enter(Fn.FPDFAnnot_SetColor))(annot, type, r, g, b, a));

    public static int FPDFAnnot_GetColor(nint annot, int type, uint* r, uint* g, uint* b, uint* a)
        => Leave(((delegate* unmanaged<nint, int, uint*, uint*, uint*, uint*, int>)Enter(Fn.FPDFAnnot_GetColor))(annot, type, r, g, b, a));

    public static int FPDFAnnot_AppendAttachmentPoints(nint annot, FsQuadPointsF* quadPoints)
        => Leave(((delegate* unmanaged<nint, FsQuadPointsF*, int>)Enter(Fn.FPDFAnnot_AppendAttachmentPoints))(annot, quadPoints));

    public static nuint FPDFAnnot_CountAttachmentPoints(nint annot)
        => Leave(((delegate* unmanaged<nint, nuint>)Enter(Fn.FPDFAnnot_CountAttachmentPoints))(annot));

    public static int FPDFAnnot_GetAttachmentPoints(nint annot, nuint quadIndex, FsQuadPointsF* quadPoints)
        => Leave(((delegate* unmanaged<nint, nuint, FsQuadPointsF*, int>)Enter(Fn.FPDFAnnot_GetAttachmentPoints))(annot, quadIndex, quadPoints));

    public static int FPDFAnnot_SetRect(nint annot, FsRectF* rect)
        => Leave(((delegate* unmanaged<nint, FsRectF*, int>)Enter(Fn.FPDFAnnot_SetRect))(annot, rect));

    public static int FPDFAnnot_GetRect(nint annot, FsRectF* rect)
        => Leave(((delegate* unmanaged<nint, FsRectF*, int>)Enter(Fn.FPDFAnnot_GetRect))(annot, rect));

    public static uint FPDFAnnot_GetVertices(nint annot, FsPointF* buffer, uint length)
        => Leave(((delegate* unmanaged<nint, FsPointF*, uint, uint>)Enter(Fn.FPDFAnnot_GetVertices))(annot, buffer, length));

    public static uint FPDFAnnot_GetInkListCount(nint annot)
        => Leave(((delegate* unmanaged<nint, uint>)Enter(Fn.FPDFAnnot_GetInkListCount))(annot));

    public static uint FPDFAnnot_GetInkListPath(nint annot, uint pathIndex, FsPointF* buffer, uint length)
        => Leave(((delegate* unmanaged<nint, uint, FsPointF*, uint, uint>)Enter(Fn.FPDFAnnot_GetInkListPath))(annot, pathIndex, buffer, length));

    public static int FPDFAnnot_AddInkStroke(nint annot, FsPointF* points, nuint pointCount)
        => Leave(((delegate* unmanaged<nint, FsPointF*, nuint, int>)Enter(Fn.FPDFAnnot_AddInkStroke))(annot, points, pointCount));

    public static int FPDFAnnot_GetLine(nint annot, FsPointF* start, FsPointF* end)
        => Leave(((delegate* unmanaged<nint, FsPointF*, FsPointF*, int>)Enter(Fn.FPDFAnnot_GetLine))(annot, start, end));

    public static int FPDFAnnot_SetBorder(nint annot, float horizontalRadius, float verticalRadius, float borderWidth)
        => Leave(((delegate* unmanaged<nint, float, float, float, int>)Enter(Fn.FPDFAnnot_SetBorder))(annot, horizontalRadius, verticalRadius, borderWidth));

    public static int FPDFAnnot_GetBorder(nint annot, float* horizontalRadius, float* verticalRadius, float* borderWidth)
        => Leave(((delegate* unmanaged<nint, float*, float*, float*, int>)Enter(Fn.FPDFAnnot_GetBorder))(annot, horizontalRadius, verticalRadius, borderWidth));

    public static int FPDFAnnot_HasKey(nint annot, byte* key)
        => Leave(((delegate* unmanaged<nint, byte*, int>)Enter(Fn.FPDFAnnot_HasKey))(annot, key));

    public static int FPDFAnnot_SetStringValue(nint annot, byte* key, char* value)
        => Leave(((delegate* unmanaged<nint, byte*, char*, int>)Enter(Fn.FPDFAnnot_SetStringValue))(annot, key, value));

    public static int FPDFAnnot_SetAP(nint annot, int appearanceMode, char* value)
        => Leave(((delegate* unmanaged<nint, int, char*, int>)Enter(Fn.FPDFAnnot_SetAP))(annot, appearanceMode, value));

    public static uint FPDFAnnot_GetStringValue(nint annot, byte* key, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, byte*, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetStringValue))(annot, key, buffer, bufferLength));

    public static nint FPDFAnnot_GetLinkedAnnot(nint annot, byte* key)
        => Leave(((delegate* unmanaged<nint, byte*, nint>)Enter(Fn.FPDFAnnot_GetLinkedAnnot))(annot, key));

    public static int FPDFAnnot_GetFlags(nint annot)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFAnnot_GetFlags))(annot));

    public static int FPDFAnnot_SetFlags(nint annot, int flags)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFAnnot_SetFlags))(annot, flags));

    public static int FPDFAnnot_GetFormFieldFlags(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFAnnot_GetFormFieldFlags))(formHandle, annot));

    public static uint FPDFAnnot_GetFormFieldName(nint formHandle, nint annot, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, nint, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetFormFieldName))(formHandle, annot, buffer, bufferLength));

    public static int FPDFAnnot_GetFormFieldType(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFAnnot_GetFormFieldType))(formHandle, annot));

    public static uint FPDFAnnot_GetFormFieldValue(nint formHandle, nint annot, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, nint, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetFormFieldValue))(formHandle, annot, buffer, bufferLength));

    public static int FPDFAnnot_GetOptionCount(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFAnnot_GetOptionCount))(formHandle, annot));

    public static uint FPDFAnnot_GetOptionLabel(nint formHandle, nint annot, int index, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, nint, int, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetOptionLabel))(formHandle, annot, index, buffer, bufferLength));

    public static int FPDFAnnot_IsChecked(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFAnnot_IsChecked))(formHandle, annot));

    // ---------------------------------------------------------------- fpdf_formfill.h

    public static nint FPDFDOC_InitFormFillEnvironment(nint document, void* formInfo)
        => Leave(((delegate* unmanaged<nint, void*, nint>)Enter(Fn.FPDFDOC_InitFormFillEnvironment))(document, formInfo));

    public static void FPDFDOC_ExitFormFillEnvironment(nint formHandle)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDFDOC_ExitFormFillEnvironment))(formHandle);
        Leave();
    }

    public static void FORM_OnAfterLoadPage(nint page, nint formHandle)
    {
        ((delegate* unmanaged<nint, nint, void>)Enter(Fn.FORM_OnAfterLoadPage))(page, formHandle);
        Leave();
    }

    public static void FORM_OnBeforeClosePage(nint page, nint formHandle)
    {
        ((delegate* unmanaged<nint, nint, void>)Enter(Fn.FORM_OnBeforeClosePage))(page, formHandle);
        Leave();
    }

    public static void FPDF_FFLDraw(nint formHandle, nint bitmap, nint page, int startX, int startY, int sizeX, int sizeY, int rotate, int flags)
    {
        ((delegate* unmanaged<nint, nint, nint, int, int, int, int, int, int, void>)Enter(Fn.FPDF_FFLDraw))(formHandle, bitmap, page, startX, startY, sizeX, sizeY, rotate, flags);
        Leave();
    }

    public static int FPDF_GetFormType(nint document)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDF_GetFormType))(document));

    // ---------------------------------------------------------------- fpdf_flatten.h

    public static int FPDFPage_Flatten(nint page, int flag)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFPage_Flatten))(page, flag));

    // ---------------------------------------------------------------- M2: page objects (fpdf_edit.h)

    public static nint FPDFPage_GetObject(nint page, int index)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDFPage_GetObject))(page, index));

    public static int FPDFPage_RemoveObject(nint page, nint pageObject)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFPage_RemoveObject))(page, pageObject));

    public static int FPDFPage_InsertObjectAtIndex(nint page, nint pageObject, nuint index)
        => Leave(((delegate* unmanaged<nint, nint, nuint, int>)Enter(Fn.FPDFPage_InsertObjectAtIndex))(page, pageObject, index));

    public static int FPDFPageObj_GetType(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_GetType))(pageObject));

    public static int FPDFPageObj_HasTransparency(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_HasTransparency))(pageObject));

    public static int FPDFPageObj_GetMatrix(nint pageObject, FsMatrix* matrix)
        => Leave(((delegate* unmanaged<nint, FsMatrix*, int>)Enter(Fn.FPDFPageObj_GetMatrix))(pageObject, matrix));

    public static int FPDFPageObj_SetMatrix(nint pageObject, FsMatrix* matrix)
        => Leave(((delegate* unmanaged<nint, FsMatrix*, int>)Enter(Fn.FPDFPageObj_SetMatrix))(pageObject, matrix));

    public static int FPDFPageObj_GetBounds(nint pageObject, float* left, float* bottom, float* right, float* top)
        => Leave(((delegate* unmanaged<nint, float*, float*, float*, float*, int>)Enter(Fn.FPDFPageObj_GetBounds))(pageObject, left, bottom, right, top));

    public static int FPDFPageObj_GetRotatedBounds(nint pageObject, FsQuadPointsF* quadPoints)
        => Leave(((delegate* unmanaged<nint, FsQuadPointsF*, int>)Enter(Fn.FPDFPageObj_GetRotatedBounds))(pageObject, quadPoints));

    public static int FPDFPageObj_GetStrokeWidth(nint pageObject, float* width)
        => Leave(((delegate* unmanaged<nint, float*, int>)Enter(Fn.FPDFPageObj_GetStrokeWidth))(pageObject, width));

    public static int FPDFPageObj_GetLineJoin(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_GetLineJoin))(pageObject));

    public static int FPDFPageObj_SetLineJoin(nint pageObject, int lineJoin)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFPageObj_SetLineJoin))(pageObject, lineJoin));

    public static int FPDFPageObj_GetLineCap(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_GetLineCap))(pageObject));

    public static int FPDFPageObj_SetLineCap(nint pageObject, int lineCap)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFPageObj_SetLineCap))(pageObject, lineCap));

    public static int FPDFPageObj_GetDashCount(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_GetDashCount))(pageObject));

    public static int FPDFPageObj_GetDashArray(nint pageObject, float* dashArray, nuint dashCount)
        => Leave(((delegate* unmanaged<nint, float*, nuint, int>)Enter(Fn.FPDFPageObj_GetDashArray))(pageObject, dashArray, dashCount));

    public static int FPDFPageObj_GetDashPhase(nint pageObject, float* phase)
        => Leave(((delegate* unmanaged<nint, float*, int>)Enter(Fn.FPDFPageObj_GetDashPhase))(pageObject, phase));

    public static int FPDFPageObj_SetDashArray(nint pageObject, float* dashArray, nuint dashCount, float phase)
        => Leave(((delegate* unmanaged<nint, float*, nuint, float, int>)Enter(Fn.FPDFPageObj_SetDashArray))(pageObject, dashArray, dashCount, phase));

    public static nint FPDFPageObj_GetClipPath(nint pageObject)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFPageObj_GetClipPath))(pageObject));

    public static int FPDFClipPath_CountPaths(nint clipPath)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFClipPath_CountPaths))(clipPath));

    public static int FPDFClipPath_CountPathSegments(nint clipPath, int pathIndex)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFClipPath_CountPathSegments))(clipPath, pathIndex));

    public static nint FPDFClipPath_GetPathSegment(nint clipPath, int pathIndex, int segmentIndex)
        => Leave(((delegate* unmanaged<nint, int, int, nint>)Enter(Fn.FPDFClipPath_GetPathSegment))(clipPath, pathIndex, segmentIndex));

    // ---------------------------------------------------------------- M2: paths

    public static int FPDFPath_CountSegments(nint path)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPath_CountSegments))(path));

    public static nint FPDFPath_GetPathSegment(nint path, int index)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDFPath_GetPathSegment))(path, index));

    public static int FPDFPathSegment_GetPoint(nint segment, float* x, float* y)
        => Leave(((delegate* unmanaged<nint, float*, float*, int>)Enter(Fn.FPDFPathSegment_GetPoint))(segment, x, y));

    public static int FPDFPathSegment_GetType(nint segment)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPathSegment_GetType))(segment));

    public static int FPDFPathSegment_GetClose(nint segment)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPathSegment_GetClose))(segment));

    public static int FPDFPath_MoveTo(nint path, float x, float y)
        => Leave(((delegate* unmanaged<nint, float, float, int>)Enter(Fn.FPDFPath_MoveTo))(path, x, y));

    public static int FPDFPath_BezierTo(nint path, float x1, float y1, float x2, float y2, float x3, float y3)
        => Leave(((delegate* unmanaged<nint, float, float, float, float, float, float, int>)Enter(Fn.FPDFPath_BezierTo))(path, x1, y1, x2, y2, x3, y3));

    public static int FPDFPath_GetDrawMode(nint path, int* fillMode, int* stroke)
        => Leave(((delegate* unmanaged<nint, int*, int*, int>)Enter(Fn.FPDFPath_GetDrawMode))(path, fillMode, stroke));

    // ---------------------------------------------------------------- M2: images and bitmaps

    public static nint FPDFImageObj_GetBitmap(nint imageObject)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFImageObj_GetBitmap))(imageObject));

    public static nint FPDFImageObj_GetRenderedBitmap(nint document, nint page, nint imageObject)
        => Leave(((delegate* unmanaged<nint, nint, nint, nint>)Enter(Fn.FPDFImageObj_GetRenderedBitmap))(document, page, imageObject));

    public static int FPDFImageObj_GetImagePixelSize(nint imageObject, uint* width, uint* height)
        => Leave(((delegate* unmanaged<nint, uint*, uint*, int>)Enter(Fn.FPDFImageObj_GetImagePixelSize))(imageObject, width, height));

    public static int FPDFImageObj_GetImageMetadata(nint imageObject, nint page, FpdfImageObjMetadata* metadata)
        => Leave(((delegate* unmanaged<nint, nint, FpdfImageObjMetadata*, int>)Enter(Fn.FPDFImageObj_GetImageMetadata))(imageObject, page, metadata));

    public static int FPDFBitmap_GetWidth(nint bitmap)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFBitmap_GetWidth))(bitmap));

    public static int FPDFBitmap_GetHeight(nint bitmap)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFBitmap_GetHeight))(bitmap));

    public static int FPDFBitmap_GetFormat(nint bitmap)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFBitmap_GetFormat))(bitmap));

    // ---------------------------------------------------------------- M2: text objects and fonts

    public static nint FPDFPageObj_CreateTextObj(nint document, nint font, float fontSize)
        => Leave(((delegate* unmanaged<nint, nint, float, nint>)Enter(Fn.FPDFPageObj_CreateTextObj))(document, font, fontSize));

    public static nint FPDFTextObj_GetFont(nint textObject)
        => Leave(((delegate* unmanaged<nint, nint>)Enter(Fn.FPDFTextObj_GetFont))(textObject));

    public static int FPDFTextObj_GetFontSize(nint textObject, float* size)
        => Leave(((delegate* unmanaged<nint, float*, int>)Enter(Fn.FPDFTextObj_GetFontSize))(textObject, size));

    public static int FPDFTextObj_GetTextRenderMode(nint textObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFTextObj_GetTextRenderMode))(textObject));

    public static int FPDFTextObj_SetTextRenderMode(nint textObject, int renderMode)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFTextObj_SetTextRenderMode))(textObject, renderMode));

    public static int FPDFText_SetCharcodes(nint textObject, uint* charcodes, nuint count)
        => Leave(((delegate* unmanaged<nint, uint*, nuint, int>)Enter(Fn.FPDFText_SetCharcodes))(textObject, charcodes, count));

    public static uint FPDFTextObj_GetText(nint textObject, nint textPage, char* buffer, uint length)
        => Leave(((delegate* unmanaged<nint, nint, char*, uint, uint>)Enter(Fn.FPDFTextObj_GetText))(textObject, textPage, buffer, length));

    public static int FPDFFont_GetIsEmbedded(nint font)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFFont_GetIsEmbedded))(font));

    // ---------------------------------------------------------------- M2: form XObjects

    public static int FPDFFormObj_CountObjects(nint formObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFFormObj_CountObjects))(formObject));

    public static nint FPDFFormObj_GetObject(nint formObject, uint index)
        => Leave(((delegate* unmanaged<nint, uint, nint>)Enter(Fn.FPDFFormObj_GetObject))(formObject, index));

    public static int FPDFFormObj_RemoveObject(nint formObject, nint pageObject)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFFormObj_RemoveObject))(formObject, pageObject));

    // ---------------------------------------------------------------- M2: text page geometry (fpdf_text.h)

    public static nint FPDFText_GetTextObject(nint textPage, int index)
        => Leave(((delegate* unmanaged<nint, int, nint>)Enter(Fn.FPDFText_GetTextObject))(textPage, index));

    public static int FPDFText_IsGenerated(nint textPage, int index)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFText_IsGenerated))(textPage, index));

    public static int FPDFText_GetCharBox(nint textPage, int index, double* left, double* right, double* bottom, double* top)
        => Leave(((delegate* unmanaged<nint, int, double*, double*, double*, double*, int>)Enter(Fn.FPDFText_GetCharBox))(textPage, index, left, right, bottom, top));

    public static int FPDFText_GetLooseCharBox(nint textPage, int index, FsRectF* rect)
        => Leave(((delegate* unmanaged<nint, int, FsRectF*, int>)Enter(Fn.FPDFText_GetLooseCharBox))(textPage, index, rect));

    public static int FPDFText_GetCharOrigin(nint textPage, int index, double* x, double* y)
        => Leave(((delegate* unmanaged<nint, int, double*, double*, int>)Enter(Fn.FPDFText_GetCharOrigin))(textPage, index, x, y));

    public static int FPDFText_GetMatrix(nint textPage, int index, FsMatrix* matrix)
        => Leave(((delegate* unmanaged<nint, int, FsMatrix*, int>)Enter(Fn.FPDFText_GetMatrix))(textPage, index, matrix));

    // ---------------------------------------------------------------- M3: forms (fpdf_formfill.h, fpdf_annot.h)

    public static int FORM_SetFocusedAnnot(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FORM_SetFocusedAnnot))(formHandle, annot));

    public static int FORM_ForceToKillFocus(nint formHandle)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FORM_ForceToKillFocus))(formHandle));

    public static int FORM_SelectAllText(nint formHandle, nint page)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FORM_SelectAllText))(formHandle, page));

    public static void FORM_ReplaceSelection(nint formHandle, nint page, char* text)
    {
        ((delegate* unmanaged<nint, nint, char*, void>)Enter(Fn.FORM_ReplaceSelection))(formHandle, page, text);
        Leave();
    }

    public static int FORM_OnChar(nint formHandle, nint page, int character, int modifier)
        => Leave(((delegate* unmanaged<nint, nint, int, int, int>)Enter(Fn.FORM_OnChar))(formHandle, page, character, modifier));

    public static int FORM_SetIndexSelected(nint formHandle, nint page, int index, int selected)
        => Leave(((delegate* unmanaged<nint, nint, int, int, int>)Enter(Fn.FORM_SetIndexSelected))(formHandle, page, index, selected));

    public static int FORM_IsIndexSelected(nint formHandle, nint page, int index)
        => Leave(((delegate* unmanaged<nint, nint, int, int>)Enter(Fn.FORM_IsIndexSelected))(formHandle, page, index));

    public static int FPDFAnnot_IsOptionSelected(nint formHandle, nint annot, int index)
        => Leave(((delegate* unmanaged<nint, nint, int, int>)Enter(Fn.FPDFAnnot_IsOptionSelected))(formHandle, annot, index));

    public static uint FPDFAnnot_GetFormFieldExportValue(nint formHandle, nint annot, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, nint, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetFormFieldExportValue))(formHandle, annot, buffer, bufferLength));

    public static uint FPDFAnnot_GetFormFieldAlternateName(nint formHandle, nint annot, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, nint, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetFormFieldAlternateName))(formHandle, annot, buffer, bufferLength));

    public static int FPDFAnnot_GetFontSize(nint formHandle, nint annot, float* value)
        => Leave(((delegate* unmanaged<nint, nint, float*, int>)Enter(Fn.FPDFAnnot_GetFontSize))(formHandle, annot, value));

    public static int FPDFAnnot_GetNumberValue(nint annot, byte* key, float* value)
        => Leave(((delegate* unmanaged<nint, byte*, float*, int>)Enter(Fn.FPDFAnnot_GetNumberValue))(annot, key, value));

    public static int FPDFAnnot_GetFormControlCount(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFAnnot_GetFormControlCount))(formHandle, annot));

    public static int FPDFAnnot_GetFormControlIndex(nint formHandle, nint annot)
        => Leave(((delegate* unmanaged<nint, nint, int>)Enter(Fn.FPDFAnnot_GetFormControlIndex))(formHandle, annot));

    public static int FPDFAnnot_SetFormFieldFlags(nint formHandle, nint annot, int flags)
        => Leave(((delegate* unmanaged<nint, nint, int, int>)Enter(Fn.FPDFAnnot_SetFormFieldFlags))(formHandle, annot, flags));

    public static int FPDFImageObj_GetImageFilterCount(nint imageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFImageObj_GetImageFilterCount))(imageObject));

    public static uint FPDFImageObj_GetImageFilter(nint imageObject, int index, void* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, int, void*, uint, uint>)Enter(Fn.FPDFImageObj_GetImageFilter))(imageObject, index, buffer, bufferLength));

    public static uint FPDFAnnot_GetAP(nint annot, int appearanceMode, char* buffer, uint bufferLength)
        => Leave(((delegate* unmanaged<nint, int, char*, uint, uint>)Enter(Fn.FPDFAnnot_GetAP))(annot, appearanceMode, buffer, bufferLength));

    // ---------------------------------------------------------------- M3: tagged PDF, text objects (fpdf_catalog.h, fpdf_edit.h)

    public static int FPDFCatalog_IsTagged(nint document)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFCatalog_IsTagged))(document));

    public static int FPDFPageObj_GetMarkedContentID(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_GetMarkedContentID))(pageObject));

    public static int FPDFPageObj_CountMarks(nint pageObject)
        => Leave(((delegate* unmanaged<nint, int>)Enter(Fn.FPDFPageObj_CountMarks))(pageObject));

    public static nint FPDFPageObj_GetMark(nint pageObject, uint index)
        => Leave(((delegate* unmanaged<nint, uint, nint>)Enter(Fn.FPDFPageObj_GetMark))(pageObject, index));

    public static int FPDFPageObjMark_GetParamValueType(nint mark, byte* key)
        => Leave(((delegate* unmanaged<nint, byte*, int>)Enter(Fn.FPDFPageObjMark_GetParamValueType))(mark, key));

    public static int FPDFPageObjMark_GetParamBlobValue(nint mark, byte* key, byte* buffer, uint bufferLength, uint* requiredLength)
        => Leave(((delegate* unmanaged<nint, byte*, byte*, uint, uint*, int>)Enter(Fn.FPDFPageObjMark_GetParamBlobValue))(mark, key, buffer, bufferLength, requiredLength));

    public static int FPDFPageObjMark_RemoveParam(nint pageObject, nint mark, byte* key)
        => Leave(((delegate* unmanaged<nint, nint, byte*, int>)Enter(Fn.FPDFPageObjMark_RemoveParam))(pageObject, mark, key));

    public static int FPDFText_HasUnicodeMapError(nint textPage, int index)
        => Leave(((delegate* unmanaged<nint, int, int>)Enter(Fn.FPDFText_HasUnicodeMapError))(textPage, index));

    public static nint FPDFText_LoadStandardFont(nint document, byte* font)
        => Leave(((delegate* unmanaged<nint, byte*, nint>)Enter(Fn.FPDFText_LoadStandardFont))(document, font));

    public static void FPDFFont_Close(nint font)
    {
        ((delegate* unmanaged<nint, void>)Enter(Fn.FPDFFont_Close))(font);
        Leave();
    }
}
