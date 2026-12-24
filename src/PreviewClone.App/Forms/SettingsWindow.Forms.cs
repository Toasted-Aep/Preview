using CommunityToolkit.WinUI.Controls;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using PreviewClone.App.Forms;
using PreviewClone.App.Helpers;
using PreviewClone.App.Signatures;
using PreviewClone.Core.Abstractions.Forms;
using PreviewClone.Core.Abstractions.Signatures;

namespace PreviewClone.App.Views;

/// <summary>
/// Settings › General cards of Forms &amp; Signatures (M3-DESIGN §6–§7): "Personal information" (AutoFill profile, DPAPI on this
/// PC, never synced) and "Signature Vault sync folder" (optional encrypted mirror protected by a vault passphrase).
/// </summary>
internal sealed partial class SettingsWindow
{
    private SettingsExpander? _personalExpander;

    /// <summary>Shows Settings › General scrolled to the Personal information card (expanded).</summary>
    internal void ShowPersonalInfo()
    {
        if (_panes.Items.Count > 0 && !ReferenceEquals(_panes.SelectedItem, _panes.Items[0]))
        {
            _panes.SelectedItem = _panes.Items[0];
        }

        if (_personalExpander is not { } expander)
        {
            return;
        }

        expander.IsExpanded = true;

        void Bring(object? sender, object e)
        {
            expander.LayoutUpdated -= Bring;
            expander.StartBringIntoView(new BringIntoViewOptions { VerticalAlignmentRatio = 0, AnimationDesired = false });
        }

        expander.LayoutUpdated += Bring;
        expander.InvalidateArrange();
    }

    private void AddFormsAndSignatureCards()
    {
        var services = App.Current.Services;
        if (services.GetService<IPersonalInfoStore>() is { } profiles)
        {
            _content.Children.Add(BuildPersonalInfoCard(profiles));
        }

        if (services.GetService<ISignatureVault>() is { } vault)
        {
            _content.Children.Add(BuildSignatureSyncCard(vault));
        }
    }

    // ---------------------------------------------------------------- personal information

