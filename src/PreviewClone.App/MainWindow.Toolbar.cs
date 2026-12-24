using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using PreviewClone.App.Glass;
using PreviewClone.App.Helpers;
using PreviewClone.App.Overlay;
using PreviewClone.App.Services;
using PreviewClone.App.ViewModels;
using PreviewClone.Core.Abstractions.Annotations;
using PreviewClone.Core.Abstractions.Metadata;
using PreviewClone.Core.Documents;
using PreviewClone.Core.Session;
using Windows.System;

namespace PreviewClone.App;

/// <summary>Menus (VISUAL-SPEC §5), title proxy, highlight menu, tabs (§6), Markup toolbar (§7), customise toolbar.</summary>
public sealed partial class MainWindow
{
    private MenuBar? _menuBar;
    private bool _syncingTabs;
    private bool _showDocumentBackground = true;

    private static FontFamily IconFont => (FontFamily)Application.Current.Resources["ShellIconFontFamily"];

    private void BuildMenus()
    {
        _menuBar = new MenuBar { Height = 32 };
        foreach (var name in new[] { "File", "Edit", "View", "Go", "Tools", "Window", "Help" })
        {
            var item = new MenuBarItem { Title = name };
            _menuBar.Items.Add(item);
        }

        MenuBarHost.Children.Add(_menuBar);
        MenuBarHost.RegisterPropertyChangedCallback(UIElement.VisibilityProperty, (_, _) =>
        {
            if (MenuBarHost.Visibility == Visibility.Visible)
            {
                RefreshMenuBar();
            }
        });
        ViewModel.PropertyChanged += (_, _) =>
        {
            if (MenuBarHost.Visibility == Visibility.Visible)
            {
                RefreshMenuBar();
            }
        };
    }

    private void RefreshMenuBar()
    {
        if (_menuBar is null)
        {
            return;
        }

        foreach (var menu in _menuBar.Items)
        {
            menu.Items.Clear();
            foreach (var entry in BuildMenu(menu.Title))
            {
                menu.Items.Add(entry);
            }
        }
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight };
        foreach (var name in new[] { "File", "Edit", "View", "Go", "Tools", "Window", "Help" })
        {
            var sub = new MenuFlyoutSubItem { Text = name };
            foreach (var entry in BuildMenu(name))
            {
                sub.Items.Add(entry);
            }

            flyout.Items.Add(sub);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(Item(MenuBarHost.Visibility == Visibility.Visible ? "Hide Menu Bar" : "Show Menu Bar", () => SetMenuBarVisible(MenuBarHost.Visibility != Visibility.Visible), "Alt"));
        flyout.ShowAt((FrameworkElement)sender);
    }

