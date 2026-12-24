# M4 app-edit: handoff (M4-DESIGN §7, §8 editing, App side of §9; owns src/PreviewClone.App/**)

Legend: [x] done · [~] in progress · [ ] todo

- [x] 0. Read docs + m4-app-viewer / m4-export3d notes. The viewer had already done click/Alt/Alt+Shift/Shift selection
      (Scene3DViewport.Click + Scene3DDocumentView.ResolveClickSelection), Esc clear, W/E/R/Q mode buttons, the fork notice
      bar (MainWindow.ShowScene3DNotice) and TrySave3DAsync. Hooks used: Scene3DViewport.Tool (IScene3DViewportTool) + GizmoProvider.
- [x] 1. Scene3D/GizmoTool.cs: hover highlight, Move/Rotate/Scale drags (axis, plane, view ring, uniform), gray handles,
      numeric readout, Ctrl snap, Esc cancel, Alt+Drag duplicate, Shift+Drag surface snap (+ normal alignment, Ctrl disables
      alignment), pivot handle (Adjust Pivot). Each drag ends in ONE Scene3DCommand.
- [x] 2. Inspector Object / Material / Camera tabs (Views/InspectorWindow.Scene3DEdit.cs): scrubbable TRS, Constrain
      Proportions, Visible, pivot; Diffuse/Emissive/Specular(Metallic+Roughness)/Opacity with texture-bound channels dimmed
      + texture name + Reset Value; Camera Standard/Immersive fields + Lock.
- [x] 3. Save / Save As: single-layer files save in place, forked (multi-layer) files go to Save As; the view-only notice
      comes from GizmoTool/edit paths (ViewOnlyReason); the fork notice reads "Editing a copy — Save will ask where to save it."
- [x] 4. Export dialog 3D page (Views/Export3DSheet.cs) over IScene3DExportService: USD/Image/Sequence/Movie/PDF/Spatial HEIC,
      targets that are not available are disabled with a reason, progress + cancel run inside the sheet.
- [x] 5. Verified in the running App (x64 build 0 warnings/0 errors). Driver: artifacts/m4/app-edit/Run-EditE2E.ps1;
      samples: artifacts/m4/app-edit/make_edit_scene.py -> samples/edit-scene.usda, crate.png, edit-layered.usda.

## Verified (3D-STATE / 3D-EXPORT log lines, 2026-12-20)
- Gizmos: move X (+undo/redo), rotate Y, scale X + uniform, view ring, pivot drag + Reset Pivot, Esc-cancelled drag
  (no change), 6 undos back to clean (dirty=False, prims 22).
- Surface snap: Ball Shift-dragged onto Table -> t=(1.6,0.8,0) "Move to Surface" (after the ray/triangle edge-tolerance fix).
- Alt+Drag duplicate: /World/Ball_copy selected, prims 22->24, one undo removes it.
- Selection (test clicks through Scene3DViewport.ClickForTest): click group /World/Crate -> second click /World/Crate/Box;
  Alt-click /World/Table/Top; Shift-click adds /World/Ball; Alt+Shift-click -> /World/Looks/CrateMat + Material tab; Esc clears.
- Inspector via UIA: Translate X = 2.5 ("Translate"); Reset Value (Diffuse) detaches crate.png (bound=[] then restored by
  undo); Focal length 50 ("Change Camera") + undo.
- Save in place: moved Crate, save -> dirty=False, relaunch shows t=(0.834,0,1.093); the .usda holds the new translate.
- Fork: edit-layered.usda edit -> forked=True + notice; saveas forked-copy.usda -> reopened with the edit.
- Export: render.png, scene.usdz (reopens), page.pdf, stereo.heic (Stereo Immersive camera, 2 frames, hardware encoder),
  13-frame PNG sequence and 49-frame MP4 from turntable-scene.usda.
- Screenshots: artifacts/screenshots/m4-edit-*.png (gizmo modes light+dark, selection modes, Inspector Object/Material/
  Camera light+dark, Reset Value, export pages, fork notice light+dark).

## Not verified
- View-only notice: only reachable when the native engine is missing (ARM64 or no pv3d.dll); code path is the same
  InfoBar as the fork notice.
- The export format drop-down list could not be captured (UIA expand only worked once and PrintWindow misses popups).

## Gotchas
- Session edits are a native LIFO undo list: live previews MUST be reverted (newest first) before committing the
  Scene3DCommand, else undo only pops the commit (GizmoTool.RestoreAsync).
- USD lens values are tenths of a scene unit (mpu=1: focalLength 0.35 = 35 mm); SceneCamera converts.
- Static stages report a non-finite view.TimeCode: Scene3DRenderSettings.TimeCode must be null then.
- Only one ContentDialog at a time: export progress runs inside the options sheet (primary click keeps it open).
- The USD flavour of an export follows the picked file's extension (UsdExportOptions rejects a mismatch).
- CPU surface-snap ray cast needs a small barycentric tolerance or rays through a shared quad edge miss.
- PowerShell vars are case-insensitive ($shots vs $Shots); the driver uses $shotDir.
- Driver: -Shots "mark=file.png|mark=inspector:file.png|mark=invoke:Button|mark=set:Name:value|mark=expand:Name|
  mark=screen:file.png"; -Reuse keeps the work dir (reopen tests); steps: see MainWindow.Scene3D.Edit.cs Run3DStepsAsync.

## Core change requests
- Add GetTransformAsync(primPath) and GetMaterialChannelAsync(materialPath, channel) to IScene3DSession (the App casts to
  the concrete Scene3DSession today).
