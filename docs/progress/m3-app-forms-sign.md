# M3 app-forms-sign (key: app-forms-sign) — handoff checklist

Owned: src/PreviewClone.App/** EXCEPT Versions/** + versioning wiring (m3-app-versions.md) and Ai/** + AI wiring (m3-app-ai.md).
My files live under src/PreviewClone.App/Forms/** and src/PreviewClone.App/Signatures/** (+ small hooks elsewhere). Artifacts: artifacts/m3/app-forms-sign/.

- [x] 1 Explore: Form Filling row, overlay presenter/tools, OverlayCommands (PlaceSignature/FillFormField(s)), DI of IFormFieldService/vault/personal store
- [x] 2 (code, unbuilt) Forms/FormFillingController + FormSlot + MainWindow.Forms.cs (row XAML: FormFillingStatus, AutoFillButton); CanvasHost.AddInteractiveLayer/InvalidateContent/GetVisibleDocumentRect. AcroForm WinUI editors over widgets (text/multiline/comb/maxlen, checkbox, radio, combo, list), Tab order, follow zoom/scroll
- [x] 3 (code, unbuilt) Flat forms: DetectFormFieldsAsync, accent outlines, click-to-type FormTextItem, checkbox toggle, comb, double-click manual field
- [x] 4 AutoFill button + chips; Settings > General Personal information card (Forms/SettingsWindow.Forms.cs, ShowPersonalInfo)
- [x] 5 Signatures/: MainWindow.Signatures.cs, SignatureCaptureSheet, SignatureCamera (ISignatureCamera, MediaCapture, DeniedSignatureCamera), SignatureVisuals, SyntheticSignature. Sign menu (vault thumbnails, Create..., Manage...), capture sheet (Pen / Camera / Image file), placement + colour
- [x] 6 Settings > General Signature Vault sync folder + passphrase card
- [x] 7 Remove M3 disabled tooltip leftovers (Sign); M4 stays disabled
- [x] 8 Build x64 0 err; fixtures (flat-form + AcroForm PDFs, signature PNG); screenshots m3-forms-*.png, m3-sign-*.png

State 2026-12-13: App x64 inner-loop build 0 err / 0 warn with all code above.
Item 8: inputs via artifacts/m3/app-forms-sign/make_inputs.py (flat-form.pdf, acroform.pdf) + Drive-FormsSign.ps1 (-Phase forms|sign; isolated --vault-root work\vault; signature-photo.png generated). Forms shots taken+reviewed (acroform OK, flat 9 fields OK, chip OK); fixes after review: Name label (row label from native text), AutoFill status hold, settings grid width.
2nd full run (-Phase all) after fixes: autofill fills 5 (Name now OK, status hold OK). Fixes after sign review: thumbnail scales geometry (no Viewbox), Description default item, Begin focus, custom ink swatch, photo fixture loops narrower.
Run 2 shots reviewed (12 files m3-forms-*.png / m3-sign-*.png). State: DONE. No App test project exists (no unit tests for App code); real-input checks (typing, Tab, mouse drawing, double-click, corner drag, Settings save) not exercised.
Live Text input is disabled while Form Filling is open (wrapper in Forms/MainWindow.Forms.cs, not an edit of Ai/).
Switches added: --forms open|acro|flat|autofill|chip|settings, --sign ..., --vault-root <dir> (App.xaml.cs registers VaultStorageOptions(dir)).

Gotchas (inherited, verified by predecessors):
- XamlCompiler WMC errors in MainWindow.xaml are cascades of a C# error — look for the CS error.
- Keep DispatcherQueueTimer in a field. Adorner Canvas must be clipped. Never send real input without a foreground check.
- --ai/--versions switches live in Hosting/CommandLineOptions.ValueSwitches.
- A lambda '(_, args) => { _ = Task... }' makes '_' a real parameter (CS0029): name parameters when the body uses discards.
