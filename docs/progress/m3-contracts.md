# M3 contracts (key: contracts) — handoff checklist

- [x] 1 Core contracts (M3-DESIGN §1) — written, Core builds 0 warnings. Files: Geometry/{QuadD,CubicBezier,BezierContour},
      Abstractions/Vision/{VisionPorts(upd),OcrTypes,SegmentationTypes,ModelTypes,TextLayer}, Vision/{DataDetector,DataDetection,
      TextNormalization,TextSelection,OcrGeometry}, Abstractions/Forms/*, Forms/{AutoFillKeywords,AutoFillMatcher},
      Abstractions/Signatures/*, Signatures/{CatmullRom,BezierFitter,StrokeOutliner,SignatureNormalizer,SignatureGeometry},
      Abstractions/Persistence/{PersistencePorts(upd),VersioningTypes}, Versioning/{RetentionPlanner,AutoSaveEligibility},
      Abstractions/Pdf/PdfImageObjectTypes + init props on AnnotationRecord, PdfFormFieldInfo, PdfSaveOptions, ExportJobSpec,
      PreviewPreferences (+Sanitize), PersistenceMode doc.
- [x] 2 Skeleton projects Vision/Versioning/Vault + tests + slnx + App refs/calls — restored + built clean (App build pending)
- [x] 3 Core tests tests/PreviewClone.Core.Tests/M3/* (113 cases) — full Core suite 788/788 pass
- [x] 4 ARCHITECTURE §9 + guardrail, MILESTONES M3 table
- [x] 5 Acceptance: slnx build 0/0 (twice), dotnet test slnx 1265 pass / 1 skip (Core 788, Vision/Versioning/Vault 1 each)

Next step: DONE. Layer engineers take over (Vision, Versioning, Vault, Pdf, Overlay, App).
Gotchas:
- Bash tool: sed replacement "\u" uppercases (GNU); python heredoc escapes unreliable -> write python scripts to scratchpad file.
- WinAppSDK 2.7 ML (Microsoft.Windows.AI.MachineLearning 2.5.96) already puts onnxruntime.dll + DirectML.dll in App output.
- App output: ONE onnxruntime.dll but it is WinML 1.28.3 (silent SDK conflict resolution, higher file version) not ORT 1.24.4;
  onnxruntime_providers_shared.dll 1.24.4; DirectML.dll from WinML 1.15.4. Reported in ARCHITECTURE §9 (Vision/App owner fixes).
