# Preview

PDFs, pictures and 3D files in one window, for Windows 11.

Preview opens a file, lets you mark it up or change it, and saves it back into the same file. Press Space in File Explorer and it shows you almost any other file too, without opening a program.

![A PDF trail guide open in Preview, with highlights, a red circle and a note on the page](docs/images/preview.jpg)

*The files in these pictures are examples made for this page.*

## Quick Look

Select a file in File Explorer, on the desktop or in a file dialog and press `Space`. Press it again, or `Esc`, and the window is gone.

![Four Quick Look windows: a photo, a video being trimmed, a Markdown list and an Excel sheet](docs/images/quick-look.png)

- Shows PDFs, pictures, 3D models, video, sound, Word, Excel and PowerPoint files, Markdown, code, web pages, fonts, archives and folders.
- The arrow keys go on to the next file. Several selected files get an overview and a slideshow.
- Turn a photo, mark up a picture or a PDF, or trim a video or a recording, right in the window.
- `Alt+Space` fills the screen, and **Open with Preview** goes on in the full window without loading the file again.

## PDFs

- Highlight in five colours, underline, draw, and add shapes, text, notes and a magnifying loupe. Other programs can edit these marks too.
- Move, turn, crop, insert and delete pages, or drag them out into a new file.
- Fill in forms, also ones that are only lines and boxes on a page. Preview can put in the details you saved in Settings.
- Sign with a signature that you draw or take from a photo.
- Black out text for good. Saving removes the words underneath and doesn't only cover them.
- Search as you type, and export with a password.

Any PDF can turn dark for reading at night. Photos keep their colours, and printing and exporting stay light.

| | |
|---|---|
| ![The same trail guide with a dark page, where the photo keeps its colours](docs/images/dark-page.jpg) | ![A volunteer form with its fields filled in](docs/images/form.png) |

## Pictures

![A photo of a lake with the colour panel open beside it](docs/images/colour.jpg)

- Opens JPEG, PNG, HEIC, WebP, TIFF, GIF, Photoshop, OpenEXR, camera RAW and more, and saves to most of them.
- Adjust the colours with levels and sliders. Crop, turn, flip and resize one picture or a whole selection.
- Cut out the subject or remove the background, on your own computer.
- Select and copy text in photos and scanned pages.
- GIF frames and TIFF pages are listed one by one, each with its own marks.
- See the details stored in a picture, and add keywords and a description.

## 3D

| | |
|---|---|
| ![A table with a copper ball, a glass ball and a vase, drawn with ray tracing](docs/images/scene.jpg) | ![A model of Saturn made of Gaussian splats](docs/images/splats.jpg) |

- Opens USD, glTF, STL, PLY, Gaussian splats and OpenVDB volumes.
- Move, turn, scale and duplicate objects, change their materials and set up cameras.
- Three ways to draw a scene: a fast one, OpenUSD's own, and ray tracing with reflections and glass.
- Export to USD, a picture, a series of pictures, an MP4 or MOV film, a PDF or a spatial photo.

## Your files

Preview saves when you tell it to, or by itself if you switch that on in Settings. It keeps earlier versions of the files you change, so you can go back to one or open it as a copy. They stay on your computer and take up 4 GB at most.

A file that would lose something when it is saved, such as a Photoshop file with layers, is changed as a copy instead.

When you black something out in a PDF and save it, its earlier versions are deleted too, so the text can't come back that way.

## Install it

You need Windows 11 on an ordinary (x64) PC.

1. Open the [latest release](https://github.com/Toasted-Aep/Preview/releases) and download its three files into one folder.
2. Open PowerShell in that folder and run this:

   ```powershell
   powershell -ExecutionPolicy Bypass -File Install.ps1
   ```

3. Say yes when Windows asks for an administrator. The app is signed with its own certificate, which Windows doesn't know yet, and this makes your PC trust it.

`Install.ps1 -Remove` takes the app and that trust away again.

Preview stays in memory after you close its last window, so that Quick Look opens at once. To end it, press the **...** button and choose **File**, then **Quit Preview**. You can switch Quick Look off in Settings.

## Good to know before you start

- **This is an early version**, made and tested on one laptop with Intel graphics. NVIDIA and AMD graphics, HDR screens, pens and touch haven't been tried.
- **A signature is a drawing** on the page. It isn't a digital certificate.
- **Summaries and written picture descriptions** need a Copilot+ PC, and haven't been tried on one.
- **Better background removal** is an optional download that Preview asks about first. It hasn't been tried yet.
- **Word and PowerPoint files** are shown without charts. Word also leaves out text boxes, headers and footers.
- **`Ctrl+Y`** opens Quick Look as well, so in File Explorer you find Redo in the menu while Quick Look is on.
- **ARM PCs** have no installer yet. A copy you build for one can't open USD files or volumes.

## Build it yourself

You need the [.NET SDK](https://dotnet.microsoft.com/download), version 10.0.403 or a newer 10.0 one. Visual Studio isn't needed.

```powershell
git clone https://github.com/Toasted-Aep/Preview.git
cd Preview
dotnet run --project src/PreviewClone.App -p:Platform=x64
```

A copy built this way opens glTF, STL and PLY files for viewing. For USD files, volumes and editing in 3D, build the [3D engine](native/Preview3DEngine/README.md) as well. For passwords on PDFs, run `scripts\Fetch-Qpdf.ps1` once. The installer has both.

`dotnet test PreviewClone.slnx` runs the tests, and `scripts\New-InstallerPackage.ps1` makes the installer.

## Inside

Preview is written in C# with WinUI 3 and .NET 10. PDFs, pictures and 3D share one Direct3D 12 canvas, and the buttons over it are drawn as glass on top of your page. The folders still carry the working name PreviewClone.

| Where | What |
|---|---|
| `src/PreviewClone.App` | The windows, the toolbar and Quick Look's viewers |
| `src/PreviewClone.Core` | Documents, undo and the rules that need no Windows |
| `src/PreviewClone.Pdf`, `Imaging`, `Scene3D` | Reading and changing the three kinds of file |
| `src/PreviewClone.Rendering`, `Rendering3D` | Drawing on the graphics chip |
| `src/PreviewClone.QuickLook` | The keys, File Explorer's selection, and reading Office files, sound and video |
| `native` | The 3D engine, in C++ on top of OpenUSD |
| `tests` | More than 3,300 automated tests |
| `docs` | The [design](docs/ARCHITECTURE.md), and [what is done and what isn't](docs/MILESTONES.md) |

[MIT licence](LICENSE.txt). The libraries that come with Preview keep [their own licences](THIRD-PARTY-NOTICES.txt).

Found a problem or have an idea? [Open an issue](https://github.com/Toasted-Aep/Preview/issues).
