# PDF engine progress (layer key: pdf)

## Status (all assignment items done)
- [done] Pdf project compiles clean, 0 warnings (fixed CS4004: QpdfSecurityService class was `unsafe`; now only methods are).
- [done] Engine/handle/editor/commands/batch actions/factory/QPDF bridge/DI were already complete from the predecessor.
- [done] Runtime bug fixed: PdfiumDocumentHandle ctor read `document.PageCount` off the worker thread (threw on every open);
  the page count is now passed in from the load result.
- [done] Tests: 38 passing, 0 skipped (dotnet test + xunit exe). TestSupport/PdfFixture (assembly fixture), TestPdfFactory
  (PDFium-built fixtures), PdfByteBuilder (hand-written PDF: outline, /PageLabels, links, AcroForm, /Info, and an RC4-40 R2
  encrypted fixture so password tests run without QPDF).
- [done] scripts/Fetch-Qpdf.ps1 written and parse-checked, NEVER run. -Version (required), -Destination, -Flavor
  msvc64|msvc-arm64|mingw64, -Force, -WhatIf. Uses the GitHub API, accepts only release-download URLs, verifies against
  `qpdf-<v>.sha256`.
- [done] native/qpdf/README.md documents the script, probe order, AES-256 only, Apache-2.0, ARM64 (msvc-arm64 since 12.4.2).

## Next step
None for M1. Possible extras: tests for checkbox/radio form fields, incremental save of encrypted docs once QPDF is present.

## Gotchas
- Build+test: build src/PreviewClone.Pdf then the test csproj with `--no-restore -p:BuildProjectReferences=false`, then run
  `tests/PreviewClone.Pdf.Tests/bin/Debug/net10.0/PreviewClone.Pdf.Tests.exe -noColor` for readable failures
  (dotnet test -v:quiet hides messages).
- PowerShell tool cwd is src/PreviewClone.App; .NET file APIs need absolute paths.
- Core names: ColorRgba.HighlightYellow (not Highlight.Yellow), PdfFormFieldKind.TextField, PageRotation.Rotate90,
  PdfPageRef(Id, SourcePageIndex, SourceFilePath, Geometry, Label).
- PDFium headers ship in the package: ~/.nuget/packages/bblanchon.pdfium.win32/160.0.8179/build/native/include.
- PdfiumWorker shares one process-wide thread (ref-counted); tests use a single assembly fixture.
- QPDF release assets (checked via the GitHub API, 2026-12): qpdf-12.4.2-msvc64.zip, -msvc-arm64.zip, -msvc32.zip,
  qpdf-12.4.2.sha256 (+ .sha256.sigstore). The DLL is qpdf30.dll for 12.x.