    private IEnumerable<MenuFlyoutItemBase> BuildMenu(string name)
    {
        var vm = ViewModel;
        switch (name)
        {
            case "File":
                yield return Cmd("New from Clipboard", vm.NewFromClipboardCommand, "Ctrl+N");
                yield return Cmd("Open…", vm.OpenCommand, "Ctrl+O");
                var recent = new MenuFlyoutSubItem { Text = "Open Recent" };
                foreach (var path in _services.GetRequiredService<ShellStateStore>().Current.RecentPaths.Take(10))
                {
                    var p = path;
                    recent.Items.Add(Item(System.IO.Path.GetFileName(p), () => _ = vm.OpenFilesAsync([p]), enabled: File.Exists(p)));
                }

                recent.IsEnabled = recent.Items.Count > 0;
                yield return recent;
                yield return Cmd("Import 3D Scene…", vm.Import3DCommand);
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Close", vm.CloseDocumentCommand, "Ctrl+W");
                yield return Cmd(vm.SaveMenuText, vm.SaveCommand, "Ctrl+S");
                yield return Cmd("Save As…", vm.SaveAsCommand, "Ctrl+Shift+S");
                yield return Cmd("Export…", vm.ExportCommand);
                yield return BuildRevertToMenu();
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Share…", vm.ShareCommand);
                yield return Cmd("Print…", vm.PrintCommand, "Ctrl+P");
                yield return new MenuFlyoutSeparator();
                yield return Item("Close Window", () => _ = RequestCloseAsync());
                yield return Item("Quit Preview Clone", () => _ = App.Current.QuitAsync());
                break;
            case "Edit":
                yield return Cmd("Undo", vm.UndoCommand, "Ctrl+Z");
                yield return Cmd("Redo", vm.RedoCommand, "Ctrl+Y");
                yield return new MenuFlyoutSeparator();
                yield return Item("Copy", () => _liveText?.CopySelection(), "Ctrl+C", enabled: _liveText?.HasSelection == true);
                yield return Cmd("Delete", vm.DeleteCommand, "Del");
                yield return Cmd("Select All", vm.SelectAllCommand, "Ctrl+A");
                yield return CopySubjectMenuItem();
                yield return new MenuFlyoutSeparator();
                var insert = new MenuFlyoutSubItem { Text = "Insert", IsEnabled = vm.IsPdf && vm.CanEdit };
                insert.Items.Add(Cmd("Page from File…", vm.InsertFromFileCommand));
                insert.Items.Add(Cmd("Blank Page", vm.InsertBlankPageCommand));
                yield return insert;
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Find…", vm.SearchCommand, "Ctrl+F");
                break;
            case "View":
                yield return Toggle("Show Tab Bar", vm.IsTabBarForced, () => vm.IsTabBarForced = !vm.IsTabBarForced);
                yield return Item("Show All Tabs", ShowAllTabs, "Ctrl+Shift+\\", enabled: vm.Session.Tabs.Count > 1);
                yield return new MenuFlyoutSeparator();

                // While the Search Results list shows it is the checked view; choosing any view (also the one under the
                // list) puts the list away, and "Search Results" brings a dismissed list back.
                var searching = vm.IsSearchResultsVisible;
                yield return Icon(Radio("Hide Sidebar", "sidebar", vm.SidebarMode == SidebarMode.Hidden && !searching, () => vm.SidebarMode = SidebarMode.Hidden, "Ctrl+Alt+1"), "E8A0");
                yield return Icon(Radio("Thumbnails", "sidebar", vm.SidebarMode == SidebarMode.Thumbnails && !searching, () => vm.SidebarMode = SidebarMode.Thumbnails, "Ctrl+Alt+2"), "E8A9");
                yield return Icon(Radio("Table of Contents", "sidebar", vm.SidebarMode == SidebarMode.TableOfContents && !searching, () => vm.SidebarMode = SidebarMode.TableOfContents, "Ctrl+Alt+3"), "E8FD");
                yield return Icon(Radio("Highlights and Notes", "sidebar", vm.SidebarMode == SidebarMode.HighlightsAndNotes && !searching, () => vm.SidebarMode = SidebarMode.HighlightsAndNotes, "Ctrl+Alt+4"), "E7E6");
                yield return Icon(Radio("Bookmarks", "sidebar", vm.SidebarMode == SidebarMode.Bookmarks && !searching, () => vm.SidebarMode = SidebarMode.Bookmarks, "Ctrl+Alt+5"), "E8A4");
                yield return Icon(Radio("Contact Sheet", "sidebar", vm.SidebarMode == SidebarMode.ContactSheet && !searching, () => vm.SidebarMode = SidebarMode.ContactSheet, "Ctrl+Alt+6"), "F0E2");
                if (searching || vm.CanShowSearchResults)
                {
                    yield return Icon(Radio("Search Results", "sidebar", searching, vm.ShowSearchResults), "E721");
                }

                foreach (var entry in Build3DViewMenu())
                {
                    yield return entry;
                }

                yield return new MenuFlyoutSeparator();
                yield return Icon(Radio("Continuous Scroll", "layout", vm.IsPdf && vm.LayoutMode == PdfLayoutMode.ContinuousScroll, () => vm.LayoutMode = PdfLayoutMode.ContinuousScroll, "Ctrl+1", vm.IsPdf), "E8A5");
                yield return Icon(Radio("Single Page", "layout", vm.IsPdf && vm.LayoutMode == PdfLayoutMode.SinglePage, () => vm.LayoutMode = PdfLayoutMode.SinglePage, "Ctrl+2", vm.IsPdf), "E7C3");
                yield return Icon(Radio("Two Pages", "layout", vm.IsPdf && vm.LayoutMode == PdfLayoutMode.TwoPages, () => vm.LayoutMode = PdfLayoutMode.TwoPages, "Ctrl+3", vm.IsPdf), "E89A");
                yield return new MenuFlyoutSeparator();
                var proof = new MenuFlyoutSubItem { Text = "Soft Proof with Profile", IsEnabled = vm.IsImage };
                proof.Items.Add(new RadioMenuFlyoutItem { Text = "None", GroupName = "proof", IsChecked = true });
                proof.Items.Add(Disabled("Choose Profile…", "Colour-managed soft proofing is not available yet"));
                yield return proof;
                yield return Toggle("Show Document Background", _showDocumentBackground, ToggleDocumentBackground, "Ctrl+Alt+B", vm.IsPdf);
                yield return Toggle("Use Dark Appearance for PDF", vm.IsDarkAppearance, vm.ToggleDarkAppearance, enabled: vm.IsPdf);
                yield return Toggle("HDR Display", vm.IsHdrDisplayAllowed, () => vm.IsHdrDisplayAllowed = !vm.IsHdrDisplayAllowed);
                yield return new MenuFlyoutSeparator();
                yield return Icon(Cmd("Actual Size", vm.ActualSizeCommand, "Ctrl+0"), "E71E");
                yield return Icon(Cmd("Zoom to Fit", vm.ZoomToFitCommand, "Ctrl+9"), "E9A6");
                yield return Icon(Cmd("Zoom In", vm.ZoomInCommand, "Ctrl+Plus"), "E8A3");
                yield return Icon(Cmd("Zoom Out", vm.ZoomOutCommand, "Ctrl+Minus"), "E71F");
                yield return Icon(Item("Zoom to Selection", ZoomToSelection, "Ctrl+*", enabled: _overlayPresenter?.Selection is { HasArea: true }), "E71E");
                yield return new MenuFlyoutSeparator();
                yield return Icon(Toggle("Show Markup Toolbar", vm.IsMarkupToolbarOpen, () => vm.IsMarkupToolbarOpen = !vm.IsMarkupToolbarOpen, "Ctrl+Shift+A", vm.HasDocument), "E70F");
                yield return Item(vm.IsToolbarHidden ? "Show Toolbar" : "Hide Toolbar", () => vm.IsToolbarHidden = !vm.IsToolbarHidden, "Ctrl+Alt+T");
                yield return Icon(Item("Customize Toolbar…", ShowCustomizeToolbar), "E90F");
                yield return new MenuFlyoutSeparator();
                yield return Icon(Cmd("Slideshow", vm.SlideshowCommand, "Ctrl+Shift+F"), "E786");
                yield return Item(AppWindow.Presenter.Kind == Microsoft.UI.Windowing.AppWindowPresenterKind.FullScreen ? "Exit Full Screen" : "Enter Full Screen", ToggleFullScreen, "F11");
                break;
            case "Go":
                yield return Cmd("Previous Page", vm.PreviousPageCommand);
                yield return Cmd("Next Page", vm.NextPageCommand);
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Back", vm.BackCommand);
                yield return Cmd("Forward", vm.ForwardCommand);
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Go to Page…", vm.GoToPageCommand, "Ctrl+Alt+G");
                break;
            case "Tools":
                yield return Cmd("Show Inspector", vm.ToggleInspectorCommand, "Ctrl+I");
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Adjust Size…", vm.AdjustSizeCommand);
                yield return Cmd("Adjust Color…", vm.AdjustColorCommand, "Ctrl+Alt+C");
                yield return Cmd("Crop", vm.CropCommand, "Ctrl+K");
                yield return Cmd("Rotate Left", vm.RotateLeftCommand, "Ctrl+L");
                yield return Cmd("Rotate Right", vm.RotateRightCommand, "Ctrl+R");
                yield return Cmd("Flip Horizontal", vm.FlipHorizontalCommand);
                yield return Cmd("Flip Vertical", vm.FlipVerticalCommand);
                yield return new MenuFlyoutSeparator();
                yield return RemoveBackgroundMenuItem();
                yield return SummarizeMenuItem();
                yield return Cmd("Liquid Glass Intensity…", vm.SettingsCommand);
                yield return new MenuFlyoutSeparator();
                yield return Icon(Toggle("Show Markup Toolbar", vm.IsMarkupToolbarOpen, () => vm.IsMarkupToolbarOpen = !vm.IsMarkupToolbarOpen, "Ctrl+Shift+A", vm.HasDocument), "E70F");
                yield return Toggle("Form Filling", vm.IsFormFillingOpen, () => vm.IsFormFillingOpen = !vm.IsFormFillingOpen, enabled: vm.IsPdf);
                yield return Cmd("Add Bookmark", vm.AddBookmarkCommand, "Ctrl+D");
                yield return new MenuFlyoutSeparator();
                yield return Cmd("Settings…", vm.SettingsCommand, "Ctrl+,");
                break;
            case "Window":
                yield return Item("Minimize", () => (AppWindow.Presenter as Microsoft.UI.Windowing.OverlappedPresenter)?.Minimize());
                yield return Item("Zoom", () =>
                {
                    if (AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
                    {
                        if (presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized)
                        {
                            presenter.Restore();
                        }
                        else
                        {
                            presenter.Maximize();
                        }
                    }
                });
                if (vm.Session.Tabs.Count > 0)
                {
                    yield return new MenuFlyoutSeparator();
                    foreach (var group in vm.Session.Tabs)
                    {
                        var id = group.GroupId;
                        yield return Radio(TabTitle(group), "tabs", vm.Session.ActiveGroupId == id, () => vm.ActivateGroup(id));
                    }
                }

                break;
            case "Help":
                yield return Item("Keyboard Shortcuts", () => _ = ((IShellHost)this).ShowMessageAsync("Keyboard Shortcuts", ShortcutHelp));
                yield return Item("About Preview Clone", () => _ = RootGrid.XamlRoot is { } root ? Views.Sheets.ShowAboutAsync(root) : Task.CompletedTask);
                break;
        }
    }

    private const string ShortcutHelp =
        "Ctrl+O Open · Ctrl+N New from Clipboard · Ctrl+S Save · Ctrl+Shift+S Save As\n" +
        "Ctrl+Z Undo · Ctrl+Y / Ctrl+Shift+Z Redo · Del Delete\n" +
        "Ctrl+Plus / Ctrl+Minus Zoom · Ctrl+0 Actual Size · Ctrl+9 Zoom to Fit\n" +
        "Ctrl+L / Ctrl+R Rotate · Ctrl+K Crop · Ctrl+I Inspector · Ctrl+F Search · Ctrl+Alt+C Adjust Color\n" +
        "Ctrl+Alt+G Go to Page · F5 Slideshow · F11 Full Screen · Ctrl+Shift+A Markup\n" +
        "Ctrl+Alt+1…8 Sidebar modes · Ctrl+1…3 PDF layout · Alt shows the menu bar\n" +
        "3D: Arrows Orbit · Shift+Arrows Pan · Page Up / Page Down Zoom · Ctrl+0 Zoom to Fit · Ctrl+3 Zoom to Selection\n" +
        "3D: W / E / R / Q Move, Rotate, Scale, None · Space Play · Esc Cancel";

    /// <summary>Adds a leading Segoe Fluent Icons glyph to a menu item (the View menu of the reference has them).</summary>
    /// <param name="item">The item.</param>
    /// <param name="codePoint">The glyph code point in hex, e.g. <c>E8A0</c>.</param>
    /// <returns>The item.</returns>
    private static T Icon<T>(T item, string codePoint)
        where T : MenuFlyoutItem
    {
        item.Icon = new FontIcon { Glyph = char.ConvertFromUtf32(Convert.ToInt32(codePoint, 16)), FontSize = 14 };
        return item;
    }

    private static MenuFlyoutItem Item(string text, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = enabled };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }

