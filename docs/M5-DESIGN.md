# Milestone 5: Quick Look

> **As implemented** (2026-12-24): §5 lists where the finished code differs from the plan in §1 to §4.

Source: the owner's `Preview_MS5.md` (2026-12-24). This file says how it is built: the new files, how they connect to Milestones 1 to 4,
and where the specification leaves a choice, what was chosen and why. Milestones 1 to 4 keep working unchanged.

## 0. Ground rules

- No new downloads outside NuGet. New packages: `Markdig` (BSD-2-Clause) and `DocumentFormat.OpenXml` (MIT), both compatible with
  the MIT licence of the App. **No FFmpeg**: Windows' own media engine trims without re-encoding and with it.
- No key press is ever stored, logged or sent. The keyboard hook keeps only the time of the last typed character (see §2).
- Automated checks use no real keyboard, mouse or pen input, and always an own `--data-root`. Every trigger has an entry for tests.
- Files are only read, except for the three explicit actions Rotate, Markup › Done and Trim › Done. Each of them records the state
  before it in the Version Store and replaces the file atomically. The exception is turning a video: that changes one number in its
  header in place, and turning it back undoes it.

## 1. New files

`PreviewClone.QuickLook` is a new library without WinUI (Windows TFM). Pure decisions are in Core, so that they can be tested alone.

| Where | File | What it does |
|---|---|---|
| Core `QuickLook/` | `QuickLookKeyPolicy` | Which key does what, for a given state. No Windows calls |
| | `QuickLookSelection` | Order of several files (last selected first), previous/next, index sheet position |
| | `QuickLookWindowSizer` | First size from the content's shape; keeps the user's size after a manual resize |
| | `QuickLookKind`, `QuickLookClassifier` | File → viewer, and which buttons the title bar shows |
| | `SlideshowClock`, `HudVisibility` | 4 s per item; controls hide after 2 s |
| | `TrimRange` | The two yellow handles: limits, shortest length, play range |
| QuickLook `Host/` | `SingleInstance` | Elects the main instance (`AppInstance.FindOrRegisterForKey`), hands files over through a named pipe |
| | `SignInStartup` | "Start at sign-in": `StartupTask` when installed, the `Run` key otherwise |
| QuickLook `Input/` | `QuickLookInputHookService` | `WH_KEYBOARD_LL` on a thread of its own |
| | `ForegroundTarget` | Explorer, desktop or a file dialog, and not an excluded program |
| | `TypingGuard` | Is the focus in a text field? Win32 focus first, then UI Automation with a time limit |
| QuickLook `Shell/` | `ExplorerSelectionReader` | Selected files through Shell COM, in order; follows changes of the selection; selects the next item |
| | `ShellFileInfo` | Icon, kind, default program ("Open with …") |
| | `ShellPreviewHandlerHost` | Finds and hosts the `IPreviewHandler` of other programs, in Windows' own isolated process |
| QuickLook `Content/` | `MarkdownDocument`, `CodeHighlighter`, `SpreadsheetReader`, `WordReader`, `SlidesReader`, `RtfReader`, `FontReader`, `ArchiveReader`, `FolderScanner`, `MediaInfo` | Read a file into a plain model. Limits on size, entries and nesting |
| QuickLook `Media/` | `MediaTrimmer`, `WaveformReader`, `MotionPhotoReader` | Trim, sound wave, the clip inside a motion photo |
| App `QuickLook/` | `QuickLookBackgroundHost` | The invisible message window; keeps the process alive; owns the hook and the prepared window; frees memory |
| | `QuickLookPeekWindow` | The floating window: title bar, sizing, item switching, full screen |
| | `QuickLookContent` | Chooses and reuses the viewer of an item; cancels the one before it |
| | `IndexSheetView`, `FullScreenSlideshowHud`, `MediaTransportBar` | Grid of all files, floating controls, media controls |
| | `MediaTrimController` | The trim mode of video and audio |
| | `QuickLookMarkup` | The inline Markup mode (Cancel / Done) |
| | `MarkdownQuickLookView`, `CodeQuickLookView`, `OfficeQuickLookView`, `FontSpecimenView`, `MediaQuickLookView`, `AudioCardView`, `InfoCardView`, `ArchiveQuickLookView`, `WebQuickLookView` | The viewers |
| App | `Program.cs` | `Main` of its own: the instance check runs before any window exists |

## 2. How it connects

