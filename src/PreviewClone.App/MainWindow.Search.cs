using System.ComponentModel;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Abstractions.Pdf;
using Windows.System;

namespace PreviewClone.App;

/// <summary>
/// The sidebar's Search Results list (MILESTONES "PDF viewing"): shown instead of the current sidebar view while a PDF
/// search is active (the previous view returns when the search is cleared), a live header ("Searching… 12 results",
/// "37 results", "No results"), the Search Rank / Page Order menu, and rows that navigate the canvas on click, Enter or
/// arrow keys while staying in sync with next/previous stepping. When a search finishes, its result count is announced to
/// screen readers (the header is a polite live region; a dismissed list or an image search uses a notification instead).
/// </summary>
public sealed partial class MainWindow
{
    private bool _syncingSearchSelection;
    private int _lastRevealedSearchRow = -1;

    private void ConfigureSearchResults()
    {
        SearchResultsList.ItemsSource = ViewModel.SearchResults;
        SearchResultsList.SelectionChanged += OnSearchResultSelectionChanged;
        SearchResultsList.ItemClick += OnSearchResultItemClick;
        SearchResultsList.KeyDown += OnSearchResultKeyDown;
        SearchSortButton.Click += OnSearchSortClick;
        ViewModel.SearchResultsChanged += (_, _) => SyncSearchResults();
        ViewModel.SearchFinished += (_, _) => AnnounceSearchResults();
        ViewModel.PropertyChanged += OnSearchResultsPropertyChanged;
        SyncSearchResults();
    }

    private void OnSearchResultsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ShellViewModel.IsSearchResultsVisible) or nameof(ShellViewModel.ActiveDocument)
            && ViewModel.IsSearchResultsVisible != (SearchResultsPanel.Visibility == Visibility.Visible))
        {
            ApplySidebarMode();
        }
    }

    /// <summary>Re-applies the model to the panel: visibility, header, sort caption, rows and the selected (current) row.</summary>
    private void SyncSearchResults()
    {
        var visible = ViewModel.IsSearchResultsVisible;
        if (visible != (SearchResultsPanel.Visibility == Visibility.Visible))
        {
            ApplySidebarMode();
        }

        SearchResultsHeader.Text = ViewModel.SearchResultsHeader;
        SearchSortText.Text = ViewModel.SearchSortOrder == PdfSearchSortOrder.PageOrder ? "Page Order" : "Search Rank";
        _syncingSearchSelection = true;
        try
        {
            var rows = ViewModel.SearchResults;
            if (!ReferenceEquals(SearchResultsList.ItemsSource, rows))
            {
                SearchResultsList.ItemsSource = rows;
                _lastRevealedSearchRow = -1;
            }

            var index = ViewModel.SelectedSearchResultIndex;
            if (index >= rows.Count)
            {
                index = -1;
            }

            if (SearchResultsList.SelectedIndex != index)
            {
                SearchResultsList.SelectedIndex = index;
            }

            if (index >= 0 && visible && index != _lastRevealedSearchRow)
            {
                var current = rows[index];
                SearchResultsList.ScrollIntoView(current);

                // After a re-sort the rows are replaced and the first call scrolls to an estimated offset before the new
                // containers are measured (the row could stay half hidden at the bottom); reveal it again once layout ran.
                DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => Helpers.UiThread.Guard(() =>
                {
                    if (ReferenceEquals(SearchResultsList.SelectedItem, current))
                    {
                        SearchResultsList.ScrollIntoView(current);
                    }
                }));
            }

            _lastRevealedSearchRow = index;
        }
        finally
        {
            _syncingSearchSelection = false;
        }
    }

    /// <summary>
    /// Announces the final result count ("13 results", "No results"): a WinUI live region is only read when the app raises
    /// <see cref="AutomationEvents.LiveRegionChanged"/> after changing its text, and a collapsed element is not read at all,
    /// so a dismissed list (or an image's Live Text search) raises a notification on the search box instead.
    /// </summary>
    private void AnnounceSearchResults()
    {
        var header = ViewModel.SearchResultsHeader;
        if (header.Length == 0)
        {
            return;
        }

        try
        {
            if (SearchResultsPanel.Visibility == Visibility.Visible)
            {
                SearchResultsHeader.Text = header;
                var peer = FrameworkElementAutomationPeer.FromElement(SearchResultsHeader) ?? FrameworkElementAutomationPeer.CreatePeerForElement(SearchResultsHeader);
                peer?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }
            else
            {
                var peer = FrameworkElementAutomationPeer.FromElement(SearchBox) ?? FrameworkElementAutomationPeer.CreatePeerForElement(SearchBox);
                peer?.RaiseNotificationEvent(AutomationNotificationKind.ActionCompleted, AutomationNotificationProcessing.MostRecent, header, "PreviewClone.SearchResults");
            }

            _logger.LogDebug("Announced the search result count: {Header}", header);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "The search result count could not be announced.");
        }
    }

    private void OnSearchResultSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingSearchSelection && SearchResultsList.SelectedItem is SearchResultRow row)
        {
            ViewModel.SelectSearchResult(row);
        }
    }

    private void OnSearchResultItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is SearchResultRow row)
        {
            ViewModel.SelectSearchResult(row, force: true);
        }
    }

    private void OnSearchResultKeyDown(object sender, KeyRoutedEventArgs e)
    {
        switch (e.Key)
        {
            case VirtualKey.Enter when SearchResultsList.SelectedItem is SearchResultRow row:
                e.Handled = true;
                ViewModel.SelectSearchResult(row, force: true);
                break;
            case VirtualKey.Escape:
                e.Handled = true;
                ((PreviewClone.App.Services.IShellHost)this).FocusSearch();
                break;
        }
    }

    private void OnSearchSortClick(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        void Order(string text, PdfSearchSortOrder order)
        {
            var item = new RadioMenuFlyoutItem { Text = text, GroupName = "SearchSort", IsChecked = ViewModel.SearchSortOrder == order };
            item.Click += (_, _) => ViewModel.SearchSortOrder = order;
            flyout.Items.Add(item);
        }

        Order("Search Rank", PdfSearchSortOrder.SearchRank);
        Order("Page Order", PdfSearchSortOrder.PageOrder);
        flyout.ShowAt((FrameworkElement)sender);
    }
}
