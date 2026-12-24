using PreviewClone.Core.Abstractions.Persistence;
using PreviewClone.Core.Documents;

namespace PreviewClone.Versioning;

/// <summary>The outcome of <see cref="VersionRestoreService.RestoreAsync"/>.</summary>
/// <param name="Document">The document whose file was restored.</param>
/// <param name="Version">The restored version.</param>
/// <param name="Path">The file that now holds the version's content.</param>
/// <param name="Reloaded">
/// Whether the document was reloaded from the file (undo history cleared). When <see langword="false"/> the caller must reload it.
/// </param>
public sealed record VersionRestoreResult(PreviewDocument Document, VersionInfo Version, string Path, bool Reloaded);
