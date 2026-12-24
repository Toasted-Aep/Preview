# M2 imaging (key: imaging) — gain-map decode/encode

Owner paths: src/PreviewClone.Imaging/**, tests/PreviewClone.Imaging.Tests/**

## Items
- [done] Codecs/GainMaps/: JpegSegments, MpfIndex, HdrgmXmp, IsoGainMapMetadata, GainMapJpegCodec, UltraHdrJpeg (read + write)
- [done] Registry: ReadGainMap hook in DecodeBytes (EXIF orientation applied to the map too, EncodedMap dropped then), EncodeUltraHdr hook in EncodeCore (JPEG + options.GainMap), HEIC detect+log
- [done] ImageEngine: ImageDocState.GainMap + "GainMap" metadata entry; ImageFrameExtraction carries map for frame 0
- [done] Commands: ImageStateSnapshot.GainMap; rotate/flip/crop transform it (GainMapEdits); delete/reorder drop it when frame 0 changes; resize needs nothing
- [done] Tests: UltraHdrTests.cs (19 cases) + TestSupport/UltraHdrFixture.cs (independent hand-built XMP/MPF/ISO). Imaging tests 112 pass / 1 skip (HEIC encode)
- [skip] 16-bit PNG/TIFF -> Rgba16Float (optional; not done — would change float/linear semantics and profiles)

## Contract notes (for App/Export/Rendering)
- GainMapImage.EncodedMap = complete secondary JPEG as stored (with its XMP/ISO segments) -> re-muxed byte for byte.
- GainMapImage.EncodedMetadata = ISO 21496-1 payload (after the URN identifier) when present, else the UTF-8 XMP packet.
- Map format: Gray8 (1-component JPEG) or Bgra8Premultiplied (opaque). Values are encoded recovery (no gamma decode).
- Save: pass ImageEncodeOptions { GainMap = state.GainMap } for JPEG; writer replaces base XMP/MPF/ISO segments.
- Edits that move pixels set EncodedMap = null (Save then encodes the map, JPEG q0.95).

## Verified gotchas
- Magick.NET 15.1.1 HeicReadDefines exposes only PrimaryImage/DepthImage: no auxiliary (hdrgainmap) access. WIC HEIF has no aux API either -> Apple HEIC gain maps are detect+log only.
- Span locals cannot be captured by local functions (CS8175) — use the array.
- Test enums used as Theory parameters must be public (CS0051).

## Next step
All items done. Optional: 16-bit PNG/TIFF float decode.
