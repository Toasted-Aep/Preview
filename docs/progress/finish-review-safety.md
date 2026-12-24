# finish-review-safety (reviewer, read-only) - handoff
State: DONE. Findings returned to the orchestrator (structured output), not stored here.
- [x] lazy PDF open / scanner vs save rule, search VM, dark-highlight pass, multi-frame save, HDR blend, 3D restore/reload/previews
- [x] probe: artifacts/finish/review-safety/probe (foreign FreeText/Note import colours; build: dotnet build -nologo -v:quiet; run bin/Debug/net10.0/PreviewClone.Pdf.Tests.exe)
Gotcha: probe AssemblyName = PreviewClone.Pdf.Tests for InternalsVisibleTo (same trick as artifacts/finish/pdf-search/bench).
