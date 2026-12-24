using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using PreviewClone.App.Helpers;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace PreviewClone.App;

/// <summary>Sidebar (VISUAL-SPEC §3): modes, material, thumbnails selection, drag-reorder / drag-in / drag-out.</summary>
public sealed partial class MainWindow
{
    private SystemBackdropElement? _sidebarBackdrop;
    private SplitterHandle? _splitter;
    private double _splitterStartWidth;
    private bool _syncingSelection;
    private bool _internalDrag;

    private void ConfigureSidebar()
    {
        _splitter = new SplitterHandle();
        SidebarResizeHost.Children.Add(_splitter);

        // Long PDFs render page thumbnails on demand: only for realized rows (ShellViewModel.Thumbnails.cs).
        ThumbnailList.ContainerContentChanging += OnThumbnailContainerContentChanging;
        ContactSheetGrid.ContainerContentChanging += OnThumbnailContainerContentChanging;
        ConfigureSearchResults();
        _splitter.DragStarted += (_, _) => _splitterStartWidth = SidebarColumn.ActualWidth;
        _splitter.DragDelta += (_, dx) =>
        {
            if (ViewModel.SidebarMode != SidebarMode.ContactSheet)
            {
                ViewModel.SidebarWidth = _splitterStartWidth + dx;
                ApplySidebarMode();
            }
        };
        RootGrid.SizeChanged += (_, _) =>
        {
            if (ViewModel.SidebarMode == SidebarMode.ContactSheet)
            {
                ApplySidebarMode();
            }
        };
    }

    /// <summary>Sidebar material: SystemBackdropElement (desktop acrylic) tinted toward the spec colour; solid when glass is off.</summary>
    private void ApplySidebarMaterial()
    {
        var solid = _glassHost?.Policy.UseSolidFallback ?? false;
        if (!solid && _sidebarBackdrop is null)
        {
            try
            {
                _sidebarBackdrop = new SystemBackdropElement { SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop() };
                SidebarBackdropHost.Children.Add(_sidebarBackdrop);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogInformation(ex, "SystemBackdropElement is unavailable; the sidebar uses its solid fallback.");
                _sidebarBackdrop = null;
            }
        }

        if (_sidebarBackdrop is not null)
        {
            _sidebarBackdrop.Visibility = solid ? Visibility.Collapsed : Visibility.Visible;
        }

        // The tint sits above the acrylic (Grid order: fallback, backdrop host); move it on top when acrylic is active.
        SidebarRoot.Children.Remove(SidebarFallback);
        SidebarRoot.Children.Insert(_sidebarBackdrop is not null && !solid ? 1 : 0, SidebarFallback);
        SidebarFallback.Opacity = _sidebarBackdrop is not null && !solid ? 0.72 : 1.0;
    }

    private void ApplySidebarMode()
    {
        var mode = ViewModel.SidebarMode;

        // An active PDF search shows the Search Results list instead of the mode's view (MainWindow.Search.cs).
        var searching = ViewModel.IsSearchResultsVisible;
        Visibility Show(SidebarMode shown) => mode == shown && !searching ? Visibility.Visible : Visibility.Collapsed;
        ThumbnailList.Visibility = Show(SidebarMode.Thumbnails);
        OutlineList.Visibility = Show(SidebarMode.TableOfContents);
        AnnotationList.Visibility = Show(SidebarMode.HighlightsAndNotes);
        BookmarkList.Visibility = Show(SidebarMode.Bookmarks);
        ContactSheetGrid.Visibility = Show(SidebarMode.ContactSheet);
        HierarchyPanel.Visibility = Show(SidebarMode.ObjectHierarchy);
        CameraList.Visibility = Show(SidebarMode.Cameras);
        SearchResultsPanel.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        On3DSidebarModeApplied(mode);
        var width = searching ? ViewModel.SidebarWidth : mode switch
        {
            SidebarMode.Hidden => 0,
            SidebarMode.ContactSheet => Math.Max(ViewModel.SidebarWidth, BodyGrid.ActualWidth * 0.45),
            _ => ViewModel.SidebarWidth,
        };
        SidebarColumn.Width = new GridLength(width);
        UpdateSidebarEmptyText();

        (string Tip, bool Enabled) add = mode switch
        {
            SidebarMode.Thumbnails => ("Insert a blank page after the current page", ViewModel.IsPdf && ViewModel.CanEdit),
            SidebarMode.Bookmarks => ("Bookmark the current page (Ctrl+D)", ViewModel.IsPdf),
            SidebarMode.TableOfContents => ("Adding outline items needs an outline editor port (not in Milestone 1)", false),
            SidebarMode.Cameras => ("Add a Standard or Immersive camera at the current viewpoint", ViewModel.Is3D),
            _ => ("Add", false),
        };
        ToolTipService.SetToolTip(SidebarAddButton, add.Tip);
        SidebarAddButton.IsEnabled = add.Enabled;
        SidebarAddButton.Visibility = !searching && mode is SidebarMode.Thumbnails or SidebarMode.Bookmarks or SidebarMode.TableOfContents or SidebarMode.Cameras ? Visibility.Visible : Visibility.Collapsed;
        UpdateTitleBarRegions();
        UpdateSearchCollapse();
    }

