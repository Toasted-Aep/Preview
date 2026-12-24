using System.Globalization;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Ellipse = Microsoft.UI.Xaml.Shapes.Ellipse;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using PreviewClone.Core.Abstractions.Persistence;
using VirtualKey = Windows.System.VirtualKey;

namespace PreviewClone.App.Versions;

/// <summary>
/// The full-window Version History browser (M3-DESIGN §8): left the live document (read-only while browsing), right the
/// selected version rendered by the normal engines from a temporary copy, a vertical timeline (date, reason, size; arrow
/// keys, Page Up/Down, Home/End), and <b>Done</b> / <b>Restore a Copy</b> / <b>Restore</b>. Hosted over the whole shell
/// window; Esc is Done. The window's own keyboard shortcuts are suspended while it is open.
/// </summary>
internal sealed partial class VersionHistoryView : UserControl, IAsyncDisposable
{
    private const string SkeletonXaml =
        """
        <Grid xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml" Background="{ThemeResource SidebarFallbackBrush}">
          <Grid.RowDefinitions><RowDefinition Height="52" /><RowDefinition Height="*" /><RowDefinition Height="Auto" /></Grid.RowDefinitions>
          <StackPanel Margin="16,0,168,0" VerticalAlignment="Center" Spacing="1">
            <TextBlock x:Name="HeaderTitle" Text="Version History" Style="{StaticResource DocTitleTextStyle}" />
            <TextBlock x:Name="HeaderSubtitle" Style="{StaticResource DocSubtitleTextStyle}" />
          </StackPanel>
          <Border Height="1" VerticalAlignment="Bottom" Background="{ThemeResource SidebarSeparatorBrush}" />
          <Grid Grid.Row="1" Padding="16,14,16,0" ColumnSpacing="16">
            <Grid.ColumnDefinitions><ColumnDefinition Width="*" /><ColumnDefinition Width="*" /><ColumnDefinition Width="288" /></Grid.ColumnDefinitions>
            <ContentControl x:Name="LeftHost" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch" IsTabStop="False" />
            <ContentControl x:Name="RightHost" Grid.Column="1" HorizontalContentAlignment="Stretch" VerticalContentAlignment="Stretch" IsTabStop="False" />
            <Grid Grid.Column="2">
              <Grid.RowDefinitions><RowDefinition Height="Auto" /><RowDefinition Height="*" /></Grid.RowDefinitions>
              <StackPanel Margin="4,0,4,8" Spacing="1">
                <TextBlock Text="Versions" Style="{StaticResource DocTitleTextStyle}" />
                <TextBlock x:Name="TimelineSummary" Style="{StaticResource DocSubtitleTextStyle}" />
              </StackPanel>
              <Border Grid.Row="1" CornerRadius="8" Background="{ThemeResource CardBackgroundFillColorDefaultBrush}" BorderBrush="{ThemeResource SidebarSeparatorBrush}" BorderThickness="1">
                <Grid>
                  <ListView x:Name="Timeline" SelectionMode="Single" Padding="0,6" IsItemClickEnabled="False" TabIndex="0" />
                  <TextBlock x:Name="TimelineEmpty" Visibility="Collapsed" Margin="20" HorizontalAlignment="Center" VerticalAlignment="Center" TextAlignment="Center" TextWrapping="Wrap" FontSize="13" Foreground="{ThemeResource SecondaryTextBrush}" />
                </Grid>
              </Border>
            </Grid>
          </Grid>
          <Grid Grid.Row="2" Padding="16,14,16,16" ColumnSpacing="16">
            <Grid.ColumnDefinitions><ColumnDefinition Width="*" /><ColumnDefinition Width="*" /><ColumnDefinition Width="288" /></Grid.ColumnDefinitions>
            <StackPanel Orientation="Horizontal" Spacing="12">
              <Button x:Name="DoneButton" Content="Done" MinWidth="96" TabIndex="3" />
              <TextBlock x:Name="StatusText" VerticalAlignment="Center" FontSize="12" TextTrimming="CharacterEllipsis" Foreground="{ThemeResource SecondaryTextBrush}" />
            </StackPanel>
            <StackPanel Grid.Column="1" Orientation="Horizontal" HorizontalAlignment="Right" Spacing="8">
              <Button x:Name="RestoreCopyButton" Content="Restore a Copy" MinWidth="120" IsEnabled="False" TabIndex="1" />
              <Button x:Name="RestoreButton" Content="Restore" MinWidth="96" IsEnabled="False" Style="{StaticResource AccentButtonStyle}" TabIndex="2" />
            </StackPanel>
          </Grid>
        </Grid>
        """;

