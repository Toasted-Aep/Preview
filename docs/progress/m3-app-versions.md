# M3 app-versions (key: app-versions) — handoff checklist

Owned: src/PreviewClone.App/Versions/** + hooks: File > Revert To menu, Settings > General "Default Save Behaviour" card,
Auto-Save wiring (ShellViewModel save/close/subtitle, MainWindow deactivate), open/save/restore hooks.

- [x] 1 Versions/VersioningShell (singleton, App.xaml.cs): Auto-Save attach/detach, tracker open/close, status, revert targets
- [x] 2 Versions/AutoSaveRedactionGuard (decorator, App.xaml.cs) + ApproveExplicitSave in DocumentService.SaveAsync/SaveAsAsync
- [x] 3 Hooks: Versions/ShellViewModel.Versioning.cs (partial) + small edits in ViewModels/ShellViewModel.cs (Subtitle, Register on open /
      New from Clipboard, SaveAsync -> TrySaveVersionAsync, ConfirmCloseDocumentAsync -> TryAutoSaveOnCloseAsync, Unregister, Dispose)
- [x] 4 File > Revert To submenu: Versions/MainWindow.Versions.cs BuildRevertToMenu (MainWindow.Toolbar.cs File menu; Save label =
      SaveMenuText "Save a Version" in Auto-Save; inspector lock toggle -> VersioningShell.EditableMode)
- [x] 5 Version History browser hosted over RootGrid (MainWindow.Versions.cs); MainWindow.xaml.cs: Accel guard, deactivate flush, close browser on window close
- [x] 6 Settings card enabled (Views/SettingsWindow.cs "Default Save Behaviour")
- [x] 7 Verified with artifacts/m3/app-versions/Drive-Versions.ps1 -Phase all (+ -Phase settings): explicit saves, Edited subtitle,
      Revert To menu, Last Saved discard sheet + revert, browser (PDF + PNG, arrow keys, Esc), Restore, Restore a Copy,
      Auto-Save debounce (not saved at 2 s, saved by 8 s), close without prompt saves, Ctrl+S Save a Version. Shots: artifacts/screenshots/m3-versions-*.png
- Test switches added: --save-behaviour explicit|auto, --versions (Hosting/CommandLineOptions.cs, MainWindow.Canvas.cs one line).

State: DONE. App x64 inner-loop build 0 errors / 0 warnings (last build after final edit).
Not exercised at runtime: staged-redaction exception (code path only), encrypted-PDF auto-save.

Gotchas:
- App build needed aliases for DispatcherQueueTimer/VirtualKey/Shapes (Windows.System + Shapes.Path ambiguities).
- XamlCompiler WMC errors in MainWindow.xaml are cascades of a C# error — look for the CS error.
- An unreferenced DispatcherQueueTimer (local variable) was collected and never fired: keep timers in a field.
- SendKeys only reach the app after a real click into it (driver's Click-At); a click into a preview pane takes arrow keys away from the timeline.
- Verification writes versions to the real %LocalAppData%\PreviewClone\Versions (paths under artifacts/m3/app-versions/work); old chains stay listable by path.
