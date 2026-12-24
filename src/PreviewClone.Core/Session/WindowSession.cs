using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using PreviewClone.Core.Documents;

namespace PreviewClone.Core.Session;

/// <summary>
/// The state of one top-level window: its tabs (document groups), the active tab, chrome toggles and the ephemeral
/// compositor state.
/// </summary>
public sealed class WindowSession : ObservableModel
{
    private nint _hwnd;
    private Guid? _activeGroupId;
    private DocumentGroup? _observedGroup;
    private SidebarMode _sidebarMode = SidebarMode.Hidden;
    private bool _isMarkupToolbarOpen;
    private bool _isFormFillingToolbarOpen;
    private bool _isInspectorOpen;

    /// <summary>Initializes a new window session.</summary>
    /// <param name="windowId">The window identifier; a new one when omitted.</param>
    public WindowSession(Guid? windowId = null)
    {
        WindowId = windowId ?? Guid.NewGuid();
        Tabs.CollectionChanged += OnTabsChanged;
    }

    /// <summary>Gets the window identifier.</summary>
    public Guid WindowId { get; }

    /// <summary>Gets or sets the native window handle (set by the App once the window exists).</summary>
    public nint Hwnd
    {
        get => _hwnd;
        set => SetProperty(ref _hwnd, value);
    }

    /// <summary>Gets the tabs in display order.</summary>
    public ObservableCollection<DocumentGroup> Tabs { get; } = [];

    /// <summary>
    /// Gets or sets the active tab identifier. Must be <see langword="null"/> or the id of a tab in <see cref="Tabs"/>.
    /// </summary>
    /// <exception cref="ArgumentException">The identifier does not belong to a tab.</exception>
    public Guid? ActiveGroupId
    {
        get => _activeGroupId;
        set
        {
            if (value is { } id && FindGroup(id) is null)
            {
                throw new ArgumentException("The group does not belong to this window.", nameof(value));
            }

            SetActiveGroup(value);
        }
    }

    /// <summary>Gets the active tab, or <see langword="null"/>.</summary>
    public DocumentGroup? ActiveGroup => _activeGroupId is { } id ? FindGroup(id) : null;

    /// <summary>Gets the active document of the active tab, or <see langword="null"/>.</summary>
    public PreviewDocument? ActiveDocument => ActiveGroup?.ActiveItem;

    /// <summary>Gets or sets the sidebar mode.</summary>
    public SidebarMode SidebarMode
    {
        get => _sidebarMode;
        set => SetProperty(ref _sidebarMode, value);
    }

    /// <summary>Gets or sets a value indicating whether the Markup toolbar is open.</summary>
    public bool IsMarkupToolbarOpen
    {
        get => _isMarkupToolbarOpen;
        set => SetProperty(ref _isMarkupToolbarOpen, value);
    }

    /// <summary>Gets or sets a value indicating whether the Form Filling toolbar is open.</summary>
    public bool IsFormFillingToolbarOpen
    {
        get => _isFormFillingToolbarOpen;
        set => SetProperty(ref _isFormFillingToolbarOpen, value);
    }

    /// <summary>Gets or sets a value indicating whether the Inspector is open.</summary>
    public bool IsInspectorOpen
    {
        get => _isInspectorOpen;
        set => SetProperty(ref _isInspectorOpen, value);
    }

    /// <summary>Gets the ephemeral compositor state.</summary>
    public CompositorState Compositor { get; } = new();

    /// <summary>Gets every document of every tab.</summary>
    public IEnumerable<PreviewDocument> AllDocuments => Tabs.SelectMany(t => t.Items);

    /// <summary>Returns the tab with <paramref name="groupId"/>, or <see langword="null"/>.</summary>
    /// <param name="groupId">The group identifier.</param>
    /// <returns>The group.</returns>
    public DocumentGroup? FindGroup(Guid groupId) => Tabs.FirstOrDefault(t => t.GroupId == groupId);

    /// <summary>Returns the document with <paramref name="documentId"/> in any tab, or <see langword="null"/>.</summary>
    /// <param name="documentId">The document identifier.</param>
    /// <returns>The document.</returns>
    public PreviewDocument? FindDocument(Guid documentId) => AllDocuments.FirstOrDefault(d => d.Id == documentId);

    /// <summary>Returns whether <paramref name="document"/> itself is still open in one of the tabs.</summary>
    /// <param name="document">The document.</param>
    /// <returns><see langword="false"/> once it was closed.</returns>
    public bool IsOpen(PreviewDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        return !document.IsDisposed && AllDocuments.Contains(document, ReferenceEqualityComparer.Instance);
    }

    /// <summary>Appends a tab.</summary>
    /// <param name="group">The group.</param>
    /// <param name="activate">Whether to make it the active tab.</param>
    /// <exception cref="ArgumentException">The group is already part of the window.</exception>
    public void AddGroup(DocumentGroup group, bool activate = true)
    {
        ArgumentNullException.ThrowIfNull(group);
        if (FindGroup(group.GroupId) is not null)
        {
            throw new ArgumentException("The group is already part of this window.", nameof(group));
        }

        Tabs.Add(group);
        if (activate)
        {
            SetActiveGroup(group.GroupId);
        }
    }

    /// <summary>Removes a tab; when it was active, the following tab (or the new last tab) becomes active.</summary>
    /// <param name="groupId">The group identifier.</param>
    /// <returns><see langword="true"/> when a tab was removed.</returns>
    public bool RemoveGroup(Guid groupId)
    {
        var group = FindGroup(groupId);
        return group is not null && Tabs.Remove(group);
    }

    private void OnTabsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (Tabs.Count == 0)
        {
            SetActiveGroup(null);
            return;
        }

        if (_activeGroupId is null)
        {
            if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { Count: > 0 } added && added[0] is DocumentGroup first)
            {
                SetActiveGroup(first.GroupId);
            }

            return;
        }

        if (FindGroup(_activeGroupId.Value) is null)
        {
            var removedIndex = e.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace
                ? Math.Max(0, e.OldStartingIndex)
                : 0;
            SetActiveGroup(Tabs[Math.Min(removedIndex, Tabs.Count - 1)].GroupId);
        }
    }

    private void SetActiveGroup(Guid? id)
    {
        if (!SetProperty(ref _activeGroupId, id, nameof(ActiveGroupId)))
        {
            return;
        }

        if (_observedGroup is not null)
        {
            _observedGroup.PropertyChanged -= OnActiveGroupPropertyChanged;
        }

        _observedGroup = ActiveGroup;
        if (_observedGroup is not null)
        {
            _observedGroup.PropertyChanged += OnActiveGroupPropertyChanged;
        }

        OnPropertyChanged(nameof(ActiveGroup));
        OnPropertyChanged(nameof(ActiveDocument));
    }

    private void OnActiveGroupPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(DocumentGroup.ActiveItemId) or nameof(DocumentGroup.ActiveItem))
        {
            OnPropertyChanged(nameof(ActiveDocument));
        }
    }
}
