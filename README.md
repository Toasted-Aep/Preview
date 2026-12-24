# Preview Clone

A native Windows 11 tri-modal document viewer/editor (PDF · raster/HDR images · OpenUSD 3D) with a Hybrid
Liquid Glass interface and a Quick Look for File Explorer, built on .NET 10, WinUI 3 (Windows App SDK 2.x) and a shared
Direct3D 12 pipeline.

- Product scope: [docs/SPEC.md](docs/SPEC.md)
- Engineering contract: [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- Progress: [docs/MILESTONES.md](docs/MILESTONES.md)

## Requirements
- Windows 11 (x64 or ARM64)
- .NET SDK 10.0.403 or later 10.0.x feature band
- No Visual Studio is required; everything except the native 3D engine builds with the `dotnet` CLI.

## Build, test, run
```powershell
dotnet restore PreviewClone.slnx
dotnet build PreviewClone.slnx
dotnet test PreviewClone.slnx
dotnet run --project src/PreviewClone.App -p:Platform=x64
```

## Quick Look
Select a file in File Explorer, on the desktop or in a file dialog and press **Space** (or `Ctrl+Y`); `Alt+Space` (or `Ctrl+Alt+Y`)
fills the screen. The same keys or `Esc` close it. The arrow keys go to the next file, several selected files get an index sheet and a
slideshow, and Markup, Rotate and Trim work in the window itself.

While Quick Look is on, Preview Clone stays in memory after its last window is closed, without an icon in the taskbar or next to the
clock. *File › Quit Preview Clone* ends it, and so does switching Quick Look off in *Settings › General*. The keyboard hook looks at the
Quick Look keys only and stores nothing. How it works: [docs/M5-DESIGN.md](docs/M5-DESIGN.md).

## 3D engine (x64)
OpenUSD, OpenVDB and Storm are used through `native/Preview3DEngine/bin/win-x64`, which the App copies to `3d/`. How to build
it is described in [native/Preview3DEngine/README.md](native/Preview3DEngine/README.md) (MSVC Build Tools and CMake are needed
for this part only). Without it, and always on ARM64, PLY, STL and glTF files open for viewing and USD is refused with the reason.

## Optional: QPDF (AES-256 encryption, linearization)
QPDF is loaded at runtime only if its official DLLs are present in `native/qpdf/win-x64/`. Fetch them with
`scripts/Fetch-Qpdf.ps1` (downloads the official GitHub release and verifies its SHA-256). Without QPDF all
viewing and page operations still work through PDFium.

## Installer package
```powershell
powershell -ExecutionPolicy Bypass -File scripts\New-InstallerPackage.ps1
```
builds `artifacts/package/PreviewClone-<version>-x64.msix` and signs it with a certificate of its own, which stays in your personal
certificate store. `artifacts/package/Install.ps1` installs it: once per PC an administrator has to trust the certificate.
`Install.ps1 -Remove` undoes both. To install without that step, the package needs a signature Windows already trusts: the Microsoft
Store signs packages itself (`-NoSign -Name … -Publisher … -PublisherDisplayName …`, from Partner Center), and `-CertificateThumbprint`
uses a certificate from a certificate authority.

## Licence
[MIT](LICENSE.txt). The libraries that ship with the App keep their own licences: [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt).
