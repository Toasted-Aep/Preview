# Gaps round: imaging (animated GIF/WebP saves, 16-bit integer images, gain map under markup)

Owner of: `src/PreviewClone.Imaging`, `src/PreviewClone.Export`, the image parts of Overlay and Rendering, the App's image/frame code.
Reference copy of the sources before this round: `artifacts/gaps/before` (read only).

## Status: all three items done
- Item 1 (animations): `Codecs/Animation/*`; tests `AnimationRoundTripTests`, `AnimationSaveTests`; App check done.
- Item 2 (16-bit integers): Core formats and maths (`SixteenBitPixels`), codecs, transforms, resampler, adjustments (CPU and GPU),
  subject cutout, canvas, clipboard, export sheet; tests `SixteenBitPixelsTests`, `SixteenBitImageTests`, `SixteenBitSaveTests`,
  `SixteenBitRenderingTests`, and one small test class each in Pdf, Vision, Vault and Rendering3D; App check done.
- Item 3 (gain map under markup): `Export/Internal/GainMapMarkup.cs`, called by `ImageRenditionBuilder`; tests
  `GainMapMarkupSaveTests`, `GainMapEncodingTests`; App check done on the SDR display (map read back from the saved file).

## Fix round (2026-12-23, review findings F2, F4, F5, F6)
- **F2, 16-bit pictures over 268 megapixels.** One pixel buffer is one array of at most 2 GB. When 16 bits do not fit, the picture opens
  with 8 and the App says so. The document is marked (`ImageDocState.IsDepthReduced`) and `ReducedDepthPolicy` (Core) decides the
  rest: the first edit makes it an "Edited copy", Save asks for a place, Auto-Save and versions leave the file alone, undoing every
  edit ends the copy. `DocumentPersistenceService` and `ExportService` refuse to write over the 16-bit file themselves, also through
  another spelling of its path or a hard link. The new file has 8 bits, and the App says that after the save.
- Running out of memory while a picture is opened, edited, saved, exported or copied is an `ImageTooLargeException` with a message
  for the user (the App lets an `OutOfMemoryException` end it). The document and the file stay as they were.
- The limit is `ImageBufferLimit`: `Use(bytes)` in tests, `--image-buffer-limit <bytes>` in the App.
- **F4, PSD with partly transparent pixels.** The merged image of a PSD holds its colours blended with white; Magick.NET wrote them
  plain but removes the white when it reads, so every save changed them. `Codecs/PsdTransparency.cs` now writes the merged image over
  white and the plain picture as one layer, and reads the layer when it is the whole picture. Gray files too.
- **F6, File > Close Window dropped unsaved edits without a question.** `Window.Close()` raises no `Closing` event. Every way to close
  a window now goes through `MainWindow.RequestClose`.
- **F5, a window that stayed open once after a save.** Two races were found by reading and removed: closing while a save was still
  running asked about changes that were being saved, and the App marked the document as saved a second time after the save, which hid
  an edit made meanwhile. Closing now waits for a running save or edit. Whether the first race was the cause of the one run is not
  proven.
- Tests: `ImageBufferLimitTests` (Core), `LargeImageLimitTests`, `PsdTransparencyTests` (Imaging), `ReducedDepthSaveTests`,
  `PsdSaveTests`, `SavedStateTests` (Export).
- App runs (UI Automation, `artifacts/gaps/fiximg/Check-App.ps1`): a real 20,000 x 13,900 picture (278 MP, 986 MB) opened, turned, undone,
  turned and saved as a copy through the system's Save dialog; the copy was checked row by row without the App's code and the original
  kept its hash; peak 9.5 GB of memory. With the switch and small pictures: the notice, the copy, refusal over the original, Auto-Save,
  restoring a version, Copy Subject, two pictures in one window. Closing: title bar and menu, Cancel, Save, several tabs, an open Export
  sheet, 3D scenes, and 26 runs of rotate, save and close (13 of them while the save was running), all closed.

## Second fix round (2026-12-23, review findings R2-1, PSD-LAYERS, R2-8, R2-9)
- **R2-1, closing one tab wrote another one.** The question about unsaved changes named one document and saved the active one. Reproduced
  with the old build: with a save running, closing `a.pdf` and `b.pdf` asked about `a.pdf` and wrote `b.pdf`; closing the same tab twice
  asked again after it was gone; tabs and window together asked about `a.pdf` a third time. The decisions now live in Core without any
  WinUI type (`Session/DocumentWorkTracker`, `DocumentSaveFlow`, `DocumentCloseFlow`): every save gets its document, there is one close
  request per tab and per window at a time, and after every wait and every queued sheet the flow looks again whether the document is
  still open and still edited. `ShellViewModel.CloseSave.cs` is the thin App side.
- The same pattern (wait, then use the active document) was removed from Save As, Export, Share, version restore, Rename, Move, Tags,
  Crop, Adjust Size, Adjust Color, erase, insert, page changes, Remove Background, AutoFill, signatures and the redaction drag.
