# QPDF (optional native dependency)

Preview Clone uses [QPDF](https://github.com/qpdf/qpdf) (Apache-2.0) only for the operations PDFium cannot do:
**AES-256 encryption / decryption** and **linearization** (`IPdfSecurityService`, implemented by
`QpdfSecurityService` in `src/PreviewClone.Pdf`). Viewing, search, forms, outlines and every page-tree edit
(reorder, delete, insert, rotate, CropBox, save) run on PDFium and never need QPDF.

No trustworthy QPDF NuGet package exists, so the official release binaries are dropped here by hand and
loaded **dynamically at runtime** through the QPDF C API (`qpdf-c.h`, `qpdfjob-c.h`). Nothing in this folder is
required to build or run the app.

## Layout

```
native/qpdf/
  README.md          (this file; never copied to the output)
  win-x64/           qpdf DLL + the DLLs shipped next to it in the official release's bin/ folder
  win-arm64/         same, for ARM64 builds (only if a native ARM64 build is available)
```

`src/PreviewClone.Pdf/PreviewClone.Pdf.csproj` copies everything under `native/qpdf/<rid>/` (except `*.md`
and a `_download/` scratch folder) to `$(OutDir)native/qpdf/<rid>/`; the files flow to every project that
references the PDF library (the App and `PreviewClone.Pdf.Tests`).

## Getting the binaries

Automated (opt-in, never run by the build):

```powershell
./scripts/Fetch-Qpdf.ps1 -Version 12.4.4                        # -> native/qpdf/win-x64
./scripts/Fetch-Qpdf.ps1 -Version 12.4.4 -Flavor msvc-arm64     # -> native/qpdf/win-arm64
./scripts/Fetch-Qpdf.ps1 -Version 12.4.4 -Force -WhatIf         # preview a replacement
```

The script looks up release `v<version>` through the GitHub API, downloads only the official
`qpdf-<version>-msvc64.zip` asset (or `-msvc-arm64.zip` / `-mingw64.zip` via `-Flavor`) and the checksum file
`qpdf-<version>.sha256` published with the same release, refuses any URL outside `github.com/qpdf/qpdf/releases/download/v<version>/`, aborts on a
hash mismatch, and copies the DLLs of the archive's `bin/` folder plus the licence files into `-Destination`
(default `native/qpdf/win-x64`, or `win-arm64` for `msvc-arm64`), with a `qpdf-version.txt` recording the version and verified hash.

Manual:

1. Download the official Windows release archive from <https://github.com/qpdf/qpdf/releases> (the MSVC
   64-bit build, e.g. `qpdf-<version>-msvc64.zip`) and verify its SHA-256 against the checksum file published
   with the release.
2. Copy the contents of the archive's `bin/` folder (the `qpdfNN.dll` library and the DLLs next to it) into
   `native/qpdf/win-x64/`.
3. Rebuild. At startup `QpdfSecurityService.IsAvailable` becomes `true`.

The loader probes `<appbase>/native/qpdf/<rid>/` and then `<appbase>` for `qpdf30.dll` (QPDF 12.x),
`qpdf29.dll` (11.x), then `qpdf31.dll` / `qpdf28.dll`, and binds the C API (`qpdf-c.h`) exports dynamically.
Only AES-256 (revision 6) encryption is offered.

An x64 DLL cannot be loaded into an ARM64 process. Official QPDF releases include a native Windows ARM64 build
(`qpdf-<version>-msvc-arm64.zip`) starting with 12.4.2 (earlier 12.x releases were x64/x86 only); install it into
`win-arm64/`. Without it, ARM64 builds report AES-256 encryption and linearization as unavailable.

## Behaviour when absent

`QpdfSecurityService.IsAvailable` is `false` and `UnavailableReason` explains how to install QPDF; the Export
dialog disables the encryption controls with that reason, and `EncryptAsync` / `DecryptAsync` /
`LinearizeAsync` throw `NotSupportedException` with the same actionable message.

## Licensing

QPDF is Apache-2.0. The official Windows `qpdf30.dll` also contains statically linked zlib, libjpeg-turbo and OpenSSL 3,
and the release's `bin/` folder carries the Microsoft Visual C++ runtime. Each `<rid>/` folder therefore has a
`THIRD-PARTY-NOTICES.txt` (QPDF, OpenSSL, libjpeg-turbo with the IJG acknowledgement, zlib, the Apache-2.0 text) that is
copied to the output with the DLLs. Keep it when replacing the binaries (the release archives ship the licence only as a
page of the HTML manual).

## Installed version

QPDF **12.4.4** (released 2026-12-20) is installed for both architectures, fetched with `Fetch-Qpdf.ps1` on 2026-12-22
with verified checksums (see each folder's `qpdf-version.txt`):

| Folder | Archive | SHA-256 |
|---|---|---|
| `win-x64/` | `qpdf-12.4.4-msvc64.zip` | `1923FF288877AF3ED67DCF3CFA2EF17EEBB7E7B230F6775BEEB2AA85DBD6CDAD` |
| `win-arm64/` | `qpdf-12.4.4-msvc-arm64.zip` | `8352BA7B6769FFDEADB8750B32D7E4A40003A92F4D88DF995A4D8AAF92937CA0` |

The App build keeps only the folder of the RID it builds (`_PreviewCloneKeepOwnQpdfRid` in the App project); test outputs
get both. `tests/PreviewClone.Pdf.Tests/QpdfSecurityTests.cs` exercises AES-256 encryption, decryption, password change,
permissions and linearization against the real DLL (skipped with a reason when the DLL is absent). Every import of
`qpdf30.dll` from the C++ runtime also exists in the 14.44 runtime shipped in `3d/`, so the DLL loads whichever copy of
`msvcp140.dll` the process already holds.
