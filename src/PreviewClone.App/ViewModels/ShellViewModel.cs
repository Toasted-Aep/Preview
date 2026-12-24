using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PreviewClone.App.Helpers;
using PreviewClone.App.Hosting;
using PreviewClone.App.Imaging;
using PreviewClone.App.Overlay;
using PreviewClone.App.Scene3D;
using PreviewClone.App.Services;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Pdf;
using PreviewClone.Core.Abstractions.Preferences;
using PreviewClone.Core.Abstractions.Vision;
using PreviewClone.Core.Commands;
using PreviewClone.Core.Coordinates;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using PreviewClone.Core.Versioning;

namespace PreviewClone.App.ViewModels;

/// <summary>
/// View model of one shell window: the <see cref="WindowSession"/> (tabs = <see cref="DocumentGroup"/>s), the active
/// document, title block, sidebar contents and every toolbar / menu command. Engine work goes through Core ports only.
/// </summary>
internal sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private const double ThumbnailSidebarInset = 64;

    /// <summary>Applies the committed Adjust Color stack to image thumbnails (CPU reference; thumbnails are small).</summary>
    private static readonly PreviewClone.Core.Abstractions.Imaging.CpuImageAdjustmentProcessor s_thumbnailAdjuster = new();

    private readonly EngineServices _engines;
    private readonly DocumentService _documents;
    private readonly IPreferencesStore _preferences;
    private readonly ShellStateStore _shellState;
    private readonly BatchActionCatalog _catalog;
    private readonly BatchCommandRouter _router = new();
    private readonly ILogger _logger;
    private readonly List<IRelayCommand> _commands = [];
    private readonly Dictionary<Guid, PdfThumbnail> _pdfThumbCache = [];
    private DocumentGroup? _group;
    private PreviewDocument? _document;
    private CancellationTokenSource? _sidebarCts;
    private bool _isAltDown;
    private bool _isTabBarForced;
    private bool _isToolbarHidden;
    private string _searchText = string.Empty;
    private double _sidebarWidth = 240;
    private int _currentPageIndex;
    private bool _refreshQueued;
    private ColorRgba _highlightColor = ColorRgba.HighlightYellow;
    private TextMarkupStyle _highlightStyle = TextMarkupStyle.Highlight;
    private List<OutlineRow> _outlineRoots = [];

    /// <summary>Initializes a new instance of the <see cref="ShellViewModel"/> class.</summary>
    /// <param name="services">The root service provider.</param>
    /// <param name="session">The window session.</param>
    public ShellViewModel(IServiceProvider services, WindowSession session)
    {
        ArgumentNullException.ThrowIfNull(services);
        Session = session ?? throw new ArgumentNullException(nameof(session));
        Services = services;
        _engines = services.GetRequiredService<EngineServices>();
        _documents = services.GetRequiredService<DocumentService>();
        _preferences = services.GetRequiredService<IPreferencesStore>();
        _shellState = services.GetRequiredService<ShellStateStore>();
        _catalog = services.GetRequiredService<BatchActionCatalog>();
        _logger = services.GetRequiredService<ILogger<ShellViewModel>>();
        var closeSaveHost = new CloseSaveHost(this);
        _saves = new DocumentSaveFlow(Session, _work, closeSaveHost);
        _closes = new DocumentCloseFlow(Session, _work, _saves, closeSaveHost);
        _sidebarWidth = Math.Clamp(_shellState.Current.SidebarWidth, 160, 400);
        Session.SidebarMode = SidebarMode.Thumbnails;
        Session.PropertyChanged += OnSessionPropertyChanged;
        Session.Tabs.CollectionChanged += OnTabsChanged;
        _preferences.Changed += OnPreferencesChanged;
        Markup.SetAuthor(_preferences.Current.EffectiveAnnotationAuthor);

        OpenCommand = Async(OpenAsync);
        NewFromClipboardCommand = Async(NewFromClipboardAsync);
        SaveCommand = Async(() => SaveActiveDocumentAsync(saveAs: false), () => HasDocument && !IsReadOnly, concurrent: true);
        SaveAsCommand = Async(() => SaveActiveDocumentAsync(saveAs: true), () => HasDocument, concurrent: true);
        UndoCommand = Async(UndoAsync, () => _document?.CanUndo == true);
        RedoCommand = Async(RedoAsync, () => _document?.CanRedo == true);
        ZoomInCommand = Sync(() => Host?.Canvas?.ZoomIn(), () => HasDocument);
        ZoomOutCommand = Sync(() => Host?.Canvas?.ZoomOut(), () => HasDocument);
        ZoomToFitCommand = Sync(() => Host?.Canvas?.ZoomToFit(), () => HasDocument);
        ActualSizeCommand = Sync(() => Host?.Canvas?.ActualSize(), () => HasDocument);
        RotateCommand = Async(() => ExecuteBatchAsync(IsAltDown ? BatchActionNames.RotateRight : BatchActionNames.RotateLeft), () => CanEdit && !Is3D);
        RotateLeftCommand = Async(() => ExecuteBatchAsync(BatchActionNames.RotateLeft), () => CanEdit && !Is3D);
        RotateRightCommand = Async(() => ExecuteBatchAsync(BatchActionNames.RotateRight), () => CanEdit && !Is3D);
        FlipHorizontalCommand = Async(() => ExecuteBatchAsync(BatchActionNames.FlipHorizontal), () => CanEdit && IsImage);
        FlipVerticalCommand = Async(() => ExecuteBatchAsync(BatchActionNames.FlipVertical), () => CanEdit && IsImage);
        CropCommand = Async(CropAsync, () => CanEdit && !Is3D);
        DeleteCommand = Async(DeleteAsync, () => HasDocument);
        GoToPageCommand = Async(GoToPageAsync, () => IsPdf);
        NextPageCommand = Sync(() => GoToPage(CurrentPageIndex + 1), () => IsPdf);
        PreviousPageCommand = Sync(() => GoToPage(CurrentPageIndex - 1), () => IsPdf);
        BackCommand = Sync(GoBack, () => IsPdf && _document?.GetViewState<PdfViewState>().NavigationHistory.BackCount > 0);
        ForwardCommand = Sync(GoForward, () => IsPdf && _document?.GetViewState<PdfViewState>().NavigationHistory.ForwardCount > 0);
        ToggleInspectorCommand = Sync(() => Host?.ToggleInspector());
        ShareCommand = Sync(() => Host?.ShowShare(), () => _document?.FilePath is not null);
        SettingsCommand = Sync(() => Host?.ShowSettings());
        SlideshowCommand = Sync(() => Host?.StartSlideshow(), () => HasDocument && !Is3D);
        SearchCommand = Sync(() => Host?.FocusSearch());
        ToggleMarkupCommand = Sync(() => IsMarkupToolbarOpen = !IsMarkupToolbarOpen, () => HasDocument && !Is3D);
        ToggleFormFillingCommand = Sync(() => IsFormFillingOpen = !IsFormFillingOpen, () => IsPdf);
        AdjustSizeCommand = Async(AdjustSizeAsync, () => CanEdit && IsImage);
        ExportCommand = Async(ExportAsync, () => HasDocument);
        InsertBlankPageCommand = Async(InsertBlankPageAsync, () => CanEdit && IsPdf);
        InsertFromFileCommand = Async(InsertFromFilePickerAsync, () => CanEdit && IsPdf);
        CloseDocumentCommand = Async(CloseActiveDocumentAsync, () => HasDocument);
        PrintCommand = Async(PrintAsync, () => _document?.FilePath is not null && !Is3D);
        HighlightCommand = Sync(ApplyHighlight, () => IsPdf);
        AddBookmarkCommand = Sync(AddBookmark, () => IsPdf);
        SelectAllCommand = Sync(SelectAll, () => HasDocument);
        Import3DCommand = Async(Import3DAsync, () => Scene3DExtensions.Count > 0);
        InitializeSearch();
    }

    /// <summary>Raised when the sidebar thumbnail selection must be re-applied to the list (model-driven change).</summary>
    public event EventHandler? ThumbnailSelectionSynced;

    /// <summary>Raised when the active document changes (canvas, overlay and Inspector follow it).</summary>
    public event EventHandler? ActiveDocumentChanged;

    /// <summary>Gets the root service provider.</summary>
    public IServiceProvider Services { get; }

    /// <summary>Gets or sets the window services (set by the window after construction).</summary>
    public IShellHost? Host { get; set; }

    /// <summary>Gets the window session.</summary>
    public WindowSession Session { get; }

    /// <summary>Gets the Markup toolbar state.</summary>
    public MarkupViewModel Markup { get; } = new();

    /// <summary>Gets the thumbnails (pages / images / frames) of the active tab.</summary>
    public ObservableCollection<ThumbnailItem> Thumbnails { get; } = [];

    /// <summary>Gets the visible rows of the Table of Contents.</summary>
    public ObservableCollection<OutlineRow> OutlineRows { get; } = [];

    /// <summary>Gets the Highlights and Notes cards.</summary>
    public ObservableCollection<AnnotationCard> Annotations { get; } = [];

    /// <summary>Gets the bookmarks of the active PDF.</summary>
    public ObservableCollection<BookmarkItem> Bookmarks { get; } = [];

    /// <summary>Gets the active document group (tab).</summary>
    public DocumentGroup? ActiveGroup => _group;

    /// <summary>Gets the active document.</summary>
    public PreviewDocument? ActiveDocument => _document;

    /// <summary>Gets a value indicating whether a document is open.</summary>
    public bool HasDocument => _document is not null;

    /// <summary>Gets a value indicating whether the welcome surface is shown.</summary>
    public bool IsWelcomeVisible => _document is null;

    /// <summary>Gets a value indicating whether the active document is a PDF.</summary>
    public bool IsPdf => _document?.Kind == DocumentKind.Pdf;

    /// <summary>Gets a value indicating whether the active document is an image.</summary>
    public bool IsImage => _document?.Kind == DocumentKind.Image;

    /// <summary>Gets a value indicating whether the active document is read-only.</summary>
    public bool IsReadOnly => _document?.IsReadOnly ?? true;

    /// <summary>Gets a value indicating whether the active document can be edited.</summary>
    public bool CanEdit => _document is { IsReadOnly: false };

    /// <summary>Gets the title block's first line.</summary>
    public string Title => _document?.DisplayName ?? "Preview";

    /// <summary>Gets the title block's secondary line ("Page 1 of 29", "1 page — Edited", "Edited").</summary>
    public string Subtitle
    {
        get
        {
            if (_document is null)
            {
                return "No document";
            }

            // "Edited" / "Saved" (Auto-Save) come from the versioning hooks (Versions/ShellViewModel.Versioning.cs).
            var status = SaveStatusWord;
            var edited = status is null ? string.Empty : " — " + status;
            if (_document.Kind == DocumentKind.Scene3D)
            {
                return Subtitle3D(edited);
            }
            if (_document.Payload is PdfDocState pdf)
            {
                return pdf.PageCount == 1
                    ? "1 page" + edited
                    : $"Page {Math.Clamp(CurrentPageIndex + 1, 1, Math.Max(1, pdf.PageCount))} of {pdf.PageCount}{edited}";
            }

            if (status is not null)
            {
                return status;
            }

            if (_group is { Items.Count: > 1 } group)
            {
                return $"{group.IndexOf(_document.Id) + 1} of {group.Items.Count}";
            }

            return _document.Payload is ImageDocState image ? $"{image.PixelWidth} × {image.PixelHeight}" : string.Empty;
        }
    }

    /// <summary>Gets or sets the sidebar mode. Setting it is a choice of view: it dismisses the Search Results list.</summary>
    public SidebarMode SidebarMode
    {
        get => Session.SidebarMode;
        set
        {
            // Choosing a sidebar view (menu, shortcut, pill) while the Search Results list shows puts the list away, also
            // when the chosen view is the one under the list; the search stays on the canvas.
            DismissSearchResults();

            // M4-DESIGN §8: 3D documents show Object Hierarchy / Cameras, 2D documents the 2D modes.
            value = CoerceSidebarMode(value);
            RememberSidebarMode(value);
            if (Session.SidebarMode != value)
            {
                Session.SidebarMode = value;
            }
        }
    }

    /// <summary>Gets a value indicating whether the sidebar is visible.</summary>
    public bool IsSidebarVisible => Session.SidebarMode != SidebarMode.Hidden || IsSearchResultsVisible;

    /// <summary>Gets or sets the sidebar width in DIPs (persisted).</summary>
    public double SidebarWidth
    {
        get => _sidebarWidth;
        set
        {
            value = Math.Clamp(value, 160, 400);
            if (SetProperty(ref _sidebarWidth, value))
            {
                foreach (var item in Thumbnails)
                {
                    item.FitWidth(value - ThumbnailSidebarInset);
                }

                _shellState.Update(s => s with { SidebarWidth = value });
            }
        }
    }

    /// <summary>Gets or sets the PDF layout mode of the active document.</summary>
    public PdfLayoutMode LayoutMode
    {
        get => _document?.ViewState is PdfViewState pdf ? pdf.LayoutMode : _preferences.Current.PdfDefaultLayout;
        set
        {
            if (_document?.ViewState is PdfViewState pdf && pdf.LayoutMode != value)
            {
                pdf.LayoutMode = value;
                OnPropertyChanged();
                Host?.Canvas?.Invalidate();
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the Markup toolbar row is open.</summary>
    public bool IsMarkupToolbarOpen
    {
        get => Session.IsMarkupToolbarOpen;
        set
        {
            if (Session.IsMarkupToolbarOpen != value)
            {
                Session.IsMarkupToolbarOpen = value && HasDocument && !Is3D;
                if (!Session.IsMarkupToolbarOpen)
                {
                    Markup.SelectTool(MarkupTool.None);
                }
                else
                {
                    Session.IsFormFillingToolbarOpen = false;
                }
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether the Form Filling toolbar is open.</summary>
    public bool IsFormFillingOpen
    {
        get => Session.IsFormFillingToolbarOpen;
        set
        {
            if (Session.IsFormFillingToolbarOpen != value)
            {
                Session.IsFormFillingToolbarOpen = value && IsPdf;
                if (Session.IsFormFillingToolbarOpen)
                {
                    IsMarkupToolbarOpen = false;
                }
            }
        }
    }

    /// <summary>Gets or sets a value indicating whether View &gt; Show Tab Bar is on.</summary>
    public bool IsTabBarForced
    {
        get => _isTabBarForced;
        set
        {
            if (SetProperty(ref _isTabBarForced, value))
            {
                OnPropertyChanged(nameof(IsTabBarVisible));
            }
        }
    }

    /// <summary>Gets a value indicating whether the tab strip is shown (2+ tabs or forced).</summary>
    public bool IsTabBarVisible => Session.Tabs.Count >= 2 || _isTabBarForced;

    /// <summary>Gets or sets a value indicating whether the toolbar capsules are hidden (View &gt; Hide Toolbar).</summary>
    public bool IsToolbarHidden { get => _isToolbarHidden; set => SetProperty(ref _isToolbarHidden, value); }

    /// <summary>Gets or sets a value indicating whether Alt is held (Rotate flips to Rotate Right).</summary>
    public bool IsAltDown
    {
        get => _isAltDown;
        set
        {
            if (SetProperty(ref _isAltDown, value))
            {
                OnPropertyChanged(nameof(RotateTooltip));
            }
        }
    }

    /// <summary>Gets the Rotate button tooltip (flips with Alt).</summary>
    public string RotateTooltip => _isAltDown ? "Rotate Right (Ctrl+R)" : "Rotate Left (Ctrl+L)";

    /// <summary>Gets or sets the search query.</summary>
    public string SearchText { get => _searchText; set => SetProperty(ref _searchText, value ?? string.Empty); }

    /// <summary>Gets or sets a value indicating whether search matches case.</summary>
    public bool SearchMatchCase { get; set; }

    /// <summary>Gets or sets a value indicating whether search matches whole words.</summary>
    public bool SearchWholeWord { get; set; }

    /// <summary>Gets the search status ("3 of 12").</summary>
    public string SearchStatus => ComputeSearchStatus();

    /// <summary>Gets or sets the current page index (the page at the viewport centre).</summary>
    public int CurrentPageIndex
    {
        get => _currentPageIndex;
        set
        {
            if (SetProperty(ref _currentPageIndex, Math.Max(0, value)))
            {
                if (_document is { } doc && doc.ViewState.ActiveIndex != _currentPageIndex)
                {
                    doc.ViewState.ActiveIndex = _currentPageIndex;
                }

                OnPropertyChanged(nameof(Subtitle));
                OnPropertyChanged(nameof(PageNumberText));
                SelectOutlineRowForPage(_currentPageIndex);
                if (IsPdf && SidebarMode == SidebarMode.Thumbnails && _document?.ViewState.SelectedPageIds.Count <= 1)
                {
                    SelectCurrentPageThumbnail();
                }
            }
        }
    }

    /// <summary>Gets the 1-based page number text for the optional Page Number box.</summary>
    public string PageNumberText => HasDocument ? (CurrentPageIndex + 1).ToString(System.Globalization.CultureInfo.CurrentCulture) : string.Empty;

    /// <summary>Gets the page count of the active PDF (0 otherwise).</summary>
    public int PageCount => _document?.Payload is PdfDocState pdf ? pdf.PageCount : 0;

    /// <summary>Gets the current highlight colour.</summary>
    public ColorRgba HighlightColor => _highlightColor;

    /// <summary>Gets the current highlight style.</summary>
    public TextMarkupStyle HighlightStyle => _highlightStyle;

    /// <summary>Gets the optional toolbar items chosen in Customize Toolbar.</summary>
    public IReadOnlyList<OptionalToolbarItem> ToolbarItems => _shellState.Current.ToolbarItems;

#pragma warning disable SA1600 // Commands are self-describing.
    public IAsyncRelayCommand OpenCommand { get; }
    public IAsyncRelayCommand Import3DCommand { get; }

    public IAsyncRelayCommand NewFromClipboardCommand { get; }

    public IAsyncRelayCommand SaveCommand { get; }

    public IAsyncRelayCommand SaveAsCommand { get; }

    public IAsyncRelayCommand UndoCommand { get; }

    public IAsyncRelayCommand RedoCommand { get; }

    public IRelayCommand ZoomInCommand { get; }

    public IRelayCommand ZoomOutCommand { get; }

    public IRelayCommand ZoomToFitCommand { get; }

    public IRelayCommand ActualSizeCommand { get; }

    public IAsyncRelayCommand RotateCommand { get; }

    public IAsyncRelayCommand RotateLeftCommand { get; }

    public IAsyncRelayCommand RotateRightCommand { get; }

    public IAsyncRelayCommand FlipHorizontalCommand { get; }

    public IAsyncRelayCommand FlipVerticalCommand { get; }

    public IAsyncRelayCommand CropCommand { get; }

    public IAsyncRelayCommand DeleteCommand { get; }

    public IAsyncRelayCommand GoToPageCommand { get; }

    public IRelayCommand NextPageCommand { get; }

    public IRelayCommand PreviousPageCommand { get; }

    public IRelayCommand BackCommand { get; }

    public IRelayCommand ForwardCommand { get; }

    public IRelayCommand ToggleInspectorCommand { get; }

    public IRelayCommand ShareCommand { get; }

    public IRelayCommand SettingsCommand { get; }

    public IRelayCommand SlideshowCommand { get; }

    public IRelayCommand SearchCommand { get; }

    public IRelayCommand ToggleMarkupCommand { get; }

    public IRelayCommand ToggleFormFillingCommand { get; }

    public IAsyncRelayCommand AdjustSizeCommand { get; }

    public IAsyncRelayCommand ExportCommand { get; }

    public IAsyncRelayCommand InsertBlankPageCommand { get; }

    public IAsyncRelayCommand InsertFromFileCommand { get; }

    public IAsyncRelayCommand CloseDocumentCommand { get; }

    public IRelayCommand PrintCommand { get; }

    public IRelayCommand HighlightCommand { get; }

    public IRelayCommand AddBookmarkCommand { get; }

    public IRelayCommand SelectAllCommand { get; }
#pragma warning restore SA1600

    /// <summary>Gets the supported file extensions of the registered engines.</summary>
    public IReadOnlyList<string> SupportedExtensions => _documents.SupportedExtensions;

    /// <summary>Returns whether <paramref name="path"/> can be opened by a registered engine.</summary>
    /// <param name="path">The path.</param>
    /// <returns>Whether the file is supported.</returns>
    public bool IsSupportedFile(string path) => _documents.IsSupportedFile(path);

    /// <summary>Opens files: images go into one group (sidebar), every PDF gets its own tab.</summary>
    /// <param name="paths">The paths.</param>
    /// <param name="groupImages">Whether images share one group.</param>
    /// <returns>A task completing when every file was attempted.</returns>
    public async Task OpenFilesAsync(IEnumerable<string> paths, bool groupImages = true)
    {
        ArgumentNullException.ThrowIfNull(paths);
        DocumentGroup? imageGroup = null;
        var imageGroupAdded = false;
        foreach (var path in paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (Session.AllDocuments.FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase)) is { } existing)
            {
                ActivateDocument(existing);
                continue;
            }

            PreviewDocument? document;
            using var opening = BeginOpening(path);
            try
            {
                document = await _documents.OpenFileAsync(path, PromptPasswordAsync, opening.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (opening.Token.IsCancellationRequested)
            {
                _logger.LogInformation("Opening {Path} was cancelled.", path);
                continue;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                opening.Dispose(); // the message replaces the progress
                await ReportFailureAsync($"“{Path.GetFileName(path)}” couldn’t be opened.", ex).ConfigureAwait(true);
                continue;
            }

            if (document is null)
            {
                continue;
            }

            if (_closes.IsWindowClosed)
            {
                await document.DisposeAsync().ConfigureAwait(true);
                return;
            }

            // The same file may have been opened a second time while this one was being read: two editable copies of it would
            // save over each other.
            if (Session.AllDocuments.FirstOrDefault(d => string.Equals(d.FilePath, path, StringComparison.OrdinalIgnoreCase)) is { } opened)
            {
                await document.DisposeAsync().ConfigureAwait(true);
                ActivateDocument(opened);
                continue;
            }

            RegisterVersioning(document);
            if (document.Kind == DocumentKind.Image && groupImages)
            {
                if (imageGroupAdded && Session.FindGroup(imageGroup!.GroupId) is null)
                {
                    (imageGroup, imageGroupAdded) = (null, false); // Its tab was closed while this picture was being read.
                }

                imageGroup ??= new DocumentGroup();
                imageGroup.Add(document, activate: imageGroup.Items.Count == 0);
                if (!imageGroupAdded)
                {
                    Session.AddGroup(imageGroup);
                    imageGroupAdded = true;
                }
            }
            else
            {
                var group = new DocumentGroup();
                group.Add(document);
                Session.AddGroup(group);
            }

            _shellState.Update(s => s with
            {
                RecentPaths = new[] { path }.Concat(s.RecentPaths.Where(p => !string.Equals(p, path, StringComparison.OrdinalIgnoreCase))).Take(20).ToArray(),
            });
        }
    }

    /// <summary>Activates the tab with <paramref name="groupId"/>.</summary>
    /// <param name="groupId">The group id.</param>
    public void ActivateGroup(Guid groupId)
    {
        if (Session.FindGroup(groupId) is not null && Session.ActiveGroupId != groupId)
        {
            Session.ActiveGroupId = groupId;
        }
    }

    /// <summary>Applies the sidebar thumbnail selection to the model.</summary>
    /// <param name="selected">The selected items.</param>
    /// <param name="primary">The most recently selected item (becomes active / current).</param>
    public void OnThumbnailSelectionChanged(IReadOnlyList<ThumbnailItem> selected, ThumbnailItem? primary)
    {
        ArgumentNullException.ThrowIfNull(selected);
        foreach (var item in Thumbnails)
        {
            item.IsSelected = selected.Contains(item);
        }

        if (selected.Count == 0 || _document is null)
        {
            return;
        }

        primary ??= selected[^1];
        switch (primary.Kind)
        {
            case ThumbnailKind.PdfPage:
                _document.ViewState.SetSelectedPages(selected.Select(s => s.Id));
                if (_document.Payload is PdfDocState pdf && pdf.IndexOfPage(primary.Id) is var index and >= 0)
                {
                    GoToPage(index);
                }

                break;
            case ThumbnailKind.Document when _group is { } group:
                if (group.Find(primary.Id) is null)
                {
                    return;
                }

                group.Select(primary.Id, SelectionModifier.Replace);
                foreach (var other in selected.Where(s => s.Id != primary.Id && group.Find(s.Id) is not null))
                {
                    group.Select(other.Id, SelectionModifier.Toggle);
                }

                group.Activate(primary.Id);
                break;
            case ThumbnailKind.Frame:
                _document.ViewState.ActiveIndex = primary.Index;
                Host?.Canvas?.Invalidate();
                break;
        }
    }

    /// <summary>Moves thumbnails (drag-reorder): PDF pages through the structure editor, images within the group.</summary>
    /// <param name="newOrder">The item ids in the new order.</param>
    /// <returns>A task.</returns>
    public async Task ReorderAsync(IReadOnlyList<Guid> newOrder)
    {
        ArgumentNullException.ThrowIfNull(newOrder);
        try
        {
            if (_document is { Payload: PdfDocState pdf } doc && CanEdit && newOrder.Count == pdf.PageCount)
            {
                if (pdf.PageOrder.Select(p => p.Id).SequenceEqual(newOrder))
                {
                    return;
                }

                await doc.UndoStack.ExecuteAsync(_catalog.CreatePdfReorder(doc, newOrder)).ConfigureAwait(true);
            }
            else if (_group is { } group && Thumbnails.All(t => t.Kind == ThumbnailKind.Document))
            {
                for (var target = 0; target < newOrder.Count; target++)
                {
                    var from = group.IndexOf(newOrder[target]);
                    if (from >= 0 && from != target)
                    {
                        group.Move(from, target);
                    }
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync("The pages couldn’t be moved.", ex).ConfigureAwait(true);
        }

        QueueRefresh();
    }

    /// <summary>Inserts dropped files at <paramref name="index"/>: PDF pages are merged, images join the group.</summary>
    /// <param name="paths">The dropped files.</param>
    /// <param name="index">The insertion index in the thumbnail list.</param>
    /// <returns>A task.</returns>
    public Task InsertFilesAsync(IReadOnlyList<string> paths, int index) => InsertFilesAsync(CanEdit ? _document : null, paths, index);

    private async Task InsertFilesAsync(PreviewDocument? target, IReadOnlyList<string> paths, int index)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (target is { Payload: PdfDocState } doc)
        {
            foreach (var path in paths)
            {
                if (!Session.IsOpen(doc))
                {
                    return;
                }

                try
                {
                    if (string.Equals(Path.GetExtension(path), ".pdf", StringComparison.OrdinalIgnoreCase))
                    {
                        var pdf = doc.GetPayload<PdfDocState>(); // replaced when the document is reloaded meanwhile
                        index = Math.Clamp(index, 0, pdf.PageCount);
                        var before = pdf.PageCount;
                        await doc.UndoStack.ExecuteAsync(_catalog.CreatePdfInsertFile(doc, index, path)).ConfigureAwait(true);
                        index += pdf.PageCount - before;
                    }
                    else
                    {
                        await OpenFilesAsync([path]).ConfigureAwait(true);
                    }
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    await ReportFailureAsync($"“{Path.GetFileName(path)}” couldn’t be inserted.", ex).ConfigureAwait(true);
                }
            }

            QueueRefresh();
            return;
        }

        await OpenFilesAsync(paths).ConfigureAwait(true);
    }

    /// <summary>
    /// Extracts the selected PDF pages (or the dragged image) to a temporary file for drag-out. A PDF with staged redactions
    /// is exported redacted (M2-DESIGN §4), never extracted from the live handle.
    /// </summary>
    /// <param name="items">The dragged items.</param>
    /// <returns>The temporary file path, or <see langword="null"/>.</returns>
    public async Task<string?> ExtractForDragAsync(IReadOnlyList<ThumbnailItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        try
        {
            var paths = Services.GetRequiredService<AppPaths>();
            if (_document is { Payload: PdfDocState pdf } doc && _engines.PdfStructureEditor is { } editor && _engines.GetPdfHandle(doc) is { } handle)
            {
                var indices = items.Select(i => pdf.IndexOfPage(i.Id)).Where(i => i >= 0).Order().ToArray();
                if (indices.Length == 0)
                {
                    return null;
                }

                var name = $"{Path.GetFileNameWithoutExtension(doc.DisplayName)} (page {indices[0] + 1}{(indices.Length > 1 ? $"–{indices[^1] + 1}" : string.Empty)}).pdf";
                var target = paths.CreateTempFilePath(name);
                if (CountStagedRedactions(doc) > 0)
                {
                    // M2-DESIGN §4: pages leaving the app never carry content under staged redactions. The dragged copy is
                    // written by the export bus (redacted permanently, like Export); the open document keeps its staged boxes.
                    if (_engines.ExportService is not { } export)
                    {
                        _logger.LogWarning("Dragging pages with staged redactions needs the export engine; nothing was provided.");
                        return null;
                    }

                    var result = await export.ExportAsync(
                        new PreviewClone.Core.Abstractions.Export.ExportJobSpec(doc, PreviewClone.Core.Abstractions.Imaging.WellKnownFormatIds.Pdf, target, PageIndices: indices),
                        null,
                        CancellationToken.None).ConfigureAwait(true);
                    if (!result.Succeeded)
                    {
                        _logger.LogWarning("Redacting the dragged pages failed ({Status}: {Message}); nothing was provided.", result.Status, result.Message);
                        return null;
                    }

                    return target;
                }

                await editor.ExtractPagesAsync(handle, indices, target).ConfigureAwait(true);
                return target;
            }

            if (items.Count == 1 && items[0].Kind == ThumbnailKind.Document && _group?.Find(items[0].Id) is { FilePath: { } file } && File.Exists(file))
            {
                return file;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Extracting pages for drag-out failed.");
        }

        return null;
    }

    /// <summary>Navigates to the Table of Contents row's destination and selects it.</summary>
    /// <param name="row">The row.</param>
    public void ActivateOutlineRow(OutlineRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        foreach (var r in OutlineRows)
        {
            r.IsSelected = ReferenceEquals(r, row);
        }

        if (row.PageIndex is { } page)
        {
            GoToPage(page);
        }
    }

    /// <summary>Expands or collapses a Table of Contents row.</summary>
    /// <param name="row">The row.</param>
    public void ToggleOutlineRow(OutlineRow row)
    {
        ArgumentNullException.ThrowIfNull(row);
        row.IsExpanded = !row.IsExpanded;
        FlattenOutline();
    }

    /// <summary>Navigates to page <paramref name="pageIndex"/> (recorded in the navigation history).</summary>
    /// <param name="pageIndex">The page index.</param>
    public void GoToPage(int pageIndex)
    {
        if (_document?.Payload is not PdfDocState pdf || pdf.PageCount == 0)
        {
            return;
        }

        pageIndex = Math.Clamp(pageIndex, 0, pdf.PageCount - 1);
        if (_document.ViewState is PdfViewState view && pageIndex != CurrentPageIndex)
        {
            if (!view.NavigationHistory.HasCurrent)
            {
                view.NavigationHistory.Push(new PdfDestination(CurrentPageIndex));
            }

            view.NavigationHistory.Push(new PdfDestination(pageIndex));
        }

        Host?.Canvas?.GoToPage(pageIndex);
        CurrentPageIndex = pageIndex;
        NotifyCommands();
    }

    /// <summary>
    /// Runs the search for <see cref="SearchText"/> when it changed (going to the first hit once one is found); repeated calls
    /// step to the next (or previous) hit in the Search Results order. Typing searches PDFs live (ShellViewModel.Search.cs).
    /// </summary>
    /// <param name="backwards">Whether to step backwards.</param>
    /// <returns>A task.</returns>
    public Task SearchAsync(bool backwards = false) => StepSearchAsync(backwards);

    /// <summary>Sets the highlight colour/style from the Highlight pill menu.</summary>
    /// <param name="color">The colour.</param>
    /// <param name="style">The style.</param>
    public void SetHighlight(ColorRgba color, TextMarkupStyle style)
    {
        _highlightColor = color;
        _highlightStyle = style;
        Markup.SetTextMarkup(color, style);
        OnPropertyChanged(nameof(HighlightColor));
        OnPropertyChanged(nameof(HighlightStyle));
    }

    /// <summary>Shows or hides an optional toolbar item (persisted).</summary>
    /// <param name="item">The item.</param>
    /// <param name="visible">Whether it is shown.</param>
    public void SetToolbarItem(OptionalToolbarItem item, bool visible)
    {
        _shellState.Update(s =>
        {
            var items = s.ToolbarItems.Where(i => i != item).ToList();
            if (visible)
            {
                items.Add(item);
            }

            return s with { ToolbarItems = items.Order().ToArray() };
        });
        OnPropertyChanged(nameof(ToolbarItems));
    }

    /// <summary>Called by the canvas when the page at the viewport centre changes.</summary>
    /// <param name="pageIndex">The page index.</param>
    public void OnCanvasPageChanged(int pageIndex)
    {
        if (pageIndex != _currentPageIndex)
        {
            CurrentPageIndex = pageIndex;
        }
    }

    /// <summary>Re-evaluates every command's CanExecute.</summary>
    public void NotifyCommands()
    {
        foreach (var command in _commands)
        {
            command.NotifyCanExecuteChanged();
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _sidebarCts?.Cancel();
        _sidebarCts?.Dispose();
        _sidebarCts = null;
        Session.PropertyChanged -= OnSessionPropertyChanged;
        Session.Tabs.CollectionChanged -= OnTabsChanged;
        _preferences.Changed -= OnPreferencesChanged;
        DisposeVersioning();
        ObserveGroup(null);
    }

    internal async Task ReportFailureAsync(string title, Exception ex)
    {
        _logger.LogWarning(ex, "{Title}", title);
        await ShowMessageAsync(title, Scene3DFailure.Describe(ex)).ConfigureAwait(true);
    }

    internal Task ShowMessageAsync(string title, string message)
        => Host is { } host ? host.ShowMessageAsync(title, message) : Task.CompletedTask;

    internal async Task ExecuteBatchAsync(string actionName)
    {
        if (_group is null || _document is null)
        {
            return;
        }

        var action = _catalog.Find(actionName);
        if (action is null)
        {
            await ShowMessageAsync("This action isn’t available.", "The engine that provides it is not installed in this build.").ConfigureAwait(true);
            return;
        }

        await ExecuteBatchAsync(action).ConfigureAwait(true);
    }

    internal Task ExecuteBatchAsync(IBatchableAction action) => _group is { } group ? ExecuteBatchAsync(action, group) : Task.CompletedTask;

    private async Task ExecuteBatchAsync(IBatchableAction action, DocumentGroup group)
    {
        try
        {
            var result = await _router.ExecuteAsync(action, group).ConfigureAwait(true);
            if (result.HasFailures)
            {
                var failure = result.Items.First(i => i.Outcome == BatchItemOutcome.Failed);
                await ShowMessageAsync("The action couldn’t be completed for every item.", failure.Error?.Message ?? failure.Reason ?? string.Empty).ConfigureAwait(true);
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync("The action couldn’t be completed.", ex).ConfigureAwait(true);
        }

        QueueRefresh();
    }

    private static bool IsSameOrder(IReadOnlyList<ThumbnailItem> items, IReadOnlyList<Guid> ids)
        => items.Count == ids.Count && items.Select(i => i.Id).SequenceEqual(ids);

    /// <summary>Creates a command.</summary>
    /// <param name="execute">What it does.</param>
    /// <param name="canExecute">When it is available.</param>
    /// <param name="concurrent">
    /// Whether it stays available while it runs: Save has to work in one tab while another one is being written. The command then
    /// orders its runs itself.
    /// </param>
    private IAsyncRelayCommand Async(Func<Task> execute, Func<bool>? canExecute = null, bool concurrent = false)
    {
        var options = concurrent ? AsyncRelayCommandOptions.AllowConcurrentExecutions : AsyncRelayCommandOptions.None;
        var command = new AsyncRelayCommand(execute, canExecute ?? (static () => true), options);
        _commands.Add(command);
        return command;
    }

    private IRelayCommand Sync(Action execute, Func<bool>? canExecute = null)
    {
        var command = canExecute is null ? new RelayCommand(execute) : new RelayCommand(execute, canExecute);
        _commands.Add(command);
        return command;
    }

    private Task<string?> PromptPasswordAsync(string fileName, bool wasIncorrect)
        => Host is { } host ? host.PromptPasswordAsync(fileName, wasIncorrect) : Task.FromResult<string?>(null);

    private async Task OpenAsync()
    {
        if (Host is null)
        {
            return;
        }

        if (!_documents.HasEngines)
        {
            await ShowMessageAsync("Files can’t be opened yet.", "No document engines are installed in this build.").ConfigureAwait(true);
            return;
        }

        var files = await Host.PickFilesToOpenAsync(SupportedExtensions).ConfigureAwait(true);
        if (files.Count > 0)
        {
            await OpenFilesAsync(files, _preferences.Current.ImageOpenPolicy == OpenGroupingPolicy.GroupInOneWindow).ConfigureAwait(true);
        }
    }

    private async Task NewFromClipboardAsync()
    {
        try
        {
            var bitmap = await ClipboardImageReader.TryReadAsync().ConfigureAwait(true);
            if (bitmap is null)
            {
                await ShowMessageAsync("There’s no image on the clipboard.", "Copy an image, then choose New from Clipboard.").ConfigureAwait(true);
                return;
            }

            var document = await _documents.OpenBitmapAsync(bitmap, PreviewDocument.UntitledDisplayName + ".png").ConfigureAwait(true);
            if (_closes.IsWindowClosed)
            {
                await document.DisposeAsync().ConfigureAwait(true);
                return;
            }

            RegisterVersioning(document);
            var group = new DocumentGroup();
            group.Add(document);
            Session.AddGroup(group);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync("A new document couldn’t be created from the clipboard.", ex).ConfigureAwait(true);
        }
    }

    private async Task UndoAsync()
    {
        if (_document is { } doc)
        {
            try
            {
                await doc.UndoStack.UndoAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await ReportFailureAsync("Undo failed.", ex).ConfigureAwait(true);
            }

            QueueRefresh();
        }
    }

    private async Task RedoAsync()
    {
        if (_document is { } doc)
        {
            try
            {
                await doc.UndoStack.RedoAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await ReportFailureAsync("Redo failed.", ex).ConfigureAwait(true);
            }

            QueueRefresh();
        }
    }

    private async Task CropAsync()
    {
        if (Host?.OverlayPresenter?.Selection is not { HasArea: true } selection)
        {
            await ShowMessageAsync("Select an area to crop.", "Use Rectangular Selection in the Markup toolbar, then choose Crop (Ctrl+K).").ConfigureAwait(true);
            return;
        }

        var doc = _document;
        await ExecuteBatchAsync(_catalog.CreateCrop(selection.Bounds)).ConfigureAwait(true);
        if (ReferenceEquals(doc, _document))
        {
            Host?.OverlayPresenter?.ClearSelection();
        }
    }

    private async Task DeleteAsync()
    {
        if (Host?.OverlayPresenter is { } overlay && overlay.TryDeleteSelection())
        {
            return;
        }

        if (_document is { Payload: ImageDocState } image && CanEdit && Host?.OverlayPresenter?.Selection is { HasArea: true, Mask: { } mask })
        {
            await EraseSelectionAsync(image, mask).ConfigureAwait(true);
            return;
        }

        if (_document is { Payload: PdfDocState } && Thumbnails.Any(t => t.IsSelected) && CanEdit)
        {
            await ExecuteBatchAsync(BatchActionNames.DeletePages).ConfigureAwait(true);
            return;
        }

        if (_group is { Items.Count: > 1 } group && Thumbnails.Any(t => t.IsSelected && t.Kind == ThumbnailKind.Document))
        {
            foreach (var doc in group.SelectedItems.ToArray())
            {
                await _closes.CloseDocumentAsync(doc).ConfigureAwait(true);
            }

            QueueRefresh();
        }
    }

    /// <summary>
    /// Deletes the selected pixels to transparency (SPEC alpha guardrail): when the image's format cannot store
    /// transparency the Convert to PNG / Cancel sheet appears <em>before</em> any pixel changes; converting and erasing
    /// are then one undo step.
    /// </summary>
    private async Task EraseSelectionAsync(PreviewDocument doc, SelectionMask mask)
    {
        if (_engines.ImageEdits is not { } edits)
        {
            return;
        }

        try
        {
            var result = edits.CreateEraseSelection(doc, mask);
            IDocumentCommand? command = result.Command;
            if (result.RequiresConversionToPng)
            {
                if (Host?.XamlRoot is not { } root
                    || !await Views.Sheets.ConfirmAlphaConversionAsync(root, result.Guardrail.Reason ?? "This image format can’t store transparency.").ConfigureAwait(true)
                    || !Session.IsOpen(doc))
                {
                    return;
                }

                command = new CompositeCommand(
                    "Delete Selection",
                    [edits.CreateConvertToPng(doc), new PreviewClone.Imaging.Commands.EraseSelectionCommand(doc.GetPayload<ImageDocState>(), mask)],
                    CommandCategory.Raster);
            }

            if (command is not null)
            {
                await doc.UndoStack.ExecuteAsync(command).ConfigureAwait(true);
                if (ReferenceEquals(doc, _document))
                {
                    Host?.OverlayPresenter?.ClearSelection();
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await ReportFailureAsync("The selection couldn’t be deleted.", ex).ConfigureAwait(true);
        }

        QueueRefresh();
    }

    private async Task GoToPageAsync()
    {
        if (Host?.XamlRoot is not { } root || PageCount == 0)
        {
            return;
        }

        var doc = _document;
        var page = await Views.Sheets.ShowGoToPageAsync(root, CurrentPageIndex + 1, PageCount).ConfigureAwait(true);
        if (page is { } p && ReferenceEquals(doc, _document))
        {
            GoToPage(p - 1);
        }
    }

    private void GoBack()
    {
        if (_document?.ViewState is PdfViewState view && view.NavigationHistory.TryGoBack(out var destination))
        {
            Host?.Canvas?.GoToPage(destination.PageIndex);
            CurrentPageIndex = destination.PageIndex;
        }

        NotifyCommands();
    }

    private void GoForward()
    {
        if (_document?.ViewState is PdfViewState view && view.NavigationHistory.TryGoForward(out var destination))
        {
            Host?.Canvas?.GoToPage(destination.PageIndex);
            CurrentPageIndex = destination.PageIndex;
        }

        NotifyCommands();
    }

    private async Task AdjustSizeAsync()
    {
        if (_document is not { Payload: ImageDocState image } doc || _group is not { } group || Host?.XamlRoot is not { } root || image.Frames.Count == 0)
        {
            return;
        }

        var (width, height) = (image.PixelWidth, image.PixelHeight);
        var request = await Views.Sheets.ShowAdjustSizeAsync(root, image).ConfigureAwait(true);
        if (request is not { } r || !Session.IsOpen(doc))
        {
            return;
        }

        if (!ReferenceEquals(doc.Payload, image) || image.PixelWidth != width || image.PixelHeight != height)
        {
            // The new size was computed from a size the picture no longer has.
            await ShowMessageAsync($"“{doc.DisplayName}” was not resized.", "The picture changed while the sheet was open. Choose Adjust Size again.").ConfigureAwait(true);
            return;
        }

        await ExecuteBatchAsync(_catalog.CreateResize(r.Result, r.Resample, width, height), group).ConfigureAwait(true);
    }

    private async Task ExportAsync()
    {
        if (_document is not { } doc || Host?.XamlRoot is not { } root)
        {
            return;
        }

        if (doc.Kind == DocumentKind.Scene3D)
        {
            await Export3DAsync(null).ConfigureAwait(true);
            return;
        }

        if (_engines.ExportService is not { } export)
        {
            await ShowMessageAsync("Export isn’t available.", "The export engine is not installed in this build.").ConfigureAwait(true);
            return;
        }

        var batch = _group is { IsMultiSelection: true } g ? g.SelectedItems : [doc];
        if (!await ConfirmRedactedExportAsync(batch).ConfigureAwait(true) || Host is null)
        {
            return;
        }

        // Closed while the question was open: nothing is left to export of those.
        batch = [.. batch.Where(Session.IsOpen)];
        if (batch.Count == 0 || !Session.IsOpen(doc))
        {
            return;
        }

        var inUse = batch.Append(doc).Distinct().Select(_work.BeginWork).ToArray(); // closing waits for the export
        try
        {
            await Views.Sheets.ShowExportAsync(root, Host, export, doc, batch, _logger, PurgeHistoryAfterProtectedExportAsync).ConfigureAwait(true);
        }
        finally
        {
            foreach (var handle in inUse)
            {
                handle.Dispose();
            }
        }
    }

    /// <summary>
    /// An export wrote redacted or password-protected content: when it replaced an open document's own file, the plain
    /// earlier versions of that file are deleted from the Version Store (they would otherwise restore the removed content).
    /// </summary>
    private async Task PurgeHistoryAfterProtectedExportAsync(string path)
    {
        if (Versioning is not { } versioning)
        {
            return;
        }

        var full = Path.GetFullPath(path);
        var owners = Session.Tabs.SelectMany(g => g.Items)
            .Where(d => d.FilePath is { } p && string.Equals(Path.GetFullPath(p), full, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        foreach (var owner in owners)
        {
            await versioning.PurgeHistoryAsync(owner, path).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Asks once before exporting PDFs that hold staged redactions (M2-DESIGN §4 "Export scrubs too"): the export is
    /// redacted permanently, while the open documents keep their staged boxes and Undo history (no reload).
    /// </summary>
    /// <param name="batch">The documents about to be exported.</param>
    /// <returns><see langword="true"/> to continue.</returns>
    private async Task<bool> ConfirmRedactedExportAsync(IReadOnlyList<PreviewDocument> batch)
    {
        var counts = batch.Where(d => d.Kind == DocumentKind.Pdf).Select(CountStagedRedactions).Where(c => c > 0).ToArray();
        if (counts.Length == 0 || Host?.XamlRoot is not { } root)
        {
            return true;
        }

        return await Views.Sheets.ConfirmRedactedExportAsync(root, counts.Sum(), counts.Length).ConfigureAwait(true);
    }

    private async Task InsertBlankPageAsync()
    {
        if (_document is { Payload: PdfDocState } doc)
        {
            try
            {
                await doc.UndoStack.ExecuteAsync(_catalog.CreatePdfInsertBlank(doc, CurrentPageIndex + 1)).ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                await ReportFailureAsync("A page couldn’t be inserted.", ex).ConfigureAwait(true);
            }

            QueueRefresh();
        }
    }

    private async Task InsertFromFilePickerAsync()
    {
        if (Host is null)
        {
            return;
        }

        var (doc, index) = (_document, CurrentPageIndex + 1);
        var files = await Host.PickFilesToOpenAsync([".pdf"]).ConfigureAwait(true);
        if (files.Count > 0 && doc is not null && Session.IsOpen(doc) && !doc.IsReadOnly)
        {
            await InsertFilesAsync(doc, files, index).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Prints the saved file through the shell's print verb. A PDF with staged redactions is printed from a redacted
    /// temporary copy written by the export bus instead (M2-DESIGN §4: content under staged boxes never leaves the app, and
    /// the saved file still holds it — the printer may be a print-to-file driver); the open document keeps its staged boxes.
    /// </summary>
    /// <returns>A task.</returns>
    private async Task PrintAsync()
    {
        if (_document is not { FilePath: { } path } doc)
        {
            return;
        }

        try
        {
            var target = path;
            if (doc.Kind == DocumentKind.Pdf && CountStagedRedactions(doc) > 0)
            {
                target = await CreateRedactedPrintCopyAsync(doc, path).ConfigureAwait(true);
                if (target is null)
                {
                    return;
                }
            }

            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(target) { Verb = "print", UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            await ReportFailureAsync("The document couldn’t be sent to the printer.", ex).ConfigureAwait(true);
        }
    }

    /// <summary>Writes a permanently redacted copy of a PDF with staged redactions to a temporary file for printing.</summary>
    /// <param name="doc">The PDF document (not modified).</param>
    /// <param name="path">Its saved file (names the copy, so the print job keeps the document's name).</param>
    /// <returns>The copy, or <see langword="null"/> after telling the user why nothing can be printed.</returns>
    private async Task<string?> CreateRedactedPrintCopyAsync(PreviewDocument doc, string path)
    {
        if (_engines.ExportService is not { } export)
        {
            await ShowMessageAsync("The document couldn’t be printed.", "It has staged redactions, and printing applies them to a copy, which needs the export engine. It is not installed in this build.").ConfigureAwait(true);
            return null;
        }

        var target = Services.GetRequiredService<AppPaths>().CreateTempFilePath(Path.GetFileName(path));
        var result = await export.ExportAsync(
            new PreviewClone.Core.Abstractions.Export.ExportJobSpec(doc, PreviewClone.Core.Abstractions.Imaging.WellKnownFormatIds.Pdf, target),
            null,
            CancellationToken.None).ConfigureAwait(true);
        if (!result.Succeeded)
        {
            await ShowMessageAsync("The document couldn’t be printed.", "Applying the staged redactions to the print copy failed: " + (result.Message ?? result.Status.ToString())).ConfigureAwait(true);
            return null;
        }

        if (result.HasRedactionWarnings)
        {
            _logger.LogWarning("The redacted print copy of {Document} reported warnings: {Warnings}", doc.DisplayName, string.Join("; ", result.RedactionReport!.Warnings));
        }

        _logger.LogInformation("Printing a redacted copy of {Document} ({Count} staged redaction(s) applied to the copy only).", doc.DisplayName, CountStagedRedactions(doc));
        return target;
    }

    private void ApplyHighlight()
    {
        if (!IsMarkupToolbarOpen)
        {
            IsMarkupToolbarOpen = true;
        }

        Markup.SetTextMarkup(_highlightColor, _highlightStyle);
        if (Markup.ActiveTool != MarkupTool.TextMarkup)
        {
            Markup.SelectTool(MarkupTool.TextMarkup);
        }
    }

    private void AddBookmark()
    {
        if (_document?.Payload is not PdfDocState pdf || pdf.PageCount == 0)
        {
            return;
        }

        var page = pdf.PageOrder[Math.Clamp(CurrentPageIndex, 0, pdf.PageCount - 1)];
        if (pdf.Bookmarks.Any(b => b.PageId == page.Id))
        {
            return;
        }

        var bookmark = new PdfBookmark(Guid.NewGuid(), page.Id, page.Label is { Length: > 0 } label ? $"Page {label}" : $"Page {CurrentPageIndex + 1}", null);
        var doc = _document;
        _ = doc.UndoStack.ExecuteAsync(new DelegateCommand(
            "Add Bookmark",
            CommandCategory.Metadata,
            () => pdf.Bookmarks.Add(bookmark),
            () => pdf.Bookmarks.Remove(bookmark)));
        BuildBookmarks();
    }

    private void SelectAll()
    {
        if (Is3D)
        {
            SelectAll3D();
            return;
        }

        if (_group is { } group && Thumbnails.All(t => t.Kind == ThumbnailKind.Document))
        {
            group.SelectAll();
        }
        else if (_document?.Payload is PdfDocState pdf)
        {
            _document.ViewState.SetSelectedPages(pdf.PageOrder.Select(p => p.Id));
        }

        foreach (var item in Thumbnails)
        {
            item.IsSelected = true;
        }

        ThumbnailSelectionSynced?.Invoke(this, EventArgs.Empty);
    }

    private void ActivateDocument(PreviewDocument doc)
    {
        foreach (var group in Session.Tabs)
        {
            if (group.Find(doc.Id) is not null)
            {
                Session.ActiveGroupId = group.GroupId;
                group.Activate(doc.Id);
                return;
            }
        }
    }

    private void OnSessionPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(WindowSession.ActiveGroupId):
                ObserveGroup(Session.ActiveGroup);
                break;
            case nameof(WindowSession.SidebarMode):
                OnPropertyChanged(nameof(SidebarMode));
                OnPropertyChanged(nameof(IsSidebarVisible));
                RebuildSidebar();
                break;
            case nameof(WindowSession.IsMarkupToolbarOpen):
                OnPropertyChanged(nameof(IsMarkupToolbarOpen));
                break;
            case nameof(WindowSession.IsFormFillingToolbarOpen):
                OnPropertyChanged(nameof(IsFormFillingOpen));
                break;
        }
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(IsTabBarVisible));
        if (Session.ActiveGroup != _group)
        {
            ObserveGroup(Session.ActiveGroup);
        }
    }

    private void OnPreferencesChanged(object? sender, PreviewPreferences e)
    {
        UiThread.Post(() =>
        {
            Markup.SetAuthor(e.EffectiveAnnotationAuthor);
            Host?.Canvas?.Invalidate();
        });
    }

    private void ObserveGroup(DocumentGroup? group)
    {
        if (!ReferenceEquals(_group, group))
        {
            if (_group is not null)
            {
                _group.PropertyChanged -= OnGroupPropertyChanged;
                _group.Items.CollectionChanged -= OnGroupItemsChanged;
                _group.SelectionChanged -= OnGroupSelectionChanged;
            }

            _group = group;
            if (_group is not null)
            {
                _group.PropertyChanged += OnGroupPropertyChanged;
                _group.Items.CollectionChanged += OnGroupItemsChanged;
                _group.SelectionChanged += OnGroupSelectionChanged;
            }
        }

        ObserveDocument(group?.ActiveItem);
    }

    private void OnGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentGroup.ActiveItemId) or nameof(DocumentGroup.ActiveItem))
        {
            ObserveDocument(_group?.ActiveItem);
        }
    }

    private void OnGroupItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_group is { Items.Count: 0 } empty)
        {
            Session.RemoveGroup(empty.GroupId);
            return;
        }

        QueueRefresh();
    }

    private void OnGroupSelectionChanged(object? sender, EventArgs e)
    {
        if (_group is null || Thumbnails.Count == 0 || Thumbnails[0].Kind != ThumbnailKind.Document)
        {
            return;
        }

        foreach (var item in Thumbnails)
        {
            item.IsSelected = _group.SelectedItemIds.Contains(item.Id);
        }

        ThumbnailSelectionSynced?.Invoke(this, EventArgs.Empty);
    }

    private void ObserveDocument(PreviewDocument? document)
    {
        if (ReferenceEquals(_document, document))
        {
            RefreshState();
            return;
        }

        if (_document is not null)
        {
            _document.PropertyChanged -= OnDocumentPropertyChanged;
            _document.UndoStack.StateChanged -= OnUndoStackChanged;
            if (_document.Payload is PdfDocState oldPdf)
            {
                oldPdf.PageOrder.CollectionChanged -= OnPageOrderChanged;
                oldPdf.Bookmarks.CollectionChanged -= OnBookmarksChanged;
            }

            _document.Overlay.Changed -= OnOverlayChanged;
            _document.ViewState.PropertyChanged -= OnFrameViewStateChanged;
        }

        _document = document;
        if (_document is not null)
        {
            _document.PropertyChanged += OnDocumentPropertyChanged;
            _document.UndoStack.StateChanged += OnUndoStackChanged;
            if (_document.Payload is PdfDocState pdf)
            {
                pdf.PageOrder.CollectionChanged += OnPageOrderChanged;
                pdf.Bookmarks.CollectionChanged += OnBookmarksChanged;
            }

            _document.Overlay.Changed += OnOverlayChanged;
            _document.ViewState.PropertyChanged += OnFrameViewStateChanged;
            _currentPageIndex = Math.Max(0, _document.ViewState.ActiveIndex);
        }
        else
        {
            _currentPageIndex = 0;
            IsMarkupToolbarOpen = false;
            IsFormFillingOpen = false;
        }

        _pdfThumbCache.Clear();
        SyncSidebarModeToDocumentKind();
        if (Is3D)
        {
            IsMarkupToolbarOpen = false;
            IsFormFillingOpen = false;
        }

        OnPropertyChanged(nameof(ActiveDocument));
        OnPropertyChanged(nameof(CurrentPageIndex));
        OnPropertyChanged(nameof(LayoutMode));
        RefreshState();
        RebuildSidebar();
        ActiveDocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(PreviewDocument.DisplayName):
            case nameof(PreviewDocument.IsDirty):
            case nameof(PreviewDocument.CanUndo):
            case nameof(PreviewDocument.CanRedo):
            case nameof(PreviewDocument.PersistenceMode):
            case nameof(PreviewDocument.FilePath):
                RefreshState();
                break;
            case nameof(PreviewDocument.Payload):
                QueueRefresh();
                break;
        }
    }

    private void OnUndoStackChanged(object? sender, EventArgs e) => UiThread.Post(QueueRefresh);

    private void OnPageOrderChanged(object? sender, NotifyCollectionChangedEventArgs e) => UiThread.Post(QueueRefresh);

    private void OnBookmarksChanged(object? sender, NotifyCollectionChangedEventArgs e) => UiThread.Post(BuildBookmarks);

    private void OnOverlayChanged(object? sender, EventArgs e) => UiThread.Post(() =>
    {
        if (SidebarMode == SidebarMode.HighlightsAndNotes)
        {
            BuildAnnotations();
        }
    });

    private void QueueRefresh()
    {
        if (_refreshQueued)
        {
            return;
        }

        _refreshQueued = true;
        UiThread.Post(() =>
        {
            _refreshQueued = false;
            RefreshState();
            RebuildSidebar();
            Host?.Canvas?.Invalidate();
        }, Microsoft.UI.Dispatching.DispatcherQueuePriority.Low);
    }

    private void RefreshState()
    {
        OnPropertyChanged(nameof(HasDocument));
        OnPropertyChanged(nameof(IsWelcomeVisible));
        OnPropertyChanged(nameof(IsPdf));
        OnPropertyChanged(nameof(IsImage));
        OnPropertyChanged(nameof(Is3D));
        OnPropertyChanged(nameof(IsReadOnly));
        OnPropertyChanged(nameof(CanEdit));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(PageNumberText));
        NotifyCommands();
    }

    private void RebuildSidebar()
    {
        _sidebarCts?.Cancel();
        _sidebarCts?.Dispose();
        _sidebarCts = new CancellationTokenSource();
        var ct = _sidebarCts.Token;
        switch (SidebarMode)
        {
            case SidebarMode.Thumbnails:
            case SidebarMode.ContactSheet:
                _ = BuildThumbnailsAsync(ct);
                break;
            case SidebarMode.TableOfContents:
                _ = BuildOutlineAsync(ct);
                break;
            case SidebarMode.HighlightsAndNotes:
                BuildAnnotations();
                break;
            case SidebarMode.Bookmarks:
                BuildBookmarks();
                break;
        }
    }

    private async Task BuildThumbnailsAsync(CancellationToken ct)
    {
        var doc = _document;
        var group = _group;
        var items = new List<ThumbnailItem>();
        if (group is { Items.Count: > 1 })
        {
            for (var i = 0; i < group.Items.Count; i++)
            {
                var d = group.Items[i];
                var aspect = d.Payload is ImageDocState img && img.PixelWidth > 0 ? (double)img.PixelHeight / img.PixelWidth : 1.294;
                items.Add(new ThumbnailItem(ThumbnailKind.Document, d.Id, i, d.DisplayName, aspect) { IsSelected = group.SelectedItemIds.Contains(d.Id) });
            }
        }
        else if (doc?.Payload is PdfDocState pdf)
        {
            var selected = doc.ViewState.SelectedPageIds.ToHashSet();
            var useLabels = doc.ViewState is PdfViewState { UseLogicalPageNumbers: true };
            for (var i = 0; i < pdf.PageCount; i++)
            {
                var page = pdf.PageOrder[i];
                var size = pdf.GetEffectiveGeometry(page).DisplaySizePoints;
                var label = useLabels && !string.IsNullOrWhiteSpace(page.Label) ? page.Label! : (i + 1).ToString(System.Globalization.CultureInfo.CurrentCulture);
                items.Add(new ThumbnailItem(ThumbnailKind.PdfPage, page.Id, i, label, size.Height / Math.Max(1, size.Width))
                {
                    IsSelected = selected.Count > 0 ? selected.Contains(page.Id) : i == CurrentPageIndex,
                });
            }
        }
        else if (doc?.Payload is ImageDocState image)
        {
            var count = Math.Max(1, image.Frames.Count);
            for (var i = 0; i < count; i++)
            {
                var aspect = image.PixelWidth > 0 ? (double)image.PixelHeight / image.PixelWidth : 1;
                items.Add(new ThumbnailItem(count > 1 ? ThumbnailKind.Frame : ThumbnailKind.Document, count > 1 ? Guid.Empty : doc.Id, i, count > 1 ? $"{i + 1}" : doc.DisplayName, aspect)
                {
                    IsSelected = count > 1 ? i == doc.ViewState.ActiveIndex : true,
                });
            }
        }

        var width = SidebarWidth - ThumbnailSidebarInset;
        foreach (var item in items)
        {
            item.FitWidth(width);
        }

        if (!IsSameOrder(Thumbnails, items.Select(i => i.Id).ToArray()) || Thumbnails.Any(t => t.Kind == ThumbnailKind.Frame) || items.Any(i => i.Kind == ThumbnailKind.Frame))
        {
            Thumbnails.Clear();
            foreach (var item in items)
            {
                Thumbnails.Add(item);
            }
        }
        else
        {
            for (var i = 0; i < items.Count; i++)
            {
                Thumbnails[i].Label = items[i].Label;
                Thumbnails[i].Index = i;
                Thumbnails[i].IsSelected = items[i].IsSelected;
            }

            items = [.. Thumbnails];
        }

        ThumbnailSelectionSynced?.Invoke(this, EventArgs.Empty);
        await RenderThumbnailsAsync(doc, group, SelectThumbnailsToRender(items), ct).ConfigureAwait(true);
        TrimThumbnailCache();
    }

    /// <summary>Re-renders the sidebar thumbnail of one page of the active PDF (after an engine-side edit such as a form value).</summary>
    /// <param name="pageIndex">The page index.</param>
    /// <returns>A task that completes when the thumbnail is updated.</returns>
    public async Task RefreshPageThumbnailAsync(int pageIndex)
    {
        if (_document is not { Payload: PdfDocState } doc
            || Thumbnails.FirstOrDefault(t => t.Kind == ThumbnailKind.PdfPage && t.Index == pageIndex) is not { } item)
        {
            return;
        }

        try
        {
            _pdfThumbCache.Remove(item.Id); // the cache knows geometry, appearance and markup; the page content changed
            await RenderThumbnailsAsync(doc, null, [item], CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not (OutOfMemoryException or OperationCanceledException))
        {
            _logger.LogDebug(ex, "Refreshing the thumbnail of page {Page} failed.", pageIndex + 1);
        }
    }

    private async Task RenderThumbnailsAsync(PreviewDocument? doc, DocumentGroup? group, IReadOnlyList<ThumbnailItem> items, CancellationToken ct)
    {
        var scale = Host?.XamlRoot?.RasterizationScale ?? 1.0;
        var targetPixels = (int)Math.Ceiling(Math.Max(96, (SidebarMode == SidebarMode.ContactSheet ? 200 : SidebarWidth - ThumbnailSidebarInset) * scale));
        try
        {
            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                {
                    return;
                }

                switch (item.Kind)
                {
                    case ThumbnailKind.PdfPage when doc?.Payload is PdfDocState pdf && _engines.GetPdfHandle(doc) is { } handle:
                        var index = pdf.IndexOfPage(item.Id);
                        if (index < 0)
                        {
                            continue;
                        }

                        var geometry = pdf.GetEffectiveGeometry(pdf.PageOrder[index]);
                        if (FindCachedThumbnail(doc, item.Id, index, geometry) is { } cached)
                        {
                            item.Image = cached;
                            continue;
                        }

                        var thumbnail = await CreatePdfThumbnailAsync(doc, handle, index, geometry, targetPixels, ct).ConfigureAwait(true);
                        _pdfThumbCache[item.Id] = thumbnail;
                        item.Image = thumbnail.Image;
                        break;
                    case ThumbnailKind.Document when (group?.Find(item.Id) ?? doc) is { Payload: ImageDocState { Frames.Count: > 0 } img } imageDoc:
                        item.Image = await CreateFrameThumbnailAsync(imageDoc, img, 0, targetPixels, ct).ConfigureAwait(true);
                        break;
                    case ThumbnailKind.Document when group?.Find(item.Id) is { Payload: PdfDocState { PageCount: > 0 } first } pdfDoc && _engines.GetPdfHandle(pdfDoc) is { PageCount: > 0 } h:
                        item.Image = (await CreatePdfThumbnailAsync(pdfDoc, h, 0, first.GetEffectiveGeometry(first.PageOrder[0]), targetPixels, ct).ConfigureAwait(true)).Image;
                        break;
                    case ThumbnailKind.Frame when doc?.Payload is ImageDocState frames && item.Index < frames.Frames.Count:
                        item.Image = await CreateFrameThumbnailAsync(doc, frames, item.Index, targetPixels, ct).ConfigureAwait(true);
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer rebuild.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Rendering thumbnails failed.");
        }
    }

    private async Task BuildOutlineAsync(CancellationToken ct)
    {
        _outlineRoots = [];
        OutlineRows.Clear();
        if (_document is not { Kind: DocumentKind.Pdf } doc || _engines.GetPdfHandle(doc) is not { } handle)
        {
            return;
        }

        try
        {
            var nodes = await handle.GetOutlineAsync(ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested || !ReferenceEquals(doc, _document))
            {
                return;
            }

            _outlineRoots = nodes.Select(n => Convert(n, 0)).ToList();
            FlattenOutline();
            SelectOutlineRowForPage(CurrentPageIndex);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Reading the outline failed.");
        }

        static OutlineRow Convert(PdfOutlineNode node, int depth)
            => new(node.Title, node.HasDestination ? node.PageIndex : null, depth, node.Children.Select(c => Convert(c, depth + 1)).ToArray());
    }

    private void FlattenOutline()
    {
        var rows = new List<OutlineRow>();
        void Add(IEnumerable<OutlineRow> level)
        {
            foreach (var row in level)
            {
                rows.Add(row);
                if (row.IsExpanded)
                {
                    Add(row.Children);
                }
            }
        }

        Add(_outlineRoots);
        OutlineRows.Clear();
        foreach (var row in rows)
        {
            OutlineRows.Add(row);
        }
    }

    private void SelectOutlineRowForPage(int pageIndex)
    {
        if (OutlineRows.Count == 0)
        {
            return;
        }

        OutlineRow? best = null;
        foreach (var row in OutlineRows)
        {
            if (row.PageIndex is { } p && p <= pageIndex && (best?.PageIndex is not { } bp || p >= bp))
            {
                best = row;
            }
        }

        foreach (var row in OutlineRows)
        {
            row.IsSelected = ReferenceEquals(row, best);
        }
    }

    private void SelectCurrentPageThumbnail()
    {
        var changed = false;
        foreach (var item in Thumbnails)
        {
            var selected = item.Index == _currentPageIndex;
            changed |= item.IsSelected != selected;
            item.IsSelected = selected;
        }

        if (changed)
        {
            ThumbnailSelectionSynced?.Invoke(this, EventArgs.Empty);
        }
    }

    private void BuildAnnotations()
    {
        Annotations.Clear();
        if (_document is null)
        {
            return;
        }

        foreach (var record in _document.Overlay.ToAnnotationRecords()
                     .Where(r => r.IsTextMarkup || r.Kind is AnnotationKind.Note or AnnotationKind.FreeText)
                     .OrderBy(r => r.PageIndex).ThenBy(r => r.Bounds.Y))
        {
            var excerpt = string.IsNullOrWhiteSpace(record.Contents) ? record.Kind.ToString() : record.Contents!.Trim();
            var author = record.Author ?? _preferences.Current.EffectiveAnnotationAuthor ?? string.Empty;
            Annotations.Add(new AnnotationCard(record.Id, record.PageIndex, excerpt, author, record.Stroke));
        }
    }

    private void BuildBookmarks()
    {
        Bookmarks.Clear();
        if (_document?.Payload is not PdfDocState pdf)
        {
            return;
        }

        foreach (var bookmark in pdf.Bookmarks)
        {
            var index = pdf.IndexOfPage(bookmark.PageId);
            if (index >= 0)
            {
                Bookmarks.Add(new BookmarkItem(bookmark.Id, index, bookmark.Title));
            }
        }
    }
}
