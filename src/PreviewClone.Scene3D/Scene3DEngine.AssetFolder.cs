using Microsoft.Extensions.Logging;
using PreviewClone.Core.Abstractions.Engines;
using PreviewClone.Core.Documents;
using PreviewClone.Scene3D.Native;

namespace PreviewClone.Scene3D;

/// <content>
/// <see cref="DocumentOpenOptions.RelativeAssetFolder"/>: opens a temporary copy of a USD document (a Version History preview)
/// with the textures and layers that are still next to the original.
/// <para>
/// The copy is opened from a text rendition of its root layer in the session's private working folder, in which the relative asset
/// paths are absolute paths into the original's folder. The native asset guard therefore judges every reference exactly as it
/// does for the original (network, pipe, device and URL paths and links to them stay refused), nothing is copied from or written
/// into that folder, and referenced layers resolve their own relative paths from where they really are.
/// </para>
/// </content>
public sealed partial class Scene3DEngine
{
    /// <summary>The largest text document that is rewritten; a larger one is opened as it is.</summary>
    private const long MaxRelocatedTextBytes = 512L * 1024 * 1024;

    /// <summary>The largest binary document that is converted to text for this; a larger one is opened as it is.</summary>
    private const long MaxRelocatedCrateBytes = 64L * 1024 * 1024;

    /// <summary>
    /// How deep the copy of a binary document lies in its working folder. The engine's text export makes the paths of a layer relative
    /// to the target folder, authored absolute paths too; a relative path that stays inside the working folder was relative
    /// before, one that leaves it was absolute.
    /// </summary>
    private const int CrateFolderDepth = 16;

    private static ReadOnlySpan<byte> CrateMagic => "PXR-USDC"u8;

    /// <summary>Opens a checked native document.</summary>
    private async Task<Scene3DSession> OpenCheckedAsync(string path, Format3D format, long fileSize, bool saveInPlace, CancellationToken ct)
    {
        // A damaged file can bring the native libraries down, so it is tried in a separate process first.
        await DocumentCheck.RunAsync(Pv3dLibrary.LoadedDirectory!, path, Options.DocumentCheckTimeLimit ?? DocumentCheck.DefaultTimeLimit(fileSize), Logger, ct).ConfigureAwait(false);
        return await Scene3DSession.OpenNativeAsync(this, path, format, saveInPlace, ct).ConfigureAwait(false);
    }

