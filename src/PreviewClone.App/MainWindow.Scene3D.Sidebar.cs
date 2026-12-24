using Microsoft.Extensions.Logging;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using PreviewClone.App.Imaging;
using PreviewClone.App.Scene3D;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Scene3D;
using PreviewClone.Core.Session;
using Windows.System;

namespace PreviewClone.App;

/// <summary>
/// The 3D sidebar modes (M4-DESIGN §8): the Object Hierarchy (lazy prim tree through <c>GetPrimChildrenAsync</c>, Segoe Fluent
/// type icons, undoable eye toggles, a star on file reference roots, a name filter and selection synchronised with the
/// viewport) and the Cameras list (live low-res PBR thumbnails throttled to at most 2 fps and paused while hidden, lock
/// toggles, "+" to add a Standard or Immersive camera at the current viewpoint, click to look through).
/// </summary>
public sealed partial class MainWindow
{
    private const int MaxSearchResults = 500;
    private const int ThumbnailWidth = 224;

    private List<PrimRow> _primRoots = [];
    private CancellationTokenSource? _hierarchyCts;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _thumbnailTimer;
    private CancellationTokenSource? _thumbnailCts;
    private bool _thumbnailBusy;

    private void InitializeScene3DSidebar()
    {
        _thumbnailTimer = DispatcherQueue.CreateTimer();
        _thumbnailTimer.Interval = TimeSpan.FromMilliseconds(500); // ≤ 2 thumbnail frames per second (M4-DESIGN §8).
        _thumbnailTimer.IsRepeating = true;
        _thumbnailTimer.Tick += (_, _) => Helpers.UiThread.Guard(() => _ = UpdateCameraThumbnailsAsync());
        Closed += (_, _) =>
        {
            _thumbnailTimer.Stop();
            _thumbnailCts?.Cancel();
            _hierarchyCts?.Cancel();
        };
    }

    /// <summary>Starts or pauses the 3D sidebar work for the visible mode.</summary>
    private void On3DSidebarModeApplied(SidebarMode mode)
    {
        if (_thumbnailTimer is null)
        {
            return;
        }

        if (mode == SidebarMode.Cameras && _view3D is not null)
        {
            SyncCameraCards();
            if (!_thumbnailTimer.IsRunning)
            {
                _thumbnailTimer.Start();
                _ = UpdateCameraThumbnailsAsync();
            }
        }
        else
        {
            _thumbnailTimer.Stop();
        }
    }

    /// <summary>Rebuilds both 3D sidebar lists for a new active 3D view (or clears them).</summary>
    private void Rebuild3DSidebar()
    {
        _hierarchyCts?.Cancel();
        _hierarchyReloadQueued = false;
        _hierarchyLoading = false;
        _thumbnailCts?.Cancel();
        _primRoots = [];
        ViewModel.HierarchyRows.Clear();
        ViewModel.CameraCards.Clear();
        if (HierarchySearchBox.Text.Length > 0)
        {
            HierarchySearchBox.Text = string.Empty;
        }

        if (_view3D is not null)
        {
            _ = LoadHierarchyAsync(null);
            SyncCameraCards();
        }

        On3DSidebarModeApplied(ViewModel.SidebarMode);
        UpdateSidebarEmptyText();
    }

    /// <summary>Whether the Object Hierarchy is loading (the empty-state text waits for the result).</summary>
    private bool _hierarchyLoading;

    /// <summary>Whether the prims changed while the hierarchy was loading: one more load follows the running one.</summary>
    private bool _hierarchyReloadQueued;

    /// <summary>
    /// Reloads the Object Hierarchy, keeping the expanded rows. A running load always finishes, and however many changes
    /// arrive meanwhile cause one more load: a stream of changes can never keep the tree empty.
    /// </summary>
    private void ReloadHierarchy()
    {
        if (_hierarchyLoading)
        {
            _hierarchyReloadQueued = true;
            return;
        }

        _ = LoadHierarchyAsync(new HashSet<string>(Walk(_primRoots, expandedOnly: false).Where(r => r.IsExpanded).Select(r => r.Path), StringComparer.Ordinal));
    }

