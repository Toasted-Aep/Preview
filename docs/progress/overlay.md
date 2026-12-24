# Overlay progress (layer key: overlay)

- [x] Model items (Model/*), style, scene graph, selection, handles layout/drag math, geometry path primitives (predecessor)
- [x] Build restored (clean, 0 warnings)
- [x] Serialization: AnnotationRecordConverter (+ AnnotationConversionInfo loss table), OverlayItemSerializer (JSON clipboard), geometry JSON converters
- [x] Geometry/OverlayOutline (item outline paths; shared by converter/hit test/builder)
- [x] Commands: Add/Delete/EditOverlayItemsCommand (gesture merge)/ReorderOverlayItemsCommand + OverlayCommands factory (Move, SetStyle, SetText, ToggleSketchRaw, SetNoteExpanded, ChangeZOrder, Paste, CopySelection)
- [x] Sketch/SketchRecognizer (untested yet)
- [x] ToolController (Interaction/ToolController.cs) + OverlayTool enum + OverlayHitTester + IOverlayPageResolver (builds clean; untested)
- [x] OverlayGeometryBuilder (Geometry/OverlayGeometryBuilder.cs: BuildItems/BuildPage/BuildItem doc-space, BuildSelectionChrome/BuildChrome/BuildPreview screen-space)
- [x] DI registration (Replace IOverlaySceneGraphFactory; TryAdd converter/recognizer/builder)
- [x] Tests: 78 passing (HandleTests, HitTestAndSceneGraphTests, ToolControllerTests, CommandTests, SketchRecognizerTests, GeometryBuilderTests, SerializationTests, ServiceCollectionExtensionsTests)

Gotchas: Matrix2D is row-vector (WPF) convention: a*b = apply a then b; CreateRotation(+deg) is clockwise on y-down screens.
PDF engine (Pdf/Engine/NativeDocument.Annotations.cs) writes Arrow/Line/Polygon as /Ink polylines (arrow head on last segment); FreeText uses Stroke as text colour, Fill as background.
Design: ToolController mutates graph live during a drag (raw primitives), returns ONE command on pointer up (execute it on the doc's UnifiedCommandStack; Execute is idempotent). Cancel restores snapshot. EditOverlayItemsCommand merges by GestureId (nudges/sliders).
Next step: assignment complete. Possible follow-ups: App wiring (ToolController per document, OverlayGeometryBuilder in Win2D presenter).
Gotcha: double-click BeginTextEdit is returned by PointerPressed (not release). InsertVertex handles beat blue bounds handles at the same spot (hit score penalty 0.25 vs 0.5).