    private const string RowXaml =
        """
        <DataTemplate xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation" xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
          <Grid MinHeight="52" ColumnSpacing="10" Background="Transparent">
            <Grid.ColumnDefinitions><ColumnDefinition Width="14" /><ColumnDefinition Width="*" /></Grid.ColumnDefinitions>
            <Grid>
              <Grid.RowDefinitions><RowDefinition Height="*" /><RowDefinition Height="Auto" /><RowDefinition Height="*" /></Grid.RowDefinitions>
              <Rectangle x:Name="RailTop" Width="2" Margin="0,-6,0,0" HorizontalAlignment="Center" VerticalAlignment="Stretch" Fill="{ThemeResource SecondaryTextBrush}" Opacity="0.35" />
              <Ellipse x:Name="RailDot" Grid.Row="1" Width="10" Height="10" HorizontalAlignment="Center" Fill="{ThemeResource CardBackgroundFillColorDefaultBrush}" Stroke="{ThemeResource SelectionAccentBrush}" StrokeThickness="2" />
              <Rectangle x:Name="RailBottom" Grid.Row="2" Width="2" Margin="0,0,0,-6" HorizontalAlignment="Center" VerticalAlignment="Stretch" Fill="{ThemeResource SecondaryTextBrush}" Opacity="0.35" />
            </Grid>
            <StackPanel Grid.Column="1" Padding="0,8" VerticalAlignment="Center" Spacing="2">
              <TextBlock x:Name="RowWhen" FontSize="13" TextTrimming="CharacterEllipsis" Foreground="{ThemeResource GlyphBrush}" />
              <TextBlock x:Name="RowDetail" Style="{StaticResource DocSubtitleTextStyle}" />
              <TextBlock x:Name="RowBadge" FontSize="11" TextWrapping="Wrap" Foreground="{ThemeResource SelectionAccentBrush}" />
            </StackPanel>
          </Grid>
        </DataTemplate>
        """;

    private static DataTemplate? s_rowTemplate;

    private readonly VersionHistoryViewModel _model;
    private readonly Func<VersionInfo, Task<bool>> _restore;
    private readonly Func<VersionInfo, Task<bool>> _restoreCopy;
    private readonly ILogger _logger;
    private readonly PagePreviewPane _left;
    private readonly PagePreviewPane _right;
    private readonly TextBlock _headerSubtitle;
    private readonly TextBlock _timelineSummary;
    private readonly TextBlock _timelineEmpty;
    private readonly ListView _timeline;
    private readonly TextBlock _status;
    private readonly Button _done;
    private readonly Button _restoreButton;
    private readonly Button _restoreCopyButton;
    private readonly DispatcherQueueTimer _selectionTimer;
    private CancellationTokenSource? _previewCts;
    private bool _busy;
    private bool _disposed;

    /// <summary>Initializes a new instance of the <see cref="VersionHistoryView"/> class.</summary>
    /// <param name="model">The view model (owned by the view from now on).</param>
    /// <param name="restore">Restores a version over the live document; returns whether it happened.</param>
    /// <param name="restoreCopy">Writes a restored copy next to the file and opens it; returns whether it happened.</param>
    /// <param name="logger">The logger.</param>
    public VersionHistoryView(VersionHistoryViewModel model, Func<VersionInfo, Task<bool>> restore, Func<VersionInfo, Task<bool>> restoreCopy, ILogger logger)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _restore = restore ?? throw new ArgumentNullException(nameof(restore));
        _restoreCopy = restoreCopy ?? throw new ArgumentNullException(nameof(restoreCopy));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        var root = (Grid)XamlReader.Load(SkeletonXaml);
        _headerSubtitle = (TextBlock)root.FindName("HeaderSubtitle");
        _timelineSummary = (TextBlock)root.FindName("TimelineSummary");
        _timelineEmpty = (TextBlock)root.FindName("TimelineEmpty");
        _timeline = (ListView)root.FindName("Timeline");
        _status = (TextBlock)root.FindName("StatusText");
        _done = (Button)root.FindName("DoneButton");
        _restoreButton = (Button)root.FindName("RestoreButton");
        _restoreCopyButton = (Button)root.FindName("RestoreCopyButton");
        _left = new PagePreviewPane(logger);
        _right = new PagePreviewPane(logger);
        ((ContentControl)root.FindName("LeftHost")).Content = _left;
        ((ContentControl)root.FindName("RightHost")).Content = _right;
        AutomationProperties.SetName(_timeline, "Versions");
        AutomationProperties.SetName(this, "Version History");

        _done.Click += (_, _) => DoneRequested?.Invoke(this, EventArgs.Empty);
        _restoreButton.Click += (_, _) => _ = RunActionAsync(_restore, "Restoring…");
        _restoreCopyButton.Click += (_, _) => _ = RunActionAsync(_restoreCopy, "Writing a restored copy…");
        _timeline.SelectionChanged += (_, _) => OnSelectionChanged();
        _selectionTimer = Helpers.UiThread.CreateTimer(this, TimeSpan.FromMilliseconds(140), isRepeating: false, static view => _ = view.ShowSelectedAsync());