    private async Task LoadHierarchyAsync(ISet<string>? expanded)
    {
        _hierarchyCts?.Cancel();
        var cts = _hierarchyCts = new CancellationTokenSource();
        var ct = cts.Token;
        if (_view3D is not { } view)
        {
            return;
        }

        _hierarchyLoading = true;
        UpdateSidebarEmptyText();
        try
        {
            var roots = await LoadChildrenAsync(view, ScenePath.Root, 0, ct);
            if (expanded is null && (roots.Count == 1 ? roots[0].Path : SceneSelection.FindEnclosingRoot(view.Snapshot)) is { } main)
            {
                expanded = new HashSet<string>(StringComparer.Ordinal) { main }; // open the scene's main prim, also beside other root prims
            }

            if (expanded is not null)
            {
                await ExpandAsync(view, roots, expanded, ct);
            }

            if (ct.IsCancellationRequested || !ReferenceEquals(view, _view3D))
            {
                return;
            }

            _primRoots = roots;
            FlattenHierarchy();
            Sync3DSelection();
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer load.
        }
        finally
        {
            if (ReferenceEquals(cts, _hierarchyCts))
            {
                _hierarchyLoading = false;
                UpdateSidebarEmptyText();
                if (_hierarchyReloadQueued)
                {
                    _hierarchyReloadQueued = false;
                    ReloadHierarchy();
                }
            }
        }
    }

