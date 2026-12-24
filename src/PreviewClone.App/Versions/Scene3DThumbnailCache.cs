using PreviewClone.Core.Documents;

namespace PreviewClone.App.Versions;

/// <summary>
/// Rendered previews of 3D versions, keyed by the version's content hash and the document's folder, so browsing back and forth
/// or opening the browser again does not open and render the same version twice. A preview drawn with files from that folder
/// (textures, layers) is only used while those files are unchanged. Least recently used entries go first once the images take
/// more than <see cref="MaxBytes"/>. Thread-safe.
/// </summary>
internal static class Scene3DThumbnailCache
{
    /// <summary>The most memory the cached images may take.</summary>
    public const long MaxBytes = 96L * 1024 * 1024;

    private static readonly Lock s_gate = new();
    private static readonly LinkedList<Entry> s_entries = [];
    private static long s_bytes;

    /// <summary>Returns a cached preview at least about <paramref name="pixelWidth"/> pixels wide.</summary>
    /// <param name="key">The version's key (<see cref="KeyFor"/>).</param>
    /// <param name="pixelWidth">The wanted width.</param>
    /// <returns>The image and whether it shows files from the document's folder, or <see langword="null"/>.</returns>
    public static (ImageFrameBuffer Image, bool UsesExternalFiles)? TryGet(string key, int pixelWidth)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        var wanted = Scene3DPreviewRenderer.SizeFor(pixelWidth).Width;
        Entry? found = null;
        lock (s_gate)
        {
            for (var node = s_entries.First; node is not null; node = node.Next)
            {
                if (string.Equals(node.Value.Key, key, StringComparison.OrdinalIgnoreCase) && node.Value.Image.Width >= wanted * 0.9)
                {
                    s_entries.Remove(node);
                    s_entries.AddFirst(node);
                    found = node.Value;
                    break;
                }
            }
        }

        return found is not null && Array.TrueForAll(found.Files, static f => f == FileStamp.Of(f.Path)) ? (found.Image, found.UsesExternalFiles) : null;
    }

    /// <summary>Returns the cache key of a version.</summary>
    /// <param name="contentHash">The version's content hash.</param>
    /// <param name="assetFolder">The folder of the document, or <see langword="null"/>.</param>
    /// <returns>The key.</returns>
    public static string KeyFor(string contentHash, string? assetFolder) => $"{contentHash}|{assetFolder}";

    /// <summary>Takes the state of the files a preview is about to be drawn with.</summary>
    /// <param name="paths">The files.</param>
    /// <returns>The stamps for <see cref="Add"/>.</returns>
    public static FileStamp[] Stamp(IReadOnlyList<string> paths) => [.. paths.Select(FileStamp.Of)];

    /// <summary>Stores a preview (a smaller or outdated one of the same version is replaced).</summary>
    /// <param name="key">The version's key (<see cref="KeyFor"/>).</param>
    /// <param name="image">The image.</param>
    /// <param name="files">The files from the document's folder it was drawn with.</param>
    /// <param name="usesExternalFiles">Whether it shows files from the document's folder.</param>
    public static void Add(string key, ImageFrameBuffer image, FileStamp[] files, bool usesExternalFiles)
    {
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(files);
        if (image.ByteCount > MaxBytes)
        {
            return;
        }

        lock (s_gate)
        {
            for (var node = s_entries.First; node is not null;)
            {
                var next = node.Next;
                if (string.Equals(node.Value.Key, key, StringComparison.OrdinalIgnoreCase))
                {
                    s_bytes -= node.Value.Image.ByteCount;
                    s_entries.Remove(node);
                }

                node = next;
            }

            s_entries.AddFirst(new Entry(key, image, files, usesExternalFiles));
            s_bytes += image.ByteCount;
            while (s_bytes > MaxBytes && s_entries.Last is { } last)
            {
                s_bytes -= last.Value.Image.ByteCount;
                s_entries.RemoveLast();
            }
        }
    }

    /// <summary>The size and write time of a file (both zero when it does not exist).</summary>
    /// <param name="Path">The file.</param>
    /// <param name="Length">The size in bytes.</param>
    /// <param name="WrittenUtc">The time of the last change.</param>
    internal readonly record struct FileStamp(string Path, long Length, DateTime WrittenUtc)
    {
        /// <summary>Reads the stamp of a file.</summary>
        /// <param name="path">The file.</param>
        /// <returns>The stamp.</returns>
        public static FileStamp Of(string path)
        {
            try
            {
                var file = new FileInfo(path);
                return file.Exists ? new FileStamp(path, file.Length, file.LastWriteTimeUtc) : new FileStamp(path, 0, default);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return new FileStamp(path, 0, default);
            }
        }
    }

    private sealed record Entry(string Key, ImageFrameBuffer Image, FileStamp[] Files, bool UsesExternalFiles);
}
