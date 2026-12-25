# Logos, Appearance, installer, and the last fixes for slow PDFs (2026-12-24)

## Done
- **Logos follow light and dark**, live: `Services/AppearanceService` (theme of every window, title bar, icons) and `Services/AppIcon`.
  A window has two icons: Windows draws the small one in the title bar and the big one in the taskbar, so they switch separately. The
  taskbar's mode is `SystemUsesLightTheme`; its registry key is watched (`--windows-mode-key` gives tests a key of their own).
- **Settings › General › Appearance** (`PreviewPreferences.Appearance`). `--theme` still wins. Checked by comparing every window after a
  live switch with one started in that mode: identical for the welcome screen, a PDF with the Markup toolbar, an image with Adjust Color,
  a 3D scene and the Inspector.
- **Settings missing in an older file became zero or "off"** instead of their default (source-generated JSON sets `init` properties that
  are not in the file). `StoredJson.ReadAsync` fills them in; used for `settings.json` and `shell.json`.
- **Installer** (MSIX): `src/PreviewClone.App/Package`, `scripts/New-InstallerPackage.ps1`, `scripts/Install-Package.ps1`. Built apart from the
  normal App (`-p:PreviewClonePackage=true`, `bin/package`, `obj/package`). AppData is not virtualised, so signatures and versions are
  shared with the App run from a folder and survive an uninstall. Checked with a temporary registration (Developer Mode): start, icon in
  Start, "Open with" for PDF, JPEG and USD.
- **The App is called "Preview"** (0.1.1, 2026-12-25) wherever people see it: menus, sheets, Start, Settings, `Preview.exe`, the files
  of the installer. Internal names stay "PreviewClone", because changing them would lose data or stop updates: the package identity and
  the subject of its certificate, the AppData folders, the private keys in PDF and USD files, namespaces and project folders.
- **Closing a window kept no edits of a slow but healthy PDF** (F1): `SlowPdfPolicy`, `ShellViewModel.CloseSave`.
- **Stopping a stuck PDF could freeze the App**: .NET bound imports for the first time while the lost thread was suspended holding the
  heap lock. `StuckThread.Rehearse` does everything once on a harmless thread first.
- **Solution builds locked their own files**: the App removed `Platform` from its references also in solution builds, so every library
  was compiled twice at the same time.

## Known limits
- "Open with" on several files at once passes only the first one to an installed App (Milestone 5 replaces this path).
- Print hands the file to the default program's print command. If Preview itself is the default program, there is none.
- The ARM64 package was not built.
