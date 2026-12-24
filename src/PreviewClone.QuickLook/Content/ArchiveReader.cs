using System.Formats.Tar;
using System.IO.Compression;

namespace PreviewClone.QuickLook.Content;

/// <summary>A file or folder in an archive.</summary>
/// <param name="Name">The name without its folder.</param>
/// <param name="IsFolder">Whether it is a folder.</param>
/// <param name="Size">The size unpacked, in bytes; of a folder the size of everything in it.</param>
/// <param name="Modified">When it was changed, or <see langword="null"/>.</param>
/// <param name="IsEncrypted">Whether it needs a password.</param>
public sealed record ArchiveEntry(string Name, bool IsFolder, long Size, DateTimeOffset? Modified, bool IsEncrypted = false)
{
    /// <summary>Gets the content of a folder: folders first, by name.</summary>
    public IReadOnlyList<ArchiveEntry> Children { get; init; } = [];
}

/// <summary>The content of an archive.</summary>
/// <param name="Entries">What is at its top.</param>
/// <param name="Files">How many files it has.</param>
/// <param name="Size">Their size unpacked, in bytes.</param>
/// <param name="IsCut">Whether there are more files than were read.</param>
public sealed record ArchiveContent(IReadOnlyList<ArchiveEntry> Entries, int Files, long Size, bool IsCut);

/// <summary>Lists archives without unpacking them.</summary>
public static class ArchiveReader
{
    /// <summary>The most entries that are listed.</summary>
    public const int MaximumEntries = 50_000;

    // What stands in front of an entry: its name and attributes. More is an attempt to fill the memory.
    private const int LongestHeader = 4 * 1024 * 1024;
    private const int LongestName = 4096;

    /// <summary>Lists a ZIP, TAR or TAR.GZ archive.</summary>
    /// <param name="path">The path.</param>
    /// <param name="ct">Cancels it.</param>
    /// <returns>The content.</returns>
    /// <exception cref="InvalidDataException">The file is damaged or no archive.</exception>
    public static Task<ArchiveContent> ReadAsync(string path, CancellationToken ct) => Task.Run(() => Read(path, ct), ct);

    private static ArchiveContent Read(string path, CancellationToken ct)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var root = new Folder(string.Empty);
        var extension = Path.GetExtension(path).ToUpperInvariant();
        var count = 0;
        var isCut = false;
        if (extension is ".TAR" or ".TGZ" || path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            using var unpacked = extension == ".TAR" ? (Stream)stream : new GZipStream(stream, CompressionMode.Decompress);
            using var watched = new WatchedStream(unpacked, ct);
            using var tar = new TarReader(watched);
            watched.Allow(LongestHeader);
            while (tar.GetNextEntry() is { } entry)
            {
                watched.Allow(entry.Length + LongestHeader); // the way to the next entry leads through this one
                ct.ThrowIfCancellationRequested();
                if (++count > MaximumEntries)
                {
                    isCut = true;
                    break;
                }

                if (entry.EntryType is not (TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes))
                {
                    root.Add(entry.Name.Length > LongestName ? entry.Name[..LongestName] : entry.Name, entry.EntryType == TarEntryType.Directory, entry.Length, entry.ModificationTime, false);
                }
            }
        }
        else if (extension == ".GZ")
        {
            // One packed file; its last four bytes are its size, up to 4 GB.
            stream.Seek(-4, SeekOrigin.End);
            Span<byte> size = stackalloc byte[4];
            stream.ReadExactly(size);
            root.Add(Path.GetFileNameWithoutExtension(path), false, BitConverter.ToUInt32(size), null, false);
        }
        else
        {
            using var watched = new WatchedStream(stream, ct);
            using var zip = new ZipArchive(watched, ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (++count > MaximumEntries)
                {
                    isCut = true;
                    break;
                }

                root.Add(entry.FullName, entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'), entry.Length, entry.LastWriteTime.Year > 1980 ? entry.LastWriteTime : null, entry.IsEncrypted);
            }
        }

        var top = root.Build();
        return new ArchiveContent(top.Children, root.CountFiles(), top.Size, isCut);
    }

    private sealed class Folder(string name)
    {
        private readonly Dictionary<string, Folder> _folders = new(StringComparer.Ordinal);
        private readonly List<ArchiveEntry> _files = [];
        private DateTimeOffset? _modified;

        public void Add(string path, bool isFolder, long size, DateTimeOffset? modified, bool isEncrypted)
        {
            var parts = path.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0 || parts is ["."])
            {
                return;
            }

            var folder = this;
            for (var i = 0; i < parts.Length - (isFolder ? 0 : 1) && i < 64; i++)
            {
                if (parts[i] != ".")
                {
                    if (!folder._folders.TryGetValue(parts[i], out var next))
                    {
                        folder._folders.Add(parts[i], next = new Folder(parts[i]));
                    }

                    folder = next;
                }
            }

            if (isFolder)
            {
                folder._modified = modified;
            }
            else
            {
                folder._files.Add(new ArchiveEntry(parts[^1], false, size, modified, isEncrypted));
            }
        }

        public int CountFiles() => _files.Count + _folders.Values.Sum(f => f.CountFiles());

        public ArchiveEntry Build()
        {
            var folders = _folders.Values.Select(f => f.Build()).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase);
            var children = folders.Concat(_files.OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)).ToArray();
            return new ArchiveEntry(name, true, children.Sum(c => c.Size), _modified) { Children = children };
        }
    }
}