- **Start.** `Program.Main` asks `SingleInstance`. If another instance runs, the files go to it and this process ends. Otherwise
  `App.OnLaunched` starts `QuickLookBackgroundHost`, then the windows as before. `--background` opens none. The key contains the data
  folder, so that test runs stay apart. All files of one "Open with" arrive together.
- **End.** `Application.DispatcherShutdownMode` is explicit. `WindowManager` reports the last closed window; the host then stays (Quick
  Look on) or ends the App (off). File › Quit Preview asks every window to close, removes the hook, finishes writes of the Version
  Store and ends the process.
- **Documents.** PDF, images and 3D are opened by the same `DocumentService` into a `PreviewDocument`, inside a `WindowSession` that
  belongs to the Quick Look window, and drawn by the same `CanvasHost` (tiles, HDR gate, glass, Live Text, 3D view). There is no second
  engine and no second D3D12 device.
- **Open with Preview.** The `PreviewDocument` moves from the session of Quick Look into the session of a full window. Engine handle,
  undo history, page, zoom and camera are part of the document, so nothing is read again.
- **Markup.** Same overlay presenter, tools and save path as the full window.

### Keys

1. The hook looks at the key first: anything but Space, Y, Escape and the arrow keys returns at once.
2. Then the foreground window: Explorer, desktop or a file dialog, and the focus inside its file list (`SHELLDLL_DefView`). A rename
   box, the address bar and the search box are other windows, so the key passes.
3. Then UI Automation confirms that the focused element is no text field, on another thread and with 50 ms at most. Windows removes a
   hook that is too slow, so without an answer in time the result of step 2 counts.
4. Space within 0.7 s after a typed character belongs to Explorer's "type to find" (`my file`) and passes.

`Ctrl+Y` is Explorer's Redo. The specification gives it to Quick Look, so while Quick Look is on, Redo in Explorer is only in its menu.

### Window

The window opens without taking the focus, so Explorer keeps its arrow keys, and Quick Look follows the selection through accessibility
events of the Explorer process. When Quick Look itself has the focus, the arrow keys move the selection in Explorer through
`IFolderView2`, without simulated input.

## 3. Order of work

1. Core logic with tests. 2. Library: selection, hook, single instance, content readers, with tests. 3. `Program`, host, lifetime.
4. Window with PDF, image and 3D. 5. The other viewers. 6. Index sheet, full screen. 7. Rotate, Markup, Trim. 8. Settings.
9. The checklist of the specification (§7 there), with measured times and memory.

## 4. Known limits before starting

- **Memory.** 50 to 70 MB is the target for the working set of the idle process. .NET, WinUI and a D3D12 device need more private
  memory than that; both numbers are measured and reported.
- **Formats.** MKV, WebM and OGG play with the codecs Windows has. What Windows cannot decode shows the information card.
- **Screenshots.** The specification refers to pictures of the video bar, the audio card, the spreadsheet and the Markup bar. Only the
  picture of the Markdown window was attached (2026-12-24); the others are built from the text.

## 5. As implemented

- **Names.** `ShellPreviewHandlerHost` became `Shell/PreviewHandler`; `SignInStartup` became `Host/RunKeyStart` (library, tested in a
  registry key of its own) and `App/Hosting/SignInStart` (chooses it or the `StartupTask` of the installed App). The inline Markup is in
  `QuickLookPeekWindow.Edit.cs`; it uses `Overlay/MarkupToolbar` and `Signatures/SignatureMenu`, which the full window now uses as well.
  Office files are shown by `OfficeQuickLookView` (Word, slides) and `SheetViewer` (spreadsheets, CSV), sound and video by `MediaViewer`.
- **Rehearsal.** The first file of a kind took up to a second, because the graphics driver and the libraries are loaded then. After a
  start without a window, the invisible window therefore shows a picture, a PDF, a code file and a Markdown file once
  (`QuickLook/Rehearsal`), and gives the memory back. Code compiled ahead of time (ReadyToRun) was measured too and gained nothing.
- **Film strip.** Windows' own thumbnail generator (`MediaComposition`) needed ten seconds for one picture and kept the file open, which
  made *Replace* fail. `Media/FilmstripReader` reads the pictures through Media Foundation instead (see *Video and sound*).
- **Settings.** There is one Settings window for all windows. It can be the last one that is open; the App then ends, if Quick Look is
  off, when it closes.