- Tests: `CloseAndSaveFlowTests` (35, one of them with 400 random orders of events, on a single-threaded pump). Faulty copies of an
  earlier state of the flow were all caught but one, which behaves the same. In the App: the three runs above, Cancel in the middle of
  closing a window, closing the tab that is being saved, two close clicks during a save, Save in a second tab during a save.
- **PSD-LAYERS, a save removed what the App does not show.** `ReducedDepthPolicy` became `ProtectedFilePolicy`: the same "Edited copy",
  Save asks for a place, no Auto-Save, last check in `DocumentPersistenceService` and `ExportService`. What a file holds besides the
  picture is found when it is opened (`Codecs/FileContentInspector.cs`, headers only) and kept in `ImageDocState.FileOnlyContent`.
  The next section lists it per format.
- **Floating-point TIFF.** The TIFF encoder of Windows has no floating-point samples: an HDR picture was clipped at white and saved as
  16-bit integers in its own file. It is now written with 32-bit floating point. TIFF files with 16-bit floating point opened with
  wrong tones (0.5 as 0.22), because Windows takes them for integers; Magick.NET reads them now.
- **DDS with mip levels** opened as one frame per level and could not be saved. The levels are no frames any more; the encoder makes new
  ones when both sides are powers of two.
- **R2-8.** Floating-point pictures keep 16-bit tones in PSD (merged image and layer) and JPEG 2000: 1,001 of 1,001 steps instead of 237.
  PNG, TIFF and JPEG XR did already.
- **JPEG 2000 lost its ICC profile** with every save, so an Adobe RGB picture got duller. The profile is written into the header now
  (`Codecs/Jpeg2000Profile.cs`).
- **R2-9.** Thumbnails are scaled down row by row (`Core/Color/DisplayPixels`), without an 8-bit colour copy of the whole picture.
- Tests: `ProtectedFilePolicyTests`, `DisplayPixelsTests` (Core), `FileOnlyContentTests`, `EncodeTests` (Imaging), `FileOnlySaveTests`,
  `MetadataSaveTests` (Export; saved files read by MetadataExtractor). Every file is generated (`TestSupport/ContainerFiles.cs`).
- App runs: a PSD with two layers turned (notice, "Edited copy", Save proposes "art (flat copy).psd", original unchanged, the copy then
  saves in place), and with Auto-Save on: a plain TIFF is written, the PSD and a photo with a video are left alone.

## What a save in place does with the rest of a file
"Copy" means: the first edit makes an "Edited copy", Save asks for a place and the original stays. Everything else is saved in place.

| Format | Copy, because a save would remove it | Kept | Dropped without a message |
|---|---|---|---|
| All | | pixels; ICC profile, but not in BMP, TGA, ICO, DDS, OpenEXR and Radiance HDR; resolution in JPEG, PNG, TIFF, BMP, PSD and JPEG XR | tags the lists below do not name, thumbnails inside the file |
| PSD | layers, masks, text, effects, a single layer that is not simply the picture; saved selections and spot colours; CMYK, Lab, duotone, multichannel; 32 bits | IPTC, XMP, EXIF, copyright note and address | paths, guides, slices, print settings, thumbnail; name of a single plain layer; PSB is written as PSD |
| TIFF | Photoshop layers; extra channels beside transparency; smaller versions, mask pages, sub-pictures, ImageJ and MetaMorph stacks; position on a map; CMYK, Lab | title, author, copyright, camera, dates, EXIF, place, XMP, IPTC, rating, Windows' title and comments, page names; pages with their own size and depth | private tags, the original compression, tiles and byte order, the kind of page; maker notes stay but may point to the wrong place |
| JPEG | further pictures (second view, portrait depth, gain maps the App cannot read, probably the older ones of iPhones: no such file was at hand); a video; CMYK | EXIF, XMP, IPTC, comments, Ultra HDR gain map | previews for camera screens, proof of origin (C2PA), FlashPix, unknown application segments; quality is that of the App |
| PNG | animation (APNG), Fireworks layers | text, EXIF, XMP, other programs' chunks marked as safe to copy | time of the last change, palette, chunks marked as unsafe to copy |
| GIF | | frames, delays, loop count, comments, XMP | text shown by the player (plain text extension), palettes, application data |
| WebP | | EXIF, XMP, animation | unknown chunks; lossless files are written with the App's quality |
| JPEG 2000 | more than four components, several pictures, CMYK | 16 bits | EXIF, XMP and other boxes; lossless files are written with the App's quality |
| OpenEXR | other channels (depth, render passes), several parts, deep data, 32-bit channels | | attributes, tiles, the original compression |
| Radiance HDR | | | header lines (exposure, view, software) |
| JPEG XR | | depth | EXIF and XMP |
| DDS | cube maps, texture arrays, volumes | mip levels are made again (sides that are powers of two) | the original compression (always DXT5, which changes colours slightly with every save); other mip levels |
| ICO | sizes that could not be decoded | every size that was decoded | the point of a cursor (.cur) |
| TGA, BMP | | | comments and developer data |