    /// <summary>Opens a USD file read-only with its relative references looked up in <paramref name="assetFolder"/>.</summary>
    private async Task<Scene3DSession> OpenWithAssetFolderAsync(string path, Format3D format, string assetFolder, long fileSize, CancellationToken ct)
    {
        var folder = UsdaAssetPathRewriter.NormalizeFolder(assetFolder);
        var encoding = folder is null ? RootEncoding.Other : await ReadEncodingAsync(path, ct).ConfigureAwait(false);
        if (folder is null || encoding == RootEncoding.Other || fileSize > (encoding == RootEncoding.Crate ? MaxRelocatedCrateBytes : MaxRelocatedTextBytes))
        {
            // A package holds its own files; a folder on a share is only allowed for documents opened from that share.
            Logger.LogDebug("{Path} is opened without the files next to its original.", path);
            return await OpenCheckedAsync(path, format, fileSize, saveInPlace: false, ct).ConfigureAwait(false);
        }

        Scene3DSession? plain = null;
        string? work = null;
        try
        {
            if (encoding == RootEncoding.Crate)
            {
                // Converting is only worth it when something is missing.
                plain = await OpenCheckedAsync(path, format, fileSize, saveInPlace: false, ct).ConfigureAwait(false);
                if (plain.Warnings.Count == 0)
                {
                    var complete = plain;
                    plain = null;
                    return complete;
                }
            }

            work = Scene3DTempFolders.Create();
            var relocated = Path.Combine(work, "document.usda");
            var replaced = 0;
            try
            {
                replaced = encoding == RootEncoding.Crate
                    ? await RelocateCrateAsync(path, work, relocated, folder, ct).ConfigureAwait(false)
                    : await Task.Run(() => RewriteFile(path, relocated, p => UsdaAssetPathRewriter.MakeAbsolute(p, folder), ct), ct).ConfigureAwait(false);
                if (replaced > 0)
                {
                    var session = await OpenCheckedAsync(relocated, format, new FileInfo(relocated).Length, saveInPlace: false, ct).ConfigureAwait(false);
                    session.OwnSourceCopy(work);
                    work = null;
                    return session;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or Scene3DNativeException or IOException or UnauthorizedAccessException)
            {
                // For example a damaged layer next to the document: the version itself can still be shown.
                Logger.LogWarning(ex, "{Path} could not be opened with the files next to its original.", path);
            }

            var fallback = plain ?? await OpenCheckedAsync(path, format, fileSize, saveInPlace: false, ct).ConfigureAwait(false);
            plain = null;
            return fallback;
        }
        finally
        {
            Scene3DSession.TryDeleteDirectory(work);
            if (plain is not null)
            {
                await plain.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Writes the root layer of a (checked) binary document as text with absolute asset paths.</summary>
    /// <returns>The number of relocated asset paths.</returns>
    private async Task<int> RelocateCrateAsync(string path, string work, string relocated, string folder, CancellationToken ct)
    {
        var deep = Directory.CreateDirectory(Path.Combine([work, .. Enumerable.Repeat("d", CrateFolderDepth)])).FullName;
        var copy = Path.Combine(deep, "root.usdc");
        var text = Path.Combine(deep, "text.usda");
        await Task.Run(() => File.Copy(path, copy), ct).ConfigureAwait(false);
        await Worker.InvokeAsync(
            _ =>
            {
                using var stage = NativeStage.Open(copy, loadPayloads: false);
                stage.Export(text, Pv3d.FormatUsda, 0);
            },
            ct).ConfigureAwait(false);
        File.Delete(copy);
        if (new FileInfo(text).Length > MaxRelocatedTextBytes)
        {
            return 0;
        }

        var replaced = 0;
        await Task.Run(
            () => RewriteFile(
                text,
                relocated,
                exported =>
                {
                    var mapped = MapExportedPath(exported, deep, work, folder, out var wasRelative);
                    replaced += wasRelative ? 1 : 0;
                    return mapped;
                },
                ct),
            ct).ConfigureAwait(false);
        File.Delete(text);
        return replaced;
    }

    /// <summary>
    /// Maps an asset path of a root layer that was exported into <paramref name="deep"/>, a folder far below
    /// <paramref name="work"/>: paths that were relative point into <paramref name="folder"/> now, absolute ones are absolute again.
    /// </summary>
    /// <param name="exported">The asset path in the exported text.</param>
    /// <param name="deep">The folder of the exported layer.</param>
    /// <param name="work">The working folder.</param>
    /// <param name="folder">The folder of the original document.</param>
    /// <param name="wasRelative">Whether the document has a relative path.</param>
    /// <returns>The absolute path, or <see langword="null"/> to keep the exported one.</returns>
    internal static string? MapExportedPath(string exported, string deep, string work, string folder, out bool wasRelative)
    {
        wasRelative = false;
        if (UsdaAssetPathRewriter.SplitRelative(exported) is not { } parts)
        {
            return null;
        }

        var target = Path.GetFullPath(Path.Combine(deep, parts.File));
        if (!target.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(work)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            return UsdaAssetPathRewriter.MakeAbsolute(exported, deep);
        }

        wasRelative = true;
        return UsdaAssetPathRewriter.MakeAbsolute(Path.GetRelativePath(deep, target) + parts.Suffix, folder);
    }

    private static int RewriteFile(string source, string target, Func<string, string?> map, CancellationToken ct)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan);
        using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
        return UsdaAssetPathRewriter.Rewrite(input, output, map, ct);
    }

    private static async Task<RootEncoding> ReadEncodingAsync(string path, CancellationToken ct)
    {
        var header = new byte[8];
        int read;
        await using (var stream = File.OpenRead(path))
        {
            read = await stream.ReadAtLeastAsync(header, header.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
        }

        return header.AsSpan(0, read) switch
        {
            var h when h.SequenceEqual(CrateMagic) => RootEncoding.Crate,
            var h when h.StartsWith("#usda"u8) => RootEncoding.Text,
            _ => RootEncoding.Other,
        };
    }

    private enum RootEncoding
    {
        Other,
        Text,
        Crate,
    }
}
