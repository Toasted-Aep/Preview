# M3 app-ai (key: app-ai) — handoff checklist

Owned: src/PreviewClone.App/** EXCEPT Versions/ + versioning wiring (see m3-app-versions.md). Artifacts: artifacts/m3/app-ai/.

- [x] 0 csproj: drop WinML onnxruntime.dll copy-local (target _PreviewCloneDropWinMLOnnxRuntime; DirectML.dll stays WinML 1.15.4)
- [x] 1 Ai/AiShell (readiness cache, consent, download progress) + Ai/AiSheets (consent/progress/summary/message sheets)
- [x] 2 Ai/LiveTextController (layers, I-beam, drag select, copy, ctx menu, detectors, PDF image-object click select)
      + Ai/MainWindow.Ai.cs (InitializeAi, capsule state, RemoveBackground/CopySubject/Summarize, --ai switches)
      + Ai/ClipboardWriter, Ai/SubjectCutout, Ai/PdfAiCommands (PdfImageReplaceCommand, PdfAltTextCommand)
      + XAML: RemoveBackgroundHost/Button/Shimmer, AiHintBar; CanvasHost: SetPagePickHandler/IsPickArmed/AddAdornerLayer
- [x] 2b WIRING (done, unbuilt): DI AiShell (App.xaml.cs), call InitializeAi() after CreateCanvas, ApplyAiSwitches in ApplyStartupSwitches,
      LiveTextController.SelectRange (compile error)
- [x] 3 (code) Search includes OCR: Ai/OcrSearch.cs (ShellViewModel.SearchAsync + presenter DrawSearchHits for images)
- [x] 5 (code, Ai/SettingsWindow.Ai.cs) Settings > General On-device AI card + Live Text toggle
- [x] 6 (code, Ai/InspectorWindow.Ai.cs + Ai/ImageAltTextCommand.cs) Inspector: RefreshAi (compile error) + Alt Text editor + Live Text language/tier
- [x] 7 (code) Menus: Tools Remove Background/Summarize via RemoveBackgroundMenuItem/SummarizeMenuItem, Edit Copy Subject (not Sign, not M4)
- [x] 8 Build 0 err/0 warn; screenshots via artifacts/m3/app-ai/Drive-Ai.ps1 (inputs: Make-Inputs.ps1 -> inputs/):
      m3-ai-livetext-image.png, m3-ai-livetext-scanned-pdf.png, m3-ai-removebg-cpu.png (log: tier CpuFallback ~3 s),
      m3-ai-consent-sheet.png, m3-ai-settings-card.png (--ai settings scrolls to the card). All reviewed OK.
- [x] 9 Switch-driven checks (no real input): --ai search:TEXT (m3-ai-search-ocr-image.png, m3-ai-search-ocr-scanned-pdf.png: OCR hits
      tinted, current hit orange), --ai inspector (m3-ai-inspector-livetext.png: Alt Text editor, Live Text en-GB / Built-in (CPU)).
- [ ] 10 NOT verified at runtime: real mouse drag/hover underline/context menu/Ctrl+C, Copy Subject (clipboard), PDF image-object
      Remove Background, JPEG guardrail sheet, Esc cancel, Summarize/Generate (Tier 1 absent here -> disabled/hidden with reason).
      Drive-Ai.ps1 -Phase interact sends REAL input: only on an idle desktop (has a foreground guard now).

State: DONE except item 10 (needs an idle desktop). App x64 inner-loop build 0 errors / 0 warnings after the last source edit.
Gotchas:
- The user's desktop may be in use: an unguarded real-input run once sent clicks/keys to another foreground app. Never send input without the foreground check.
- --ai needed adding to CommandLineOptions.ValueSwitches. Adorner Canvas must be clipped (TopInset, canvas bounds) or it paints over sidebar/toolbar.
- Drive-Ai.ps1 must NOT resize the window after launch (zoom stays from the original size).
- First build this session: only 3 C# errors (RefreshAi x2, SelectRange); WMC errors in MainWindow.xaml are cascades.
- No existing native PDF text select/copy in M1/M2 (overlay only probes text for redaction) -> LiveText handles native layers too.
