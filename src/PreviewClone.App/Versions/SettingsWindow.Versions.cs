using System.Globalization;
using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.Core.Abstractions.Persistence;

namespace PreviewClone.App.Views;

/// <summary>Settings › General: the Version History card (store size and Delete All Versions, M3-DESIGN §8).</summary>
internal sealed partial class SettingsWindow
{
    private SettingsCard? _versionsCard;

    /// <summary>Shows Settings › General scrolled to the Version History card (screenshot switch <c>--ai settings-versions</c>).</summary>
    internal void ShowVersionHistory()
    {
        if (_panes.Items.Count > 0 && !ReferenceEquals(_panes.SelectedItem, _panes.Items[0]))
        {
            _panes.SelectedItem = _panes.Items[0];
        }

        if (_versionsCard is not { } card)
        {
            return;
        }

        void Bring(object? sender, object e)
        {
            card.LayoutUpdated -= Bring;
            card.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0.3, AnimationDesired = false });
        }

        card.LayoutUpdated += Bring;
        card.InvalidateArrange();
    }

    private void AddVersionHistoryCard()
    {
        var services = App.Current.Services;
        if (services.GetService<IVersionStore>() is not { } store || services.GetService<IVersionTracker>() is not { } tracker)
        {
            return;
        }

        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Opacity = 0.75 };
        var delete = new Button { Content = "Delete All Versions…", IsEnabled = false };
        var confirm = new Button { Content = "Delete", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Right };
        var confirmPanel = new StackPanel { Spacing = 10, MaxWidth = 300 };
        confirmPanel.Children.Add(new TextBlock
        {
            Text = "Delete every earlier version of every file from this PC? File › Revert To can no longer bring them back. Your files themselves are not changed.",
            TextWrapping = TextWrapping.Wrap,
        });
        confirmPanel.Children.Add(confirm);
        var flyout = new Flyout { Content = confirmPanel };
        delete.Flyout = flyout;
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        panel.Children.Add(status);
        panel.Children.Add(delete);
        var card = new SettingsCard
        {
            Header = "Version History",
            Description = "Earlier versions are kept only on this PC: everything from the last 24 hours, then hourly, daily and weekly versions for up to a year (4 GB at most). History of deleted files ages out.",
            HeaderIcon = new FontIcon { Glyph = "" },
            Content = panel,
        };
        _content.Children.Add(card);
        _versionsCard = card;

        async Task RefreshAsync()
        {
            try
            {
                var stats = await store.StatsAsync().ConfigureAwait(true);
                status.Text = stats.VersionCount == 0
                    ? "No versions stored"
                    : string.Create(CultureInfo.CurrentCulture, $"{stats.VersionCount} versions of {stats.FileCount} files · {Sheets.FormatBytes(stats.StoredBytes)}");
                delete.IsEnabled = stats.VersionCount > 0;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Reading the Version Store size failed.");
                status.Text = "Size unavailable";
                delete.IsEnabled = true;
            }
        }

        confirm.Click += async (_, _) =>
        {
            flyout.Hide();
            delete.IsEnabled = false;
            try
            {
                await tracker.DeleteAllHistoryAsync().ConfigureAwait(true);
                await RefreshAsync().ConfigureAwait(true);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Deleting all versions failed.");
                status.Text = "Couldn’t delete the versions. Try again.";
                delete.IsEnabled = true;
            }
        };

        _ = RefreshAsync();
    }
}