        // The shell window's accelerators (Ctrl+Z, Delete, …) must not reach the hidden document while browsing.
        ProcessKeyboardAccelerators += (_, e) => e.Handled = true;
        AddHandler(KeyDownEvent, new KeyEventHandler(OnKeyDown), handledEventsToo: true); // Esc even when a pane handled the key
        IsTabStop = false;
        TabFocusNavigation = KeyboardNavigationMode.Cycle;
        Content = root;
        Loaded += OnLoaded;
    }

    /// <summary>Raised when the browser should close (Done, Esc, or after a successful Restore / Restore a Copy).</summary>
    public event EventHandler? DoneRequested;

    /// <summary>Gets the live document being browsed.</summary>
    public Core.Documents.PreviewDocument Document => _model.Document;

    /// <summary>Gets a value indicating whether a Restore / Restore a Copy is running (Done and Esc wait for it).</summary>
    public bool IsBusy => _busy;

    /// <summary>Moves keyboard focus to the selected timeline entry (or the timeline), so arrow keys browse versions.</summary>
    public void FocusTimeline()
    {
        if (_disposed)
        {
            return;
        }

        if (_timeline.SelectedIndex >= 0 && _timeline.ContainerFromIndex(_timeline.SelectedIndex) is ListViewItem container)
        {
            container.Focus(FocusState.Keyboard);
        }
        else
        {
            _timeline.Focus(FocusState.Keyboard);
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _selectionTimer.Stop();
        _previewCts?.Cancel();
        _previewCts?.Dispose();
        _previewCts = null;
        _left.Dispose();
        _right.Dispose();
        await _model.DisposeAsync().ConfigureAwait(true);
    }

    private static DataTemplate RowTemplate => s_rowTemplate ??= (DataTemplate)XamlReader.Load(RowXaml);

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoaded;
        try
        {
            await InitializeAsync().ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // async void: never let an exception escape to the dispatcher.
            _logger.LogWarning(ex, "Opening the Version History browser failed.");
            _timelineEmpty.Text = "The versions of this document couldn’t be read.";
            _timelineEmpty.Visibility = Visibility.Visible;
            _right.ShowMessage(ex.Message);
        }
    }

    private async Task InitializeAsync()
    {
        var document = _model.Document;
        var fileName = Path.GetFileName(document.FilePath) ?? document.DisplayName;
        _headerSubtitle.Text = $"“{fileName}”";
        _left.SetCaption("Current Document", document.IsDirty ? "Live, read-only while browsing — unsaved changes are not in any version" : "Live, read-only while browsing");
        if (_model.CreateLiveSource() is { } live)
        {
            _left.SetSource(live, document.ViewState.ActiveIndex);
        }
        else
        {
            _left.ShowMessage("The current document can’t be shown.");
        }

        _right.SetCaption("Version", "Select a version in the timeline");
        _right.ShowBusy();
        _timeline.Focus(FocusState.Programmatic);
        await _model.LoadAsync(CancellationToken.None).ConfigureAwait(true);
        if (_disposed)
        {
            return;
        }

        var items = _model.Items;
        var count = items.Count;
        _headerSubtitle.Text = $"“{fileName}” · {count} {(count == 1 ? "version" : "versions")}";
        _timelineSummary.Text = count == 0 ? "No versions yet" : $"Newest first · {VersionText.Size(items.Sum(i => i.Version.SizeBytes))} of content";
        if (count == 0)
        {
            _timelineEmpty.Text = "No versions of this file are stored yet. Versions are kept when the file is opened, saved and restored.";
            _timelineEmpty.Visibility = Visibility.Visible;
            _right.ShowMessage("There’s nothing to compare yet.");
            return;
        }

        var now = DateTimeOffset.Now;
        var culture = CultureInfo.CurrentCulture;
        for (var i = 0; i < count; i++)
        {
            _timeline.Items.Add(CreateRow(items[i], i == 0, i == count - 1, now, culture));
        }

        // Start with the newest version that differs from the file as it is now (the current one is on the left already).
        var initial = Math.Max(0, items.ToList().FindIndex(item => !item.IsCurrent));
        _timeline.SelectedIndex = initial;
        _timeline.ScrollIntoView(_timeline.Items[initial]);

        // Deferred: a closing menu flyout restores focus to the element it came from after this runs.
        FocusTimeline();
        DispatcherQueue.TryEnqueue(DispatcherQueuePriority.Low, FocusTimeline);
    }

    private ListViewItem CreateRow(VersionTimelineItem item, bool first, bool last, DateTimeOffset now, CultureInfo culture)
    {
        var row = (Grid)RowTemplate.LoadContent();
        var when = item.WhenText(now, culture);
        var badges = item.IsCurrent ? ["Current", .. item.Badges] : item.Badges.ToList();
        var detail = $"{item.ReasonText} · {item.SizeText}";
        ((TextBlock)row.FindName("RowWhen")).Text = when;
        var badge = (TextBlock)row.FindName("RowBadge");
        badge.Text = string.Join(" · ", badges);
        badge.Visibility = badges.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ((TextBlock)row.FindName("RowDetail")).Text = detail;
        ((Rectangle)row.FindName("RailTop")).Visibility = first ? Visibility.Collapsed : Visibility.Visible;
        ((Rectangle)row.FindName("RailBottom")).Visibility = last ? Visibility.Collapsed : Visibility.Visible;
        if (badges.Count > 0)
        {
            var dot = (Ellipse)row.FindName("RailDot");
            dot.Fill = dot.Stroke;
        }

        var container = new ListViewItem { Content = row, Tag = item, Padding = new Thickness(10, 0, 12, 0), HorizontalContentAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(container, badges.Count > 0 ? $"{when}, {detail}, {string.Join(", ", badges)}" : $"{when}, {detail}");
        ToolTipService.SetToolTip(container, item.SnapshotCount > 1
            ? $"{item.Version.CreatedAt.ToLocalTime():F}\n{item.SnapshotCount} stored snapshots with this content"
            : item.Version.CreatedAt.ToLocalTime().ToString("F", culture));
        return container;
    }

    private VersionTimelineItem? SelectedItem => (_timeline.SelectedItem as ListViewItem)?.Tag as VersionTimelineItem;

    private void OnSelectionChanged()
    {
        UpdateButtons();
        if (SelectedItem is { } item)
        {
            _right.SetCaption(item.WhenText(DateTimeOffset.Now, CultureInfo.CurrentCulture), $"{item.ReasonText} · {item.SizeText} · read-only preview");
            _right.ShowBusy();
            _selectionTimer.Stop();
            _selectionTimer.Start(); // Debounce: holding an arrow key does not open every version on the way.
        }
    }

    private async Task ShowSelectedAsync()
    {
        if (_disposed || SelectedItem is not { } item)
        {
            return;
        }

        _previewCts?.Cancel();
        _previewCts?.Dispose();
        var cts = _previewCts = new CancellationTokenSource();
        try
        {
            var preview = await _model.OpenAsync(item, cts.Token).ConfigureAwait(true);
            if (_disposed || cts.IsCancellationRequested || !ReferenceEquals(SelectedItem, item))
            {
                return;
            }

            if (preview is null)
            {
                _right.ShowMessage("This version is password-protected. Select it again to enter its password.");
                return;
            }

            _right.SetSource(preview.Source, _left.CurrentPage);
        }
        catch (OperationCanceledException)
        {
            // Superseded by another selection.
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Opening version {Version} failed.", item.Version.Id.Value);
            if (!_disposed && ReferenceEquals(SelectedItem, item))
            {
                _right.ShowMessage($"This version couldn’t be opened.\n{ex.Message}");
            }
        }
    }

    private void UpdateButtons()
    {
        var item = SelectedItem;
        _restoreCopyButton.IsEnabled = !_busy && item is not null;
        _restoreButton.IsEnabled = !_busy && item is not null && _model.CanRestore && !(item.IsCurrent && !_model.Document.IsDirty);
        _done.IsEnabled = !_busy;
        ToolTipService.SetToolTip(_restoreButton, item is { IsCurrent: true } ? "This version is the file as it is now." : "Replace the document with this version. The current file is kept in Version History.");
        ToolTipService.SetToolTip(_restoreCopyButton, "Save this version next to the file as a new document and open it.");
    }

    private async Task RunActionAsync(Func<VersionInfo, Task<bool>> action, string status)
    {
        if (_busy || _disposed || SelectedItem is not { } item)
        {
            return;
        }

        _busy = true;
        _status.Text = status;
        UpdateButtons();
        var done = false;
        try
        {
            done = await action(item.Version).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "A Version History action failed.");
            _status.Text = ex.Message;
        }
        finally
        {
            _busy = false;
            if (!_disposed)
            {
                if (done)
                {
                    DoneRequested?.Invoke(this, EventArgs.Empty);
                }
                else
                {
                    if (_status.Text == status)
                    {
                        _status.Text = string.Empty;
                    }

                    UpdateButtons();
                }
            }
        }
    }

    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && !_busy)
        {
            e.Handled = true;
            DoneRequested?.Invoke(this, EventArgs.Empty);
        }
    }
}