- A HEIC with a gain map becomes a copy as well, where Windows can write HEIC at all (not on this PC, so not tried).
- The preview inside EXIF data is removed, because it shows the picture before the edit, also what was cropped away.
- The recognition reads what the file says about itself. A program that keeps layers in a private tag nobody documents is not noticed.

## Design decisions
- 16-bit integers: `Rgba16Straight` (R,G,B,A `ushort`, encoded like the 8-bit formats, straight alpha: premultiplying would lose
  precision) and `Gray16` (one `ushort`). Neither is floating point, so nothing treats them as linear or HDR.
- Markup on 16-bit frames is rasterized on a transparent 8-bit layer and composited, so uncovered pixels stay bit-exact.
- Save writes the frames' own depth (`KeepFrameDepth`); an opaque 16-bit picture is written without an alpha channel, an opaque
  gray one as gray.
- Display: opaque 16-bit frames up to 128 MiB go to the GPU as they are; larger or transparent ones are narrowed tile by tile.
- 8-bit by design: PDF images (PDFium), recognisers, signature capture (float), 3D textures, thumbnails.
- GIF: a frame is disposed to background only when a pixel that is opaque in it becomes transparent in the next one. Loop count is
  carried from open to save.
- Gain map: neutralised in the written rendition, not in the document (the markup stays editable). A texel takes the largest
  coverage of the pixels that sample it; averaging left a glow on thin strokes. A map whose range has no neutral value gets a
  wider range, with new metadata. Re-encoded maps use JPEG quality 1.0 and 4:4:4 (worst error 1 code gray, 4 codes colour).

## App check (UI Automation only, isolated data root)
`artifacts/gaps/imaging`: `make_fixtures.py`, `Check-Imaging.ps1` (open, Rotate, Save, Export sheet), and readers that do not use the
App's code: `Verify-Wide.ps1`, `Verify-Markup.ps1` (WPF), `check_gif.py`, `check_png.py` (standard library).
Save As without the file picker: `--e2e saveas:<path>` (`Versions/MainWindow.E2E.cs`).

## Known limits
- 16-bit CMYK TIFF is converted to 8-bit RGB by WIC; it is edited as a copy.
- An OpenEXR file one pixel wide or high cannot be read (ImageMagick calls it corrupt), also one the App wrote.
- Save As to an 8-bit format (JPEG, GIF, BMP) rounds; the App says so after the save (`DocumentSaveResult.Note`), the Export sheet before it.
- A gray ICC profile cannot describe colour: gray + alpha, or gray with coloured markup, is saved without it.
- If a gain map's SDR and HDR offsets differ, the difference stays under the markup (Ultra HDR writers use equal offsets).
- The boost itself was computed, not seen: this PC has no HDR monitor.
- Memory, private bytes, one run each, 4960 x 7016 px, old App -> new App: colour open 1,522 -> 1,873 MB, rotated 1,669 -> 2,556 MB,
  12 s after a save 1,884 -> 3,258 MB; gray open 1,530 -> 1,140 MB, rotated 2,219 -> 1,550 MB, saved 2,161 -> 1,810 MB.
- Pictures over 268 megapixels with 16 bits per channel are edited with 8 (the high byte, as Windows decodes them). Gray ones have room
  for 1,073 megapixels, but not in colour: work that needs colour fails with a message there.
- The Version Store keeps files up to 512 MB, so there is no version of a larger picture.
- Turning the 278 MP picture took 36 s in a Debug build; the window stays usable meanwhile.
- PSD: the App shows and writes the finished picture, never the layers; a file with layers is edited as a copy (see the table). CMYK and
  Lab files with transparency are read as before, without removing white: what such files hold could not be checked. No Photoshop here: the files were checked against the published
  format with a parser of our own (`artifacts/gaps/fiximg/psd/psd_merged.py`, `TestSupport/PsdReference.cs`).
- 8-bit pictures are held with premultiplied alpha, so nearly transparent pixels round once when they are opened (gray 200 at alpha 20
  becomes 204; over any background the difference is less than one step). Later saves do not change them again.
- A JPEG or PNG over 2 GB with camera data to keep is not saved; the message says why.

## Gotchas
- `Check-Imaging.ps1` sometimes reports "menu item 'File' not found" (old and new App alike): run it again.
- `MagickImageCollection`: LINQ (`ToList`, `OrderBy`) clones every image, and the clone of a gray image with alpha gets wrong alpha.
- A new App switch with a value must be listed in `Hosting/CommandLineOptions.cs`, or its value is opened as a file.
- Tests of one class: run the xUnit v3 exe with `-class "*Name"`.
- Scene3D tests skip 83 cases when built with `--artifacts-path` outside the repository (the native engine is found relative to it).