    private async Task<List<PrimRow>> LoadChildrenAsync(Scene3DDocumentView view, string path, int depth, CancellationToken ct)
    {
        IReadOnlyList<ScenePrimInfo> prims;
        try
        {
            prims = await view.Session.GetPrimChildrenAsync(path, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Listing the children of {Path} failed; using the snapshot.", path);
            prims = view.Snapshot.GetChildren(path);
        }

        ct.ThrowIfCancellationRequested();
        var snapshot = view.Snapshot;
        var selection = new HashSet<string>(view.Selection, StringComparer.Ordinal);
        return prims.Select(p => new PrimRow(p, depth)
        {
            IsEffectivelyVisible = IsEffectivelyVisible(snapshot, p.Path),
            IsSelected = selection.Contains(p.Path),
        }).ToList();
    }

    private async Task ExpandAsync(Scene3DDocumentView view, IReadOnlyList<PrimRow> rows, ISet<string> expanded, CancellationToken ct)
    {
        foreach (var row in rows)
        {
            if (!row.HasChildren || !expanded.Contains(row.Path))
            {
                continue;
            }

            row.Children ??= await LoadChildrenAsync(view, row.Path, row.Depth + 1, ct);
            row.IsExpanded = true;
            await ExpandAsync(view, row.Children, expanded, ct);
        }
    }

    private static bool IsEffectivelyVisible(SceneSnapshot snapshot, string path)
    {
        try
        {
            return snapshot.FindPrim(path) is null || snapshot.IsEffectivelyVisible(path);
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static IEnumerable<PrimRow> Walk(IEnumerable<PrimRow> rows, bool expandedOnly)
    {
        foreach (var row in rows)
        {
            yield return row;
            if (row.Children is { } children && (!expandedOnly || row.IsExpanded))
            {
                foreach (var child in Walk(children, expandedOnly))
                {
                    yield return child;
                }
            }
        }
    }

    /// <summary>Publishes the visible rows: the expanded tree, or the flat search results while filtering.</summary>
    private void FlattenHierarchy()
    {
        var rows = ViewModel.HierarchyRows;
        var query = HierarchySearchBox.Text.Trim();
        IEnumerable<PrimRow> visible;
        if (query.Length > 0 && _view3D is { } view)
        {
            var snapshot = view.Snapshot;
            var selection = new HashSet<string>(view.Selection, StringComparer.Ordinal);
            visible = snapshot.Prims
                .Where(p => p.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(MaxSearchResults)
                .Select(p => new PrimRow(p, 0, ScenePath.GetParent(p.Path) is { } parent && parent != ScenePath.Root ? parent : string.Empty)
                {
                    IsEffectivelyVisible = IsEffectivelyVisible(snapshot, p.Path),
                    IsSelected = selection.Contains(p.Path),
                })
                .ToList();
        }
        else
        {
            visible = Walk(_primRoots, expandedOnly: true).ToList();
        }

        rows.Clear();
        foreach (var row in visible)
        {
            rows.Add(row);
        }

        UpdateSidebarEmptyText();
    }

    /// <summary>Applies a scene change to the 3D sidebar lists.</summary>
    private void On3DSceneChangedForSidebar(SceneChange change)
    {
        if (_view3D is not { } view)
        {
            return;
        }

        if (change.Has(SceneChangeKind.Topology) || change.Has(SceneChangeKind.Stage))
        {
            ReloadHierarchy(); // Geometry changes (a skinned animation re-posing its meshes) keep the prims and do not come here.
        }
        else if (change.Has(SceneChangeKind.Visibility))
        {
            var snapshot = view.Snapshot;
            foreach (var row in Walk(_primRoots, expandedOnly: false).Concat(ViewModel.HierarchyRows))
            {
                if (snapshot.FindPrim(row.Path) is { } prim)
                {
                    row.IsHidden = prim.Visibility == PrimVisibility.Invisible;
                }

                row.IsEffectivelyVisible = IsEffectivelyVisible(snapshot, row.Path);
            }
        }

        if (change.Has(SceneChangeKind.Cameras) || change.Has(SceneChangeKind.Topology) || change.Has(SceneChangeKind.Stage))
        {
            SyncCameraCards();
        }
    }

    /// <summary>Mirrors the viewport selection in the Object Hierarchy, revealing selected prims.</summary>
    private void Sync3DSelection()
    {
        if (_view3D is not { } view)
        {
            return;
        }

        var selection = new HashSet<string>(view.Selection, StringComparer.Ordinal);
        foreach (var row in Walk(_primRoots, expandedOnly: false).Concat(ViewModel.HierarchyRows))
        {
            row.IsSelected = selection.Contains(row.Path);
        }

        if (selection.Count > 0 && HierarchySearchBox.Text.Length == 0)
        {
            _ = RevealInHierarchyAsync(view, view.Selection[^1]);
        }
    }

    private async Task RevealInHierarchyAsync(Scene3DDocumentView view, string path)
    {
        var ancestors = new List<string>();
        for (var p = ScenePath.GetParent(path); p is not null && p != ScenePath.Root; p = ScenePath.GetParent(p))
        {
            ancestors.Insert(0, p);
        }

        var changed = false;
        IReadOnlyList<PrimRow> level = _primRoots;
        try
        {
            foreach (var ancestor in ancestors)
            {
                if (level.FirstOrDefault(r => r.Path == ancestor) is not { } row)
                {
                    break;
                }

                if (row.Children is null)
                {
                    row.Children = await LoadChildrenAsync(view, row.Path, row.Depth + 1, _hierarchyCts?.Token ?? CancellationToken.None);
                }

                if (!row.IsExpanded)
                {
                    row.IsExpanded = true;
                    changed = true;
                }

                level = row.Children;
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (!ReferenceEquals(view, _view3D))
        {
            return;
        }

        if (changed)
        {
            FlattenHierarchy();
        }

        if (ViewModel.HierarchyRows.FirstOrDefault(r => r.Path == path) is { } target)
        {
            target.IsSelected = true;
            if (HierarchyPanel.Visibility == Visibility.Visible)
            {
                HierarchyList.ScrollIntoView(target);
            }
        }
    }

    private void OnHierarchySearchChanged(object sender, TextChangedEventArgs e) => FlattenHierarchy();

    private async void OnPrimChevronClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: PrimRow row } || _view3D is not { } view)
        {
            return;
        }

        try
        {
            if (!row.IsExpanded && row.Children is null)
            {
                row.Children = await LoadChildrenAsync(view, row.Path, row.Depth + 1, _hierarchyCts?.Token ?? CancellationToken.None);
            }

            row.IsExpanded = !row.IsExpanded;
            if (ReferenceEquals(view, _view3D))
            {
                FlattenHierarchy();
            }
        }
        catch (OperationCanceledException)
        {
            // The document changed while loading.
        }
    }

    private void OnPrimEyeClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: PrimRow row })
        {
            _ = Run3DEditAsync(view => view.ToggleVisibilityAsync(row.Path));
        }
    }

