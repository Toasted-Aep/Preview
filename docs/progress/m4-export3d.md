# M4 export3d — handoff (M4-DESIGN §9 engine side)

Owns src/PreviewClone.Scene3D/Export/**, tests/PreviewClone.Scene3D.Tests/Export/** (+ csproj lines: CsWin32 ref/AdditionalFiles
in Scene3D.csproj, test ProjectReferences to Imaging/Pdf/Rendering/Rendering3D for real round trips).
Legend: [x] done · [~] in progress · [ ] todo

- [x] 1. CsWin32 Media Foundation interop (Export/Interop/NativeMethods.txt/.json, allowMarshaling=false)
- [x] 2. Options/result records + IScene3DExportService + Scene3DExportService (USD/image/sequence/movie/PDF/spatial)
- [x] 3. MF: Mp4VideoWriter (sink writer, NV12, HW encoder), MOV ftyp rebrand, MediaFoundationVideoReader (verify)
- [x] 4. HEIF: IsoBmff reader/writer, HEVC via sink writer -> temp MP4 -> hvcC + sample, ster group, XMP; HevcDecoder (MFT)
- [x] 5. DI line in AddPreviewCloneScene3D
- [x] 6. Tests: Export/UsdAndImageExportTests (12) + MovieAndSpatialExportTests (9) = 21 PASS, 0 skip (2026-12-20):
      MP4/MOV read back via MF source reader, HEVC both eyes decoded by MF decoder MFT, PDF rendered by Pdfium, WARP PNG

Next step: DONE (full Scene3D suite 107/107 via dotnet test, 2026-12-20). App dialog page = app-edit engineer:
  resolve IScene3DExportService from DI; GetAvailability(target, session) / GetImageFormatAvailability for disabled states +
  reasons; GetUsdConversionWarning; Scene3DRenderSettings(camera,w,h) or FromSceneCamera(snapshot, path, time); for Storm
  exports register Scene3DExportServiceOptions{ConfigureRenderer = (r,s) => ((D3D12Scene3DRenderer)r).SetExternalFrameProvider(...)}
  before AddPreviewCloneScene3D.
Run: build tests project, then tests/PreviewClone.Scene3D.Tests/bin/Debug/net10.0-windows10.0.26100.0/PreviewClone.Scene3D.Tests.exe -class PreviewClone.Scene3D.Tests.Export.<Class>
Gotchas:
- CsWin32 0.3.371 (pinned, cached): types in Windows.Win32.Media.MediaFoundation, class Windows.Win32.MfNative; struct COM methods
  return void and THROW (ThrowOnFailure) -> catch COMException.HResult for MF_E_TRANSFORM_NEED_MORE_INPUT; GUIDs are static readonly.
- Native transforms are computed at the snapshot time (NativeSceneTransforms ignores the time arg) -> exports call
  session.SetTimeAsync per frame and restore the original time.
- Storm export needs D3D12Scene3DRenderer.SetExternalFrameProvider (Rendering3D API) -> Scene3DExportServiceOptions.ConfigureRenderer hook.
- PDF engine in tests needs an IOverlaySceneGraphFactory (tests register InMemoryOverlayFactory).
- HRESULT constants are on Windows.Win32.Foundation.HRESULT (not MfNative); IMFActivate.ActivateObject(Guid*) returns void*.
- MF writes ftyp 'mp42'; MOV = in-place rebrand to 'qt  ' (same size) and MF still reads it (test).