    /// <summary>Shows the empty-state text for the current sidebar mode; re-run whenever a sidebar list changes.</summary>
    private void UpdateSidebarEmptyText()
    {
        var mode = ViewModel.SidebarMode;
        string? empty = null;
        if (ViewModel.HasDocument && !ViewModel.IsSearchResultsVisible)
        {
            empty = mode switch
            {
                SidebarMode.TableOfContents when ViewModel.OutlineRows.Count == 0 => ViewModel.IsPdf ? "This document has no table of contents." : "Only PDFs have a table of contents.",
                SidebarMode.HighlightsAndNotes when ViewModel.Annotations.Count == 0 => "No highlights or notes.",
                SidebarMode.Bookmarks when ViewModel.Bookmarks.Count == 0 => ViewModel.IsPdf ? "No bookmarks. Choose + to bookmark the current page." : "Only PDFs have bookmarks.",
                SidebarMode.ObjectHierarchy when ViewModel.HierarchyRows.Count == 0 => !ViewModel.Is3D ? "Only 3D scenes have an object hierarchy."
                    : _hierarchyLoading ? null
                    : HierarchySearchBox.Text.Length > 0 ? "No objects match." : "This scene has no objects.",
                SidebarMode.Cameras when ViewModel.CameraCards.Count == 0 => ViewModel.Is3D ? "No cameras. Choose + to add one at the current viewpoint." : "Only 3D scenes have cameras.",
                _ => null,
            };
        }

        SidebarEmptyText.Text = empty ?? string.Empty;
        SidebarEmptyText.Visibility = empty is null ? Visibility.Collapsed : Visibility.Visible;

        // In a 3D Object Hierarchy the message sits below the filter box instead of over it.
        SidebarEmptyText.Margin = mode == SidebarMode.ObjectHierarchy && ViewModel.Is3D ? new Thickness(16, 76, 16, 0) : new Thickness(16, 24, 16, 0);
    }

