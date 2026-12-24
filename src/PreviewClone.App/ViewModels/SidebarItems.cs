using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml.Media;
using PreviewClone.Core.Abstractions.Annotations;

namespace PreviewClone.App.ViewModels;

/// <summary>What a sidebar thumbnail represents.</summary>
public enum ThumbnailKind
{
    /// <summary>A PDF page (id = page id).</summary>
    PdfPage,

    /// <summary>A document of an image group (id = document id).</summary>
    Document,

    /// <summary>A frame of a multi-frame image (frame index = <see cref="ThumbnailItem.Index"/>).</summary>
    Frame,
}

/// <summary>One thumbnail of the Thumbnails / Contact Sheet sidebar (page, image or frame).</summary>
public sealed partial class ThumbnailItem : ObservableObject
{
    private string _label;
    private ImageSource? _image;
    private bool _isSelected;
    private double _thumbWidth = 160;
    private double _thumbHeight = 207;
    private int _index;

    /// <summary>Initializes a new instance of the <see cref="ThumbnailItem"/> class.</summary>
    /// <param name="kind">What the thumbnail shows.</param>
    /// <param name="id">The page id or document id.</param>
    /// <param name="index">The zero-based position.</param>
    /// <param name="label">The label (page number or file name).</param>
    /// <param name="aspectRatio">Height divided by width of the content.</param>
    public ThumbnailItem(ThumbnailKind kind, Guid id, int index, string label, double aspectRatio)
    {
        Kind = kind;
        Id = id;
        _index = index;
        _label = label;
        AspectRatio = double.IsFinite(aspectRatio) && aspectRatio > 0 ? aspectRatio : 1.294;
    }

    /// <summary>Gets what the thumbnail shows.</summary>
    public ThumbnailKind Kind { get; }

    /// <summary>Gets the page id (PDF) or document id (image group); <see cref="Guid.Empty"/> for frames.</summary>
    public Guid Id { get; }

    /// <summary>Gets the height / width ratio of the content.</summary>
    public double AspectRatio { get; }

    /// <summary>Gets or sets the zero-based position.</summary>
    public int Index { get => _index; set => SetProperty(ref _index, value); }

    /// <summary>Gets or sets the label (page number or file name).</summary>
    public string Label { get => _label; set => SetProperty(ref _label, value); }

    /// <summary>
    /// Returns the accessible name of the sidebar item (ListView items without an explicit automation name are announced
    /// through <see cref="object.ToString"/>): "Page 2" for PDF pages, otherwise the label.
    /// </summary>
    /// <returns>The name.</returns>
    public override string ToString() => Kind == ThumbnailKind.PdfPage ? $"Page {Label}" : Label;

    /// <summary>Gets or sets the rendered thumbnail.</summary>
    public ImageSource? Image { get => _image; set => SetProperty(ref _image, value); }

    /// <summary>Gets or sets a value indicating whether the item is selected (accent frame).</summary>
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    /// <summary>Gets or sets the displayed thumbnail width in DIPs.</summary>
    public double ThumbWidth { get => _thumbWidth; set => SetProperty(ref _thumbWidth, value); }

    /// <summary>Gets or sets the displayed thumbnail height in DIPs.</summary>
    public double ThumbHeight { get => _thumbHeight; set => SetProperty(ref _thumbHeight, value); }

    /// <summary>Sizes the thumbnail to <paramref name="width"/> keeping the aspect ratio (height capped at 1.6 × width).</summary>
    /// <param name="width">The target width in DIPs.</param>
    public void FitWidth(double width)
    {
        width = Math.Max(24, width);
        var height = width * AspectRatio;
        if (height > width * 1.6)
        {
            height = width * 1.6;
            width = height / AspectRatio;
        }

        ThumbWidth = Math.Round(width);
        ThumbHeight = Math.Round(height);
    }
}

/// <summary>A visible row of the flattened Table of Contents outline tree.</summary>
public sealed partial class OutlineRow : ObservableObject
{
    private bool _isExpanded;
    private bool _isSelected;

    /// <summary>Initializes a new instance of the <see cref="OutlineRow"/> class.</summary>
    /// <param name="title">The entry title.</param>
    /// <param name="pageIndex">The destination page, if any.</param>
    /// <param name="depth">The nesting depth (0 = top level).</param>
    /// <param name="children">The child entries.</param>
    public OutlineRow(string title, int? pageIndex, int depth, IReadOnlyList<OutlineRow> children)
    {
        Title = string.IsNullOrWhiteSpace(title) ? "(Untitled)" : title.Trim();
        PageIndex = pageIndex;
        Depth = depth;
        Children = children;
    }

    /// <summary>Gets the entry title.</summary>
    public string Title { get; }

    /// <summary>Gets the destination page index.</summary>
    public int? PageIndex { get; }

    /// <summary>Gets the nesting depth.</summary>
    public int Depth { get; }

    /// <summary>Gets the indentation in DIPs.</summary>
    public double IndentWidth => Depth * 14;

    /// <summary>Gets the child entries.</summary>
    public IReadOnlyList<OutlineRow> Children { get; }

    /// <summary>Gets a value indicating whether the entry has children (shows the disclosure chevron).</summary>
    public bool HasChildren => Children.Count > 0;

    /// <summary>Gets or sets a value indicating whether the children are shown.</summary>
    public bool IsExpanded { get => _isExpanded; set => SetProperty(ref _isExpanded, value); }

    /// <summary>Gets or sets a value indicating whether this is the selected (accent) row.</summary>
    public bool IsSelected { get => _isSelected; set => SetProperty(ref _isSelected, value); }

    /// <summary>Returns the accessible name of the list item.</summary>
    /// <returns>The name.</returns>
    public override string ToString() => Title;
}

/// <summary>A card of the Highlights and Notes sidebar.</summary>
/// <param name="AnnotationId">The annotation id.</param>
/// <param name="PageIndex">The page index.</param>
/// <param name="Excerpt">The highlighted text or note contents.</param>
/// <param name="Author">The author line.</param>
/// <param name="Color">The badge colour.</param>
public sealed record AnnotationCard(Guid AnnotationId, int PageIndex, string Excerpt, string Author, ColorRgba Color)
{
    /// <summary>Gets the "Page n" caption.</summary>
    public string PageCaption => $"Page {PageIndex + 1}";

    /// <summary>Gets the badge brush.</summary>
    public SolidColorBrush Badge => new(Microsoft.UI.ColorHelper.FromArgb(Color.A, Color.R, Color.G, Color.B));

    /// <summary>Returns the accessible name of the list item.</summary>
    /// <returns>The name.</returns>
    public override string ToString() => $"{PageCaption}: {Excerpt}";
}

/// <summary>An entry of the Bookmarks sidebar.</summary>
/// <param name="Id">The bookmark id.</param>
/// <param name="PageIndex">The page index.</param>
/// <param name="Title">The title.</param>
public sealed record BookmarkItem(Guid Id, int PageIndex, string Title)
{
    /// <summary>Gets the "Page n" caption.</summary>
    public string PageCaption => $"Page {PageIndex + 1}";

    /// <summary>Returns the accessible name of the list item.</summary>
    /// <returns>The name.</returns>
    public override string ToString() => $"{Title}, {PageCaption}";
}