- **Sizes.** Markup makes a small window at least 1010 × 560, so that the tools have room; the old size returns afterwards.
- **PDFs** always open at their first page in Quick Look, also when the full window remembers the last one.
- **Trim.** MP4, M4V, MOV, 3GP, WMV, M4A, M4B, WMA, MP3, WAV and FLAC are cut in place or into a new clip; everything else that Windows
  plays (MKV, WebM, AVI, OGG, …) only into a new one, as MP4 or M4A.
  A file over 512 MB cannot be kept in the version history; the question says so and proposes *New Clip*.
- **Web pages** (HTML, SVG) run no scripts and load nothing from the internet.

### Opening fast

- **What a first look costs.** The window appears after 40 ms even when the contents need longer; then it shows a progress ring. Work that
  needs no window runs in the background first: reading, layout of a font sheet, the player of a video. The picture of a video is
  connected right after the window appears, because Windows needs 60 ms for that.
- **Fonts.** DirectWrite loads a font file again for every text format. All sizes of the sheet share one format, and their layouts are kept.
- **Documents.** Word and RTF files are put on pages by `DocumentPages`. The page break of WinUI (`RichTextBlockOverflow`) does not break
  in front of a picture or a table, so rows and pictures are placed whole and only text flows. Far pages are made while the reader comes
  near (`MostElementsAhead`); until then the page number says "30 of 59+". Long lists, tables and slides are made in the same way
  (`SectionList`), and pictures in documents are decoded when they become visible (`DocumentImage`).
- **Marked text** (coloured backgrounds) is placed by `TextMarks`, which counts characters the way XAML does. Wrong positions ended the App.

### Memory

- Working set at rest 35 to 50 MB. While a file is shown it is 100 to 600 MB, with 3D up to 1.3 GB, until the next rest.
- **Tiles of closed documents** are given back at once (`ICanvasRenderer.ReleaseTiles`, `CanvasHost.ForgetDocument`), and so are their texts
  (`TextLayerProvider`). Before, they waited for the limit of the cache.
- **Two rules for WinUI from C#.** A `DispatcherQueueTimer` keeps its callback, and so everything the callback refers to, for ever: use
  `UiThread.CreateTimer`, which holds its owner weakly. An `ItemsRepeater` keeps its template: call `SectionList.Close`.
- **One rule for `ItemsRepeater`.** After `GetOrCreateElement` it stays at that element until `StartBringIntoView` was called on it. Without
  that call everything is empty where the user scrolls to next (`SectionList.GoTo`).

### Video and sound

- **Order when a player ends:** pause, take it off the screen, dispose the player, then the source (`MediaViewer.End`). Setting `Source`
  to null while it plays ended the process inside the graphics driver in 3 of 8 test runs.
- **Film strip.** The picture converter of Media Foundation now and then goes on giving an old picture with the time of the new one: in a
  third of the strips inside the App. `FilmstripReader` therefore reads what the decoder makes (NV12 or P010), and `VideoPixels` scales,
  colours and turns it. A picture that is not reached within 350 ms is replaced in a second pass. The low-latency mode of the decoder
  is no way out: it mixes up the order of pictures in videos with B-frames.
- **Trim without a key frame.** `MediaTranscoder` encodes the clip again. Its default picture converter made black grey (0 became 16) on
  the graphics card; `MrfCrf444` keeps the colours exactly.
- HDR videos are cut at the key frame before the chosen moment instead, because encoding them again would lose the HDR data.

### Safety

- Files are read with limits on size, entries, nesting and time (`LimitedXmlReader`, `WatchedStream`, `FolderBoundary`), and hostile
  samples are part of the tests (`HostileContentTests`).
- **Frames.** The window's thread never blocks on the graphics card: it waits with `FenceWait`, and drawing follows the waitable swap
  chain (`ICanvasRenderer.MustWait`). `PREVIEWCLONE_GPU_REPORT=1` writes what the card was doing when it was lost.
- **After a crash** Windows starts Quick Look again without a window (`CrashRestart`), if it had run for a minute.
- **Quitting** ends the process after 3 seconds at the latest, also when a driver hangs while Windows takes the process apart.

### Zoom that fits

`CanvasHost` keeps a picture fitted until the user zooms. The scroll viewer reports the start of a two-finger gesture also when it only
corrects its own view, so the report is ignored within 200 ms after the canvas asked for a zoom.
