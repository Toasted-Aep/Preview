# Imaging layer progress (key: imaging)

Owner paths: src/PreviewClone.Imaging/**, tests/PreviewClone.Imaging.Tests/**

## Checklist
- [done] Pixels/ (ColorTransfer, PixelConverter, PixelAnalysis), Transforms/ (ImageTransformService, Resampler), Metadata/ (ExifOrientationReader, IccProfileInfoReader, GainMapDetector)
- [done] Codecs/: FormatCatalog (descriptors + backend preference), FormatSniffer (magic numbers, strict TGA heuristic), WicFactory (threading model in remarks), WicCodec, MagickCodec, ImageCodecRegistry (public), CountingStream + ImageCodecRegistryExtensions.EstimateEncodedSizeAsync
- [done] Engine/ImageEngine (IDocumentEngine; file/stream/bitmap sources; metadata basics; capabilities; CreateFrameDocument)
- [done] Commands/: ImageFramesCommand base (snapshot undo, byte-identical), Rotate/Flip/Crop(+mask)/Resize/EraseSelection/DeleteFrames/ReorderFrames, ImageFrameExtraction, ImageEditService (alpha guardrail + ConvertToPng), Batch/ (Rotate/Flip/Resize batch actions, ResizeImageSpec)
- [done] AddPreviewCloneImaging DI registration (idempotent)
- [done] Tests: 45 methods / 94 cases, 93 pass, 1 skip (HEIC encode: no HEVC encoder on this box)

## Verified behaviour / gotchas
- Vortice.WIC 3.8.3 lives in Vortice.Direct2D1. `CreateDecoderFromStream(Stream, DecodeOptions)`, `GetFrame(uint)`, `CopyPixels(uint, Span<byte>)`, `CreateFormatConverter().Initialize(src, guid, dither, null!, 0, BitmapPaletteType.Custom)`, `CreateEncoder(Guid)`, `CreateNewFrame(out IPropertyBag2)` (SharpGen.Runtime.Win32), `SetPixelFormat(ref Guid)`, `CreateBitmapFromMemory(w,h,guid,byte[],stride)`, `WriteSource`.
- WIC 16-bit integer sources are converted to 64bppRGBA and narrowed managed (no gamma shift; test passes).
- Magick.NET Q16-HDRI 15.1.1: float `ImportPixels` needs `StorageType.Quantum` (values scaled by Quantum.Max; >Max kept). `SetAttribute("colorspace","RGB")` tags linear without transforming (verified).
- The Magick EXR reader reports ColorSpace sRGB with Gamma 1.0 but the samples are linear -> EXR/HDR are always treated as linear. Magick's EXR writer is half-float only (descriptor BitDepths [16]).
- C# u8 literals with \x80+ escapes produce 2 UTF-8 bytes: magic numbers use byte arrays.
- HEIC: WIC HEIF encoder exists here but fails without HEVC; the registry trial-encodes HEIF at probe time so CanEncode is honest (false here).
- Bash heredocs containing many quotes failed to parse in this tool; use the Write tool for C# files.
- No pwsh 7 on the box: API reflection was done with a scratch console app outside the repo.

## Next step
Assignment complete. Possible follow-ups: ICC round-trip test, RAW/HEIC decode fixtures on a machine that has them.
