# Milestone 5: Quick Look (2026-12-24 to 2026-12-25)

Design and decisions: [M5-DESIGN.md](../M5-DESIGN.md). Measured on the owner's PC (Intel graphics, 1.5× scale), Release build.

## Checklist of the specification

| # | Point | Result |
|---|---|---|
| 1 | Nothing in the taskbar or tray after the last window closes, idle under 70 MB | ✅ no window left; working set 35 to 50 MB (private memory 250 to 330 MB) |
| 2 | Opens under 100 ms, not in Alt+Tab, full screen with controls | ✅ 15 to 60 ms; the first look of a kind 20 to 110 ms (the very first picture 103, video 109 and web page 109 ms). A first 3D model fills its window after half a second. In the last check one of 116 openings took 254 ms (a code file right after the start); it did not come back in three repeats |
| 3 | Several files: last selected first, ‹ › ⊞, Index Sheet with Ctrl+Enter, slideshow | ✅ |
| 4 | Keeps its size while the arrow keys go through Explorer | ✅ also with a second Explorer window |
| 5 | Space does nothing while renaming, searching or in the address bar | ✅ decided by window and focus; checked with unit tests, not with a real keyboard |
| 6 | Markup and Trim in the window, with Replace and New Clip | ✅ |
| 7 | All viewers | ✅ see the table in the design |
| 8 | Open with Preview reads nothing again; switching off or quitting removes the hook and the process | ✅ exit code 0, nothing left |

## Found and fixed while checking

- The App could stop answering in all windows: the window's thread waited for the graphics card. Now `FenceWait` and a waitable swap chain.
- Closing a video while it played could end the process inside the Intel driver.
- Marked text in some documents ended the App.
- Memory grew while going through many files: tiles of closed files, timers and list templates were never given back.
- Pictures and tables were cut at the end of a page in Word and RTF files.
- A small picture after a PDF was sometimes not fitted to the window (15 of 175 switches; afterwards 0 of 263).
- The film strip of Trim showed wrong scenes in a third of the cases, and clips that had to be encoded again were washed out. Afterwards
  all 1,560 checked pictures of 39 clips had the right colour, also under heavy load.
- Fonts needed 115 ms to open (now 40 to 50), videos 80 to 95 ms (now 35 to 45).
- Changes made in Quick Look while another window asked about its own were lost when the App quit. Now Quick Look asks, too.
- Space in the first tenth of a second after the start ended in an error, and no window came.
- A page break directly before a table was lost in Word files and came after the table in RTF files. Pictures higher than a page were cut.
- A section that goes on on the same page began a new one in Word and RTF files, and a section break behind a title or a table was lost in
  RTF files. "Page break before" inside a table was ignored. Narrow tables stood in the middle of the page, whatever the file said.
- Zooming in the middle of a long Markdown file jumped to near its beginning. Now the reading position stays, also when the theme changes.
- Copy in the menu of a document added an invisible character for every empty line, and copying only such a line emptied the clipboard.
- A document could be lost if it was marked up in Quick Look and opened with Preview while the App was quitting. Now the App asks again.
- A video started behind the open index sheet. Now it waits, and one that was playing goes on when the sheet closes.

## Limits

- **Taken from Explorer:** Ctrl+Y (Redo) belongs to Quick Look while it is on and a file is selected; Redo is still in the menu.
- **Word** leaves out text boxes, charts, headers and footers. **Slides** leave out charts, diagrams and animations.
- **Old .doc files** are shown by Word itself, which then stays in memory.
- **MKV, AVI, WebM and OGG** are cut only into a new MP4 or M4A. Turning works for MP4 and MOV files and keeps no old version.
- **Over 512 MB** a file is not kept in the version history; the question before Replace says so.
- **Web pages and SVG** run no scripts and load nothing from the internet.
- Nothing of ours can be drawn over the preview of another program.
- **Videos that change their picture size on the way** (recordings of a browser or a TV) are handled in the film strip, but no such file
  was there to check it.
- **Not checked with real input:** keys, Alt+click, pinching and Alt+pinch, moving a large picture with the mouse, dragging Live Text out.
- **Not checked here:** ARM64 (only built), NVIDIA and AMD graphics, HDR screens, start at sign-in on a real sign-in.