        item.Click += (_, _) => action();
        return item;
    }

    private static MenuFlyoutItem Cmd(string text, System.Windows.Input.ICommand command, string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = command.CanExecute(null) };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }

        item.Click += (_, _) => Run(command);
        return item;
    }

    private static ToggleMenuFlyoutItem Toggle(string text, bool isChecked, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = new ToggleMenuFlyoutItem { Text = text, IsChecked = isChecked, IsEnabled = enabled };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }

        item.Click += (_, _) => action();
        return item;
    }

    private static RadioMenuFlyoutItem Radio(string text, string group, bool isChecked, Action action, string? shortcut = null, bool enabled = true)
    {
        var item = new RadioMenuFlyoutItem { Text = text, GroupName = group, IsChecked = isChecked, IsEnabled = enabled };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }

        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>A Milestone 3–4 entry point: present, disabled, tooltip naming the milestone.</summary>
    private static MenuFlyoutItem Disabled(string text, string milestone)
    {
        var item = new MenuFlyoutItem { Text = text, IsEnabled = false };
        ToolTipService.SetToolTip(item, milestone);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetHelpText(item, milestone);
        return item;
    }

    private void ShowAllTabs()
    {
        var flyout = new MenuFlyout();
        foreach (var group in ViewModel.Session.Tabs)
        {
            var id = group.GroupId;
            flyout.Items.Add(Radio(TabTitle(group), "alltabs", ViewModel.Session.ActiveGroupId == id, () => ViewModel.ActivateGroup(id)));
        }

        flyout.ShowAt(ViewModel.IsTabBarVisible ? TabStrip : TitleProxyButton);
    }

    private void ShowCustomizeToolbar()
    {
        var panel = new StackPanel { Spacing = 4, Padding = new Thickness(4) };
        panel.Children.Add(new TextBlock { Text = "Customize Toolbar", FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var (item, label) in new[]
                 {
                     (OptionalToolbarItem.ActualSize, "Actual Size"), (OptionalToolbarItem.ZoomToFit, "Zoom to Fit"),
                     (OptionalToolbarItem.BackForward, "Back/Forward"), (OptionalToolbarItem.PageNumber, "Page Number"),
                     (OptionalToolbarItem.Slideshow, "Slideshow"), (OptionalToolbarItem.Magnify, "Magnify"),
                     (OptionalToolbarItem.SelectionMode, "Selection Mode"), (OptionalToolbarItem.Print, "Print"),
                 })
        {
            var box = new CheckBox { Content = label, IsChecked = ViewModel.ToolbarItems.Contains(item) };
            var captured = item;
            box.Click += (_, _) => ViewModel.SetToolbarItem(captured, box.IsChecked == true);
            panel.Children.Add(box);
        }

        var flyout = new Flyout { Content = panel, Placement = FlyoutPlacementMode.Bottom };
        flyout.ShowAt(ToolbarPanel);
    }

    private void OnHighlightMenuClick(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        foreach (var (color, label) in new[]
                 {
                     (ColorRgba.HighlightYellow, "Yellow"), (ColorRgba.HighlightGreen, "Green"), (ColorRgba.HighlightBlue, "Blue"),
                     (ColorRgba.HighlightPink, "Pink"), (ColorRgba.HighlightPurple, "Purple"),
                 })
        {
            var c = color;
            var item = new RadioMenuFlyoutItem
            {
                Text = label,
                GroupName = "hlcolor",
                IsChecked = ViewModel.HighlightStyle == TextMarkupStyle.Highlight && ViewModel.HighlightColor == c,
                Icon = new FontIcon { Glyph = "", FontFamily = IconFont, Foreground = new SolidColorBrush(c.ToColor()) },
            };
            item.Click += (_, _) => SetHighlight(c, TextMarkupStyle.Highlight);
            flyout.Items.Add(item);
        }

        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(Radio("Underline", "hlcolor", ViewModel.HighlightStyle == TextMarkupStyle.Underline, () => SetHighlight(ColorRgba.MarkupRed, TextMarkupStyle.Underline)));
        flyout.Items.Add(Radio("Strikethrough", "hlcolor", ViewModel.HighlightStyle == TextMarkupStyle.Strikethrough, () => SetHighlight(ColorRgba.MarkupRed, TextMarkupStyle.Strikethrough)));
        flyout.ShowAt((FrameworkElement)sender);

        void SetHighlight(ColorRgba color, TextMarkupStyle style)
        {
            ViewModel.SetHighlight(color, style);
            HighlightSwatch.Background = new SolidColorBrush(color.ToColor());
            Run(ViewModel.HighlightCommand);
        }
    }

    private void OnSearchOptionsClick(object sender, RoutedEventArgs e)
    {
        var flyout = new MenuFlyout { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft };
        flyout.Items.Add(Toggle("Match Case", ViewModel.SearchMatchCase, () =>
        {
            ViewModel.SearchMatchCase = !ViewModel.SearchMatchCase;
            ViewModel.RestartSearch();
        }));
        flyout.Items.Add(Toggle("Whole Words", ViewModel.SearchWholeWord, () =>
        {
            ViewModel.SearchWholeWord = !ViewModel.SearchWholeWord;
            ViewModel.RestartSearch();
        }));
        if (!string.IsNullOrEmpty(ViewModel.SearchStatus))
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(new MenuFlyoutItem { Text = ViewModel.SearchStatus, IsEnabled = false });
        }

        flyout.ShowAt((FrameworkElement)sender);
    }

    /// <summary>Document Title proxy popover: rename on disk, tags, move, lock.</summary>
    private void OnTitleProxyClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.ActiveDocument is not { } doc)
        {
            return;
        }

        var panel = new StackPanel { Spacing = 10, Width = 300 };
        var name = new TextBox { Header = "Name", Text = System.IO.Path.GetFileNameWithoutExtension(doc.DisplayName), IsEnabled = doc.FilePath is not null };
        var tags = new TextBox { Header = "Tags", PlaceholderText = "Add tags separated by commas" };
        var where = new TextBlock { Text = doc.FilePath is { } p ? System.IO.Path.GetDirectoryName(p) ?? string.Empty : "Not saved", TextWrapping = TextWrapping.Wrap, FontSize = 12, Foreground = ThemeResources.Brush(panel, "SecondaryTextBrush") };
        var move = new Button { Content = "Move…", IsEnabled = doc.FilePath is not null };
        var locked = new ToggleSwitch { Header = "Locked", IsOn = doc.IsReadOnly || (doc.FilePath is { } f && File.Exists(f) && new FileInfo(f).IsReadOnly) };
        var status = new TextBlock { FontSize = 12, TextWrapping = TextWrapping.Wrap, Foreground = ThemeResources.Brush(panel, "SystemFillColorCriticalBrush") };
        panel.Children.Add(name);
        panel.Children.Add(tags);
        var whereRow = new StackPanel { Spacing = 4 };
        whereRow.Children.Add(new TextBlock { Text = "Where", FontSize = 12 });
        whereRow.Children.Add(where);
        whereRow.Children.Add(move);
        panel.Children.Add(whereRow);
        panel.Children.Add(locked);
        panel.Children.Add(status);

        var keywords = _services.GetService<IWindowsSearchKeywordService>();
        if (keywords is not null && doc.FilePath is { } kp && keywords.IsSupported(kp))
        {
            _ = LoadTagsAsync(kp);
        }
        else
        {
            tags.IsEnabled = false;
            tags.PlaceholderText = "Tags aren’t supported for this file";
        }

        async Task LoadTagsAsync(string path)
        {
            try
            {
                tags.Text = string.Join(", ", await keywords!.GetKeywordsAsync(path, CancellationToken.None));
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Reading tags failed.");
            }
        }

        async void Rename()
        {
            var text = name.Text.Trim();
            if (text.Length == 0)
            {
                return;
            }

            try
            {
                await ViewModel.MoveFileAsync(doc, path => System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path) ?? string.Empty, text + System.IO.Path.GetExtension(path)));
                status.Text = string.Empty;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Text = ex.Message;
            }
        }

        name.KeyDown += (_, args) =>
        {
            if (args.Key == VirtualKey.Enter)
            {
                Rename();
            }
        };
        name.LostFocus += (_, _) => Rename();
        tags.LostFocus += async (_, _) =>
        {
            if (keywords is null || !tags.IsEnabled)
            {
                return;
            }

            try
            {
                // Tags are written into the file: a save that still runs would replace it without them.
                var list = tags.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                await ViewModel.RunOnFileAsync(
                    doc,
                    async () =>
                    {
                        if (doc.FilePath is { } path)
                        {
                            await keywords.SetKeywordsAsync(path, list, CancellationToken.None);
                        }

                        return true;
                    },
                    whenClosed: false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Text = ex.Message;
            }
        };
        move.Click += async (_, _) =>
        {
            if (doc.FilePath is null || await ((IShellHost)this).PickFolderAsync() is not { } folder)
            {
                return;
            }

            try
            {
                if (await ViewModel.MoveFileAsync(doc, path => System.IO.Path.Combine(folder, System.IO.Path.GetFileName(path))))
                {
                    where.Text = folder;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Text = ex.Message;
            }
        };
        locked.Toggled += (_, _) =>
        {
            try
            {
                if (doc.FilePath is { } path && File.Exists(path))
                {
                    var info = new FileInfo(path) { IsReadOnly = locked.IsOn };
                    info.Refresh();
                }

                // Unlocking returns to the default save behaviour (explicit Save or Auto-Save, M3-DESIGN §8).
                doc.PersistenceMode = locked.IsOn ? PersistenceMode.ReadOnly : ViewModel.Versioning?.EditableMode ?? PersistenceMode.ExplicitSave;
                ViewModel.NotifyCommands();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                status.Text = ex.Message;
            }
        };

        new Flyout { Content = panel, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft }.ShowAt(TitleProxyButton);
    }

    private static string TabTitle(DocumentGroup group)
        => group.ActiveItem is { } doc ? (group.Items.Count > 1 ? $"{doc.DisplayName} (+{group.Items.Count - 1})" : doc.DisplayName) : "Untitled";

    private void RebuildTabs()
    {
        _syncingTabs = true;
        try
        {
            TabStrip.TabItems.Clear();
            foreach (var group in ViewModel.Session.Tabs)
            {
                TabStrip.TabItems.Add(new TabViewItem
                {
                    Header = TabTitle(group),
                    Tag = group.GroupId,
                    IconSource = new FontIconSource { Glyph = group.ActiveItem?.Kind == DocumentKind.Pdf ? "" : "", FontFamily = IconFont },
                });
            }

            var active = ViewModel.Session.ActiveGroupId;
            TabStrip.SelectedItem = TabStrip.TabItems.OfType<TabViewItem>().FirstOrDefault(t => t.Tag is Guid id && id == active);
        }
        finally
        {
            _syncingTabs = false;
        }

        UpdateCanvasInsets();
    }

    private void UpdateTabHeaders()
    {
        foreach (var tab in TabStrip.TabItems.OfType<TabViewItem>())
        {
            if (tab.Tag is Guid id && ViewModel.Session.FindGroup(id) is { } group)
            {
                tab.Header = TabTitle(group);
            }
        }

        _syncingTabs = true;
        var active = ViewModel.Session.ActiveGroupId;
        TabStrip.SelectedItem = TabStrip.TabItems.OfType<TabViewItem>().FirstOrDefault(t => t.Tag is Guid g && g == active);
        _syncingTabs = false;
    }

    private void OnTabSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_syncingTabs && TabStrip.SelectedItem is TabViewItem { Tag: Guid id })
        {
            ViewModel.ActivateGroup(id);
        }
    }

    private void OnTabCloseRequested(TabView sender, TabViewTabCloseRequestedEventArgs args)
    {
        if (args.Tab.Tag is Guid id)
        {
            RunGuarded(() => ViewModel.CloseGroupAsync(id), "Closing the tab");
        }
    }

    private void OnAddTabClick(TabView sender, object args) => Run(ViewModel.OpenCommand);

    private void OnTabDragCompleted(TabView sender, TabViewTabDragCompletedEventArgs args)
    {
        var order = TabStrip.TabItems.OfType<TabViewItem>().Select(t => t.Tag).OfType<Guid>().ToList();
        var tabs = ViewModel.Session.Tabs;
        for (var target = 0; target < order.Count; target++)
        {
            var from = tabs.ToList().FindIndex(g => g.GroupId == order[target]);
            if (from >= 0 && from != target)
            {
                tabs.Move(from, target);
            }
        }
    }

    /// <summary>VISUAL-SPEC §7 Markup toolbar, shared with Quick Look (Overlay/MarkupToolbar.cs).</summary>
    private void BuildMarkupToolbar()
    {
        _signatures = new Signatures.SignatureMenu(_services, ViewModel, this, () => _canvas);
        MarkupToolsCapsule.Children.Add(new MarkupToolbar(ViewModel, _signatures).Panel);
        ViewModel.Markup.ToolStateChanged += (_, state) =>
        {
            OptMagnify.IsChecked = state.Tool == MarkupTool.Magnify;
            OptSelectionMode.IsChecked = state.Tool == MarkupTool.RectangularSelection;
            _overlayPresenter?.SetToolState(state);
        };
    }
}