    private SettingsExpander BuildPersonalInfoCard(IPersonalInfoStore store)
    {
        var expander = _personalExpander = new SettingsExpander
        {
            Header = "Personal information",
            Description = "Used by AutoFill in Form Filling. Kept only on this PC, encrypted for your Windows account, and never synced.",
            HeaderIcon = new FontIcon { Glyph = "" },
        };

        var grid = new Grid { ColumnSpacing = 12, RowSpacing = 8, Padding = new Thickness(0, 4, 0, 4), Width = 520, HorizontalAlignment = HorizontalAlignment.Left };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var boxes = new Dictionary<string, TextBox>(StringComparer.Ordinal);
        var cells = 0;

        void AddBox(string key, string header, bool wide = false)
        {
            var box = new TextBox { Header = header, IsSpellCheckEnabled = false };
            boxes[key] = box;
            if (wide && cells % 2 == 1)
            {
                cells++;
            }

            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            Grid.SetRow(box, cells / 2);
            Grid.SetColumn(box, cells % 2);
            if (wide)
            {
                Grid.SetColumnSpan(box, 2);
                cells++;
            }

            cells++;
            grid.Children.Add(box);
        }

        AddBox(PersonalInfoKeys.GivenName, "First name");
        AddBox(PersonalInfoKeys.FamilyName, "Last name");
        AddBox(PersonalInfoKeys.MiddleName, "Middle name");
        AddBox(PersonalInfoKeys.Company, "Company");
        AddBox(PersonalInfoKeys.Email, "E-mail");
        AddBox(PersonalInfoKeys.Phone, "Phone");
        AddBox(PersonalInfoKeys.AddressLine1, "Address line 1", wide: true);
        AddBox(PersonalInfoKeys.AddressLine2, "Address line 2", wide: true);
        AddBox(PersonalInfoKeys.City, "City");
        AddBox(PersonalInfoKeys.Region, "State / region");
        AddBox(PersonalInfoKeys.PostalCode, "Postal code");
        AddBox(PersonalInfoKeys.Country, "Country");
        var birth = new CalendarDatePicker { Header = "Date of birth", HorizontalAlignment = HorizontalAlignment.Stretch, PlaceholderText = "Not set" };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(birth, cells / 2);
        Grid.SetColumn(birth, cells % 2);
        grid.Children.Add(birth);
        cells += 2;

        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, FontSize = 12, Opacity = 0.75 };
        var save = new Button { Content = "Save", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var delete = new Button { Content = "Delete All" };
        var confirmDelete = new Button { Content = "Delete", Style = (Style)Application.Current.Resources["AccentButtonStyle"], HorizontalAlignment = HorizontalAlignment.Right };
        var confirmPanel = new StackPanel { Spacing = 10, MaxWidth = 280 };
        confirmPanel.Children.Add(new TextBlock { Text = "Delete your personal information from this PC? AutoFill stops suggesting values.", TextWrapping = TextWrapping.Wrap });
        confirmPanel.Children.Add(confirmDelete);
        var confirmFlyout = new Flyout { Content = confirmPanel };
        delete.Flyout = confirmFlyout;
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttons.Children.Add(save);
        buttons.Children.Add(delete);
        buttons.Children.Add(status);
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(buttons, cells / 2);
        Grid.SetColumnSpan(buttons, 2);
        grid.Children.Add(buttons);

        PersonalInfoProfile loaded = PersonalInfoProfile.Empty;

        void Show(PersonalInfoProfile profile)
        {
            loaded = profile;
            foreach (var (key, box) in boxes)
            {
                box.Text = profile.GetRawValue(key) ?? string.Empty;
            }

            birth.Date = profile.DateOfBirth is { } date ? new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue)) : null;
        }

        string? Value(string key) => string.IsNullOrWhiteSpace(boxes[key].Text) ? null : boxes[key].Text.Trim();

        save.Click += async (_, _) =>
        {
            try
            {
                var profile = loaded with
                {
                    GivenName = Value(PersonalInfoKeys.GivenName),
                    MiddleName = Value(PersonalInfoKeys.MiddleName),
                    FamilyName = Value(PersonalInfoKeys.FamilyName),
                    Company = Value(PersonalInfoKeys.Company),
                    Email = Value(PersonalInfoKeys.Email),
                    Phone = Value(PersonalInfoKeys.Phone),
                    AddressLine1 = Value(PersonalInfoKeys.AddressLine1),
                    AddressLine2 = Value(PersonalInfoKeys.AddressLine2),
                    City = Value(PersonalInfoKeys.City),
                    Region = Value(PersonalInfoKeys.Region),
                    PostalCode = Value(PersonalInfoKeys.PostalCode),
                    Country = Value(PersonalInfoKeys.Country),
                    DateOfBirth = birth.Date is { } picked ? DateOnly.FromDateTime(picked.Date) : null,
                };
                await store.SaveAsync(profile);
                loaded = profile;
                status.Text = "Saved on this PC.";
                PersonalInfoEvents.RaiseChanged();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Saving the personal information failed.");
                status.Text = "Couldn’t save. Try again.";
            }
        };
        confirmDelete.Click += async (_, _) =>
        {
            confirmFlyout.Hide();
            try
            {
                await store.DeleteAsync();
                Show(PersonalInfoProfile.Empty);
                status.Text = "Deleted.";
                PersonalInfoEvents.RaiseChanged();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Deleting the personal information failed.");
                status.Text = "Couldn’t delete. Try again.";
            }
        };

        expander.Items.Add(new SettingsCard { ContentAlignment = ContentAlignment.Left, Content = grid });
        _ = LoadProfileIntoAsync(store, Show);
        return expander;
    }

    private async Task LoadProfileIntoAsync(IPersonalInfoStore store, Action<PersonalInfoProfile> show)
    {
        try
        {
            show(await store.LoadAsync());
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogWarning(ex, "Reading the personal information failed.");
        }
    }

    // ---------------------------------------------------------------- signature vault sync

    private SettingsExpander BuildSignatureSyncCard(ISignatureVault vault)
    {
        var expander = new SettingsExpander
        {
            Header = "Signature Vault sync folder",
            HeaderIcon = new FontIcon { Glyph = "" },
        };

        string? Folder() => vault.SyncFolder ?? _store.Current.SignatureSyncFolder;

        var folderText = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 360 };
        var choose = new Button { Content = "Choose Folder…" };
        var passphrase = new PasswordBox { Header = "Vault passphrase", Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        var repeat = new PasswordBox { Header = "Repeat passphrase", Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        var turnOn = new Button { Content = "Turn On Sync", Style = (Style)Application.Current.Resources["AccentButtonStyle"] };
        var syncNow = new Button { Content = "Sync Now" };
        var turnOff = new Button { Content = "Turn Off Sync" };
        var status = new TextBlock { FontSize = 12, Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
        string? pendingFolder = null;

        void Refresh()
        {
            var configured = vault.IsSyncConfigured;
            var folder = configured ? Folder() : pendingFolder;
            expander.Description = configured
                ? $"On — encrypted copy in {Folder()}"
                : "Off — signatures stay on this PC only. Choose a folder (for example in OneDrive) to use them on your other PCs.";
            folderText.Text = folder ?? "No folder chosen";
            passphrase.Visibility = repeat.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
            turnOn.Visibility = configured ? Visibility.Collapsed : Visibility.Visible;
            syncNow.Visibility = turnOff.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
            turnOn.IsEnabled = pendingFolder is not null && passphrase.Password.Length >= 8 && passphrase.Password == repeat.Password;
            choose.IsEnabled = !configured;
        }

        passphrase.PasswordChanged += (_, _) => Refresh();
        repeat.PasswordChanged += (_, _) => Refresh();
        choose.Click += async (_, _) =>
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
            picker.FileTypeFilter.Add("*");
            try
            {
                if (await picker.PickSingleFolderAsync() is { } folder)
                {
                    pendingFolder = folder.Path;
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "The folder picker failed.");
            }

            Refresh();
        };
        turnOn.Click += async (_, _) =>
        {
            if (pendingFolder is null)
            {
                return;
            }

            turnOn.IsEnabled = false;
            status.Text = "Turning on sync…";
            try
            {
                await vault.ConfigureSyncAsync(pendingFolder, passphrase.Password);
                Update(p => p with { SignatureSyncFolder = pendingFolder });
                passphrase.Password = repeat.Password = string.Empty;
                status.Text = Describe(await vault.SyncAsync());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Turning on signature sync failed.");
                status.Text = ex is System.Security.Cryptography.CryptographicException or UnauthorizedAccessException
                    ? "That passphrase doesn’t open the vault file already in this folder."
                    : "Sync couldn’t be turned on. Check that the folder is available.";
            }

            Refresh();
        };
        syncNow.Click += async (_, _) =>
        {
            syncNow.IsEnabled = false;
            status.Text = "Syncing…";
            try
            {
                status.Text = Describe(await vault.SyncAsync());
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Signature sync failed.");
                status.Text = "Sync failed. Check that the folder is available.";
            }

            syncNow.IsEnabled = true;
        };
        turnOff.Click += async (_, _) =>
        {
            try
            {
                await vault.ConfigureSyncAsync(null, null);
                Update(p => p with { SignatureSyncFolder = null });
                pendingFolder = null;
                status.Text = "Sync is off. The encrypted file stays in the folder; your signatures stay on this PC.";
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogWarning(ex, "Turning off signature sync failed.");
            }

            Refresh();
        };

        var folderRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        folderRow.Children.Add(choose);
        folderRow.Children.Add(folderText);
        var buttonRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        buttonRow.Children.Add(turnOn);
        buttonRow.Children.Add(syncNow);
        buttonRow.Children.Add(turnOff);
        var panel = new StackPanel { Spacing = 10, MaxWidth = 560, HorizontalAlignment = HorizontalAlignment.Left };
        panel.Children.Add(folderRow);
        panel.Children.Add(passphrase);
        panel.Children.Add(repeat);
        panel.Children.Add(buttonRow);
        panel.Children.Add(status);
        panel.Children.Add(new TextBlock
        {
            Text = "The folder gets one file, PreviewClone.signatures.vault, encrypted with AES-256-GCM using a key derived from your passphrase "
                + "(at least 8 characters). The passphrase itself is never stored; use the same one on your other PCs. "
                + SignatureVisuals.VisualSignatureNote,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Opacity = 0.75,
        });
        expander.Items.Add(new SettingsCard { ContentAlignment = ContentAlignment.Left, Content = panel });
        Refresh();
        return expander;
    }

    private static string Describe(SignatureSyncReport report)
        => report.Error is { } error
            ? error
            : $"Synced: {report.Added} added, {report.Updated} updated, {report.Deleted} deleted" + (report.Conflicts > 0 ? $", {report.Conflicts} kept as copies." : ".");
}