    private void OnHierarchyItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not PrimRow row || _view3D is not { } view)
        {
            return;
        }

        if (IsKeyDown(VirtualKey.Control) || IsKeyDown(VirtualKey.Shift))
        {
            view.ToggleSelection(row.Path);
        }
        else
        {
            view.Select([row.Path]);
        }
    }

    /// <summary>Synchronises the camera cards with the snapshot's cameras and the active look-through camera.</summary>
    private void SyncCameraCards()
    {
        var cards = ViewModel.CameraCards;
        if (_view3D is not { } view)
        {
            cards.Clear();
            return;
        }

        var cameras = view.Snapshot.Cameras;
        for (var i = cards.Count - 1; i >= 0; i--)
        {
            if (!cameras.Any(c => c.Path == cards[i].Path))
            {
                cards.RemoveAt(i);
            }
        }

        for (var i = 0; i < cameras.Count; i++)
        {
            var camera = cameras[i];
            var card = cards.FirstOrDefault(c => c.Path == camera.Path);
            if (card is null)
            {
                card = new CameraCard(camera);
                cards.Insert(Math.Min(i, cards.Count), card);
            }
            else if (!Equals(card.Camera, camera))
            {
                card.Camera = camera;
                card.RenderedStamp = null;
                card.NotifyCameraChanged();
            }

            card.IsActive = view.ActiveCameraPath == camera.Path;
        }

        UpdateSidebarEmptyText();
    }

    /// <summary>Renders the stale camera thumbnails (one timer tick; never overlapping).</summary>
    private async Task UpdateCameraThumbnailsAsync()
    {
        if (_thumbnailBusy || _view3D is not { } view || Viewport3D is not { } viewport)
        {
            return;
        }

        var hidden = ViewModel.SidebarMode != SidebarMode.Cameras || !ViewModel.IsSidebarVisible || !ViewModel.Is3D
            || AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } || IsVersionHistoryOpen;
        if (hidden)
        {
            _thumbnailTimer?.Stop(); // Paused while hidden; resumes when the Cameras mode is shown again.
            return;
        }

        _thumbnailBusy = true;
        _thumbnailCts?.Cancel();
        var cts = _thumbnailCts = new CancellationTokenSource();
        try
        {
            var snapshot = view.Snapshot;
            var stamp = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{snapshot.Revision}|{view.TimeCode:0.###}|{view.Appearance}|{view.Environment}|{view.ShowGrid}");
            foreach (var card in ViewModel.CameraCards.ToArray())
            {
                if (cts.IsCancellationRequested || !ReferenceEquals(view, _view3D))
                {
                    break;
                }

                if (card.RenderedStamp == stamp)
                {
                    continue;
                }

                var height = Math.Clamp((int)Math.Round(ThumbnailWidth / Math.Max(0.2, card.ThumbAspect)), 32, 448);
                var frame = await viewport.RenderCameraThumbnailAsync(card.Camera, ThumbnailWidth, height, cts.Token);
                if (frame is not null && !cts.IsCancellationRequested)
                {
                    card.Image = FrameBufferConversions.ToWriteableBitmap(FrameBufferConversions.ToBgra8Premultiplied(frame));
                    card.RenderedStamp = stamp;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Updating the camera thumbnails failed.");
        }
        finally
        {
            _thumbnailBusy = false;
        }
    }

    private void OnCameraItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is CameraCard card && _view3D is { } view)
        {
            view.LookThrough(view.ActiveCameraPath == card.Path ? null : card.Path);
            SyncCameraCards();
        }
    }

    private void OnCameraLockClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: CameraCard card })
        {
            _ = Run3DEditAsync(view => view.SetCameraLockedAsync(card.Path, !card.IsLocked));
        }
    }

    private void ShowAddCameraMenu(FrameworkElement anchor)
    {
        if (_view3D is null)
        {
            return;
        }

        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.TopEdgeAlignedLeft };
        var standard = new MenuFlyoutItem { Text = "Standard Camera", Icon = Glyph("\uE722", 14) };
        standard.Click += (_, _) => _ = Run3DEditAsync(v => v.AddCameraAtViewpointAsync(CameraKind.Standard, Viewport3D?.Aspect ?? 16.0 / 9));
        var immersive = new MenuFlyoutItem { Text = "Immersive Camera", Icon = Glyph("\uE7B3", 14) };
        immersive.Click += (_, _) => _ = Run3DEditAsync(v => v.AddCameraAtViewpointAsync(CameraKind.Immersive, Viewport3D?.Aspect ?? 16.0 / 9));
        flyout.Items.Add(standard);
        flyout.Items.Add(immersive);
        flyout.ShowAt(anchor);
    }
}
