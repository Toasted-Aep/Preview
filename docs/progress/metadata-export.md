# metadata-export progress

## Metadata (src/PreviewClone.Metadata) - DONE, build clean, 23 tests
- [done] Reading: ImageMetadataParser (MetadataExtractor; truncated files -> general facts only), PdfMetadataScanner.
- [done] Writing: WicMetadataWriter (fast encoder -> lossless re-encode + JPEG segment splice), MagickMetadataWriter (PNG only), XmpEditor, AtomicFile.
- [done] MetadataService (verify-by-reread before atomic replace), WindowsSearchKeywordService (StorageFile doc properties).
- [done] Inspector: General / MoreInfo / Keywords / Annotations / Crop providers, InspectorService hub, AddPreviewCloneMetadata.
- [done] Tests (fixtures via Magick.NET): read, GPS removal w/ bit-identical JPEG body, keywords/alt round-trips JPEG/TIFF/PNG, Windows Search, providers, DI.

## Export (src/PreviewClone.Export) - DONE, build clean, 29/29 tests pass
- [done] ExportService (catalog Standard/Extended by fixed id lists, filtered by registry CanEncode + registered PDF ports;
  image->image, image->PDF (factory), PDF->PDF (SaveAsync / ExtractPagesAsync + IPdfSecurityService.EncryptAsync),
  PDF->image (Export purpose render; numbered "name-N.ext" per page, or one multi-frame file when codec SupportsMultiFrame);
  estimate (CountingStream, MemoryStream fallback; PDF via temp file); batch w/ conflict policy, progress, cancel).
- [done] DocumentPersistenceService (Save/SaveAs/Revert; AlphaGuardrailException; clean SaveAs same format = byte copy).
- [done] AddPreviewCloneExport registrations.
- [done] Tests: Fakes.cs (codec/PDF engine/handle/editor/factory/security/image engine), ExportServiceTests, DocumentPersistenceServiceTests, DI.

## Next step
None for M1. Known gaps: image Save re-encode drops EXIF/XMP (codec port has no metadata channel); image overlay
annotations are not burned into saved/exported pixels; GPU adjustment stack not baked into exports.

## Gotchas
- Core `FileNameConflictPolicy` = AppendNumber (" (2)" rename) / Overwrite / Skip.
- `GeoLocation` is ambiguous with MetadataExtractor's; alias `using GeoLocation = PreviewClone.Core.Documents.GeoLocation;`.
- Test csprojs reference Microsoft.Extensions.DependencyInjection (centrally pinned); Export.Tests needed a restore
  (`dotnet restore <csproj> -p:RestoreRecursive=false`) before BuildServiceProvider resolved.
- UnifiedCommandStack.Clear() is public (ClearHistory is internal); Revert uses Clear()+MarkSaved().
- ExportAsync never throws for export failures: Cancelled/NotSupported/Failed results. Export.Tests NoWarn xUnit1051.