    private void OnSidebarPillClick(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        var searching = ViewModel.IsSearchResultsVisible;
        void Mode(string text, SidebarMode mode)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "SidebarMode", IsChecked = ViewModel.SidebarMode == mode && !searching };
            item.Click += (_, _) =>
            {
                // Choosing a view while the Search Results list shows replaces the list (the search stays on the canvas).
                ViewModel.DismissSearchResults();
                ViewModel.SidebarMode = mode;
                ApplySidebarMode();
            };
            flyout.Items.Add(item);
        }

        if (searching || ViewModel.CanShowSearchResults)
        {
            var results = new RadioMenuFlyoutItem { Text = "Search Results", GroupName = "SidebarMode", IsChecked = searching };
            results.Click += (_, _) => ViewModel.ShowSearchResults();
            flyout.Items.Add(results);
        }

        void Layout(string text, PdfLayoutMode layout)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "PdfLayout", IsChecked = ViewModel.IsPdf && ViewModel.LayoutMode == layout, IsEnabled = ViewModel.IsPdf };
            item.Click += (_, _) => ViewModel.LayoutMode = layout;
            flyout.Items.Add(item);
        }

        Mode("Hide Sidebar", SidebarMode.Hidden);
        if (ViewModel.Is3D)
        {
            // M4-DESIGN §8: the 2D modes are hidden for 3D documents; the sidebar menu shows the 3D modes.
            Mode("Object Hierarchy", SidebarMode.ObjectHierarchy);
            Mode("Cameras", SidebarMode.Cameras);
            flyout.ShowAt((FrameworkElement)sender);
            return;
        }

        Mode("Thumbnails", SidebarMode.Thumbnails);
        Mode("Table of Contents", SidebarMode.TableOfContents);
        Mode("Highlights and Notes", SidebarMode.HighlightsAndNotes);
        Mode("Bookmarks", SidebarMode.Bookmarks);
        Mode("Contact Sheet", SidebarMode.ContactSheet);
        flyout.Items.Add(new MenuFlyoutSeparator());
        Layout("Continuous Scroll", PdfLayoutMode.ContinuousScroll);
        Layout("Single Page", PdfLayoutMode.SinglePage);
        Layout("Two Pages", PdfLayoutMode.TwoPages);
        flyout.ShowAt((FrameworkElement)sender);
    }

    private void OnThumbnailSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection || sender is not ListViewBase list)
        {
            return;
        }

        var selected = list.SelectedItems.OfType<ThumbnailItem>().ToList();
        var primary = e.AddedItems.OfType<ThumbnailItem>().LastOrDefault();
        ViewModel.OnThumbnailSelectionChanged(selected, primary);
    }

    private void SyncThumbnailSelection()
    {
        _syncingSelection = true;
        try
        {
            foreach (var list in new ListViewBase[] { ThumbnailList, ContactSheetGrid })
            {
                foreach (var item in ViewModel.Thumbnails)
                {
                    var isSelected = list.SelectedItems.Contains(item);
                    if (item.IsSelected && !isSelected)
                    {
                        list.SelectedItems.Add(item);
                    }
                    else if (!item.IsSelected && isSelected)
                    {
                        list.SelectedItems.Remove(item);
                    }
                }
            }

            if (ViewModel.Thumbnails.FirstOrDefault(t => t.IsSelected) is { } first && ThumbnailList.Visibility == Visibility.Visible)
            {
                ThumbnailList.ScrollIntoView(first);
            }
        }
        finally
        {
            _syncingSelection = false;
        }
    }

    private void OnThumbnailContainerContentChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not ThumbnailItem item)
        {
            return;
        }

        if (args.InRecycleQueue)
        {
            ViewModel.OnThumbnailRecycled(item);
        }
        else if (args.Phase == 0)
        {
            ViewModel.OnThumbnailRealized(item);
        }
    }

    private void OnThumbnailKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Delete)
        {
            e.Handled = true;
            if (ViewModel.DeleteCommand.CanExecute(null))
            {
                ViewModel.DeleteCommand.Execute(null);
            }
        }
    }

    private void OnThumbnailDragStarting(object sender, DragItemsStartingEventArgs e)
    {
        _internalDrag = true;
        var items = e.Items.OfType<ThumbnailItem>().ToList();
        e.Data.RequestedOperation = DataPackageOperation.Move | DataPackageOperation.Copy;
        e.Data.SetDataProvider(StandardDataFormats.StorageItems, async request =>
        {
            var deferral = request.GetDeferral();
            try
            {
                var path = await ViewModel.ExtractForDragAsync(items);
                if (path is not null)
                {
                    var file = await StorageFile.GetFileFromPathAsync(path);
                    request.SetData(new List<IStorageItem> { file });
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Providing dragged pages failed.");
            }
            finally
            {
                deferral.Complete();
            }
        });
    }

    private void OnThumbnailDragCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _internalDrag = false;
        if (args.DropResult == DataPackageOperation.Move && ViewModel.Thumbnails.All(t => t.Kind != ThumbnailKind.Frame))
        {
            var order = ViewModel.Thumbnails.Select(t => t.Id).ToArray();
            RunGuarded(() => ViewModel.ReorderAsync(order), "Reordering pages");
        }
    }

    private void OnThumbnailDragOver(object sender, DragEventArgs e)
    {
        if (!_internalDrag && e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = ViewModel.IsPdf ? "Insert" : "Open";
            e.Handled = true;
        }
    }

    private async void OnThumbnailDrop(object sender, DragEventArgs e)
    {
        if (_internalDrag || !e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        e.Handled = true;
        var position = e.GetPosition(ThumbnailList);
        var index = ViewModel.Thumbnails.Count;
        for (var i = 0; i < ViewModel.Thumbnails.Count; i++)
        {
            if (ThumbnailList.ContainerFromIndex(i) is FrameworkElement container)
            {
                var top = container.TransformToVisual(ThumbnailList).TransformPoint(default).Y;
                if (position.Y < top + (container.ActualHeight / 2))
                {
                    index = i;
                    break;
                }
            }
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.OfType<StorageFile>().Select(f => f.Path).Where(p => !string.IsNullOrEmpty(p)).ToArray();
            deferral.Complete();
            deferral = null;
            await ViewModel.InsertFilesAsync(paths, index);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Dropping files on the sidebar failed.");
        }
        finally
        {
            deferral?.Complete();
        }
    }

    private void OnOutlineChevronClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is OutlineRow row)
        {
            ViewModel.ToggleOutlineRow(row);
        }
    }

    private void OnOutlineItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is OutlineRow row)
        {
            ViewModel.ActivateOutlineRow(row);
        }
    }

    private void OnAnnotationItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is AnnotationCard card)
        {
            ViewModel.GoToPage(card.PageIndex);
            _overlayPresenter?.RevealAnnotation(card.AnnotationId);
        }
    }

    private void OnBookmarkItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is BookmarkItem bookmark)
        {
            ViewModel.GoToPage(bookmark.PageIndex);
        }
    }

    private void OnSidebarAddClick(object sender, RoutedEventArgs e)
    {
        switch (ViewModel.SidebarMode)
        {
            case SidebarMode.Thumbnails:
                Run(ViewModel.InsertBlankPageCommand);
                break;
            case SidebarMode.Bookmarks:
                Run(ViewModel.AddBookmarkCommand);
                ApplySidebarMode();
                break;
            case SidebarMode.Cameras:
                ShowAddCameraMenu((FrameworkElement)sender);
                break;
        }
    }
}
