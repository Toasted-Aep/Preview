using System.Collections.ObjectModel;

namespace PreviewClone.Core.Documents;

/// <summary>The metadata of a document shown and edited by the Inspector.</summary>
public sealed class DocumentMetadata : ObservableModel
{
    private string? _altText;
    private GeoLocation? _location;
    private long _fileSizeBytes;
    private int? _pixelWidth;
    private int? _pixelHeight;
    private int? _pageCount;
    private string? _colorSpace;

    /// <summary>Gets every metadata entry (EXIF, IPTC, PDF info, ...).</summary>
    public ObservableCollection<MetadataEntry> Entries { get; } = [];

    /// <summary>Gets the keywords (IPTC/XMP keywords, synced to Windows Search <c>System.Keywords</c>).</summary>
    public ObservableCollection<string> Keywords { get; } = [];

    /// <summary>Gets or sets the image description (alt text).</summary>
    public string? AltText
    {
        get => _altText;
        set => SetProperty(ref _altText, value);
    }

    /// <summary>Gets or sets the GPS location, or <see langword="null"/> when absent (or removed).</summary>
    public GeoLocation? Location
    {
        get => _location;
        set => SetProperty(ref _location, value);
    }

    /// <summary>Gets or sets the file size in bytes (0 when unsaved).</summary>
    public long FileSizeBytes
    {
        get => _fileSizeBytes;
        set => SetProperty(ref _fileSizeBytes, value);
    }

    /// <summary>Gets or sets the pixel width (images), if known.</summary>
    public int? PixelWidth
    {
        get => _pixelWidth;
        set => SetProperty(ref _pixelWidth, value);
    }

    /// <summary>Gets or sets the pixel height (images), if known.</summary>
    public int? PixelHeight
    {
        get => _pixelHeight;
        set => SetProperty(ref _pixelHeight, value);
    }

    /// <summary>Gets or sets the page or frame count, if known.</summary>
    public int? PageCount
    {
        get => _pageCount;
        set => SetProperty(ref _pageCount, value);
    }

    /// <summary>Gets or sets the colour space description (e.g. the ICC profile name).</summary>
    public string? ColorSpace
    {
        get => _colorSpace;
        set => SetProperty(ref _colorSpace, value);
    }

    /// <summary>Returns the first entry with <paramref name="key"/> (ordinal, case-insensitive), or <see langword="null"/>.</summary>
    /// <param name="key">The entry key.</param>
    /// <returns>The entry.</returns>
    public MetadataEntry? Find(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        return Entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Returns the entries of one namespace, in insertion order.</summary>
    /// <param name="ns">The namespace.</param>
    /// <returns>The entries.</returns>
    public IReadOnlyList<MetadataEntry> GetEntries(MetadataNamespace ns) => Entries.Where(e => e.Namespace == ns).ToArray();
}
