# finish review-spec (reviewer, read-only for product code)
State: DONE (findings returned to the orchestrator as structured output).
- [x] search list: no results / results / sort / select / clear / View menu / dismiss + rotate / revert (light + dark)
- [x] 3D: Revert To entries (usda, ply), ARM64 message (--3d-simulate-arm64)
- [x] screenshots read: finish-dark-highlights-dark, finish-search-sidebar-dark
Probes + logs: artifacts/finish/review-spec/ (Review-Search.ps1, Review-SearchRevert.ps1, Review-RevertMenu.ps1,
Review-SearchScroll.ps1, LiveRegionControl.ps1; data roots under work/). No App/testhost left running.
Gotcha: the managed UIA client's LiveRegionChanged subscription in PowerShell received 0 events even from a WPF control
window, so it cannot prove or disprove live-region announcements.
