using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Clipboard = System.Windows.Clipboard;
using ComboBox = System.Windows.Controls.ComboBox;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Hosts the leaves promoted out of More: Favorites, History, Backup & restore, error log, About,
/// Downloads and profile switching. All of them stay inside the single main window.
/// </summary>
public partial class MoreLeafView : UserControl
{
    private sealed class LeafRow
    {
        public LeafRow(
            string kind,
            string key,
            string title,
            string subtitle,
            long sortAt,
            VodTitle? item = null,
            Channel? channel = null)
        {
            Kind = kind;
            Key = key;
            Title = title;
            Subtitle = subtitle;
            SortAt = sortAt;
            Item = item;
            Channel = channel;
        }

        public string Kind { get; }
        public string Key { get; }
        public string Title { get; }
        public string Subtitle { get; }
        public long SortAt { get; }
        public VodTitle? Item { get; }
        public Channel? Channel { get; }
    }

    private sealed class LogRow
    {
        public LogRow(string time, string level, string message, string detail)
        {
            Time = time;
            Level = level;
            Message = message;
            Detail = detail;
        }

        public string Time { get; }
        public string Level { get; }
        public string Message { get; }
        public string Detail { get; }
    }

    private sealed record ProfileRow(long Id, string Name, bool IsKids, string? PinHash);

    private readonly AppServices _services;
    private MoreLeafKind _kind;
    private string _favoriteFilter = "all";
    private string _historyFilter = "all";
    private bool _languageReady;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler? BackRequested;
    public event EventHandler<VodTitle>? TitleRequested;
    public event EventHandler<Channel>? ChannelRequested;
    public event EventHandler? BackupImportRequested;

    public MoreLeafView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        DownloadsHost.Content = new DownloadsView(services);
        LanguageCombo.ItemsSource = AppLanguages.Languages.Select(language => language.Endonym).ToArray();
        LanguageCombo.SelectedItem = AppLanguages.DisplayName(services.Language.Culture);
        _languageReady = true;
        T.LanguageChanged += OnLanguageChanged;
        Unloaded += OnUnloaded;
    }

    /// <summary>Selects one leaf and refreshes only the data it needs.</summary>
    public void Show(MoreLeafKind kind)
    {
        _kind = kind;
        var (title, hint) = kind switch
        {
            MoreLeafKind.Favorites => ("More.Favorites", "Leaf.FavoritesHint"),
            MoreLeafKind.History => ("More.History", "Leaf.HistoryHint"),
            MoreLeafKind.Backup => ("More.Backup", "Leaf.BackupHint"),
            MoreLeafKind.ErrorLog => ("More.ErrorLog", "Leaf.ErrorHint"),
            MoreLeafKind.About => ("More.About", "Leaf.AboutHint"),
            MoreLeafKind.Downloads => ("Nav.Downloads", "Leaf.DownloadsHint"),
            _ => ("Leaf.Switch", "Leaf.ProfilesHint")
        };
        PageTitle.Text = T.Get(title);
        PageHint.Text = T.Get(hint);
        StatusText.Text = string.Empty;

        FavoritesPage.Visibility = kind == MoreLeafKind.Favorites ? Visibility.Visible : Visibility.Collapsed;
        HistoryPage.Visibility = kind == MoreLeafKind.History ? Visibility.Visible : Visibility.Collapsed;
        BackupPage.Visibility = kind == MoreLeafKind.Backup ? Visibility.Visible : Visibility.Collapsed;
        ErrorLogPage.Visibility = kind == MoreLeafKind.ErrorLog ? Visibility.Visible : Visibility.Collapsed;
        AboutPage.Visibility = kind == MoreLeafKind.About ? Visibility.Visible : Visibility.Collapsed;
        DownloadsPage.Visibility = kind == MoreLeafKind.Downloads ? Visibility.Visible : Visibility.Collapsed;
        ProfilesPage.Visibility = kind == MoreLeafKind.Profiles ? Visibility.Visible : Visibility.Collapsed;

        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        try
        {
            switch (_kind)
            {
                case MoreLeafKind.Favorites:
                    await RefreshFavoritesAsync().ConfigureAwait(true);
                    break;
                case MoreLeafKind.History:
                    await RefreshHistoryAsync().ConfigureAwait(true);
                    break;
                case MoreLeafKind.Backup:
                    RefreshBackup();
                    break;
                case MoreLeafKind.ErrorLog:
                    RefreshLog();
                    break;
                case MoreLeafKind.About:
                    RefreshAbout();
                    break;
                case MoreLeafKind.Profiles:
                    await RefreshProfilesAsync().ConfigureAwait(true);
                    break;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private async Task RefreshFavoritesAsync(CancellationToken ct = default)
    {
        var profileId = _services.CurrentProfile?.Id ?? 1;
        var channelFavorites = await _services.ChannelFavorites
            .ListAsync(profileId, ct)
            .ConfigureAwait(true);
        var channels = await LoadChannelsAsync(ct).ConfigureAwait(true);
        var rows = new List<LeafRow>();

        foreach (var channel in channelFavorites)
        {
            channels.TryGetValue(channel.Key, out var liveChannel);
            rows.Add(new LeafRow(
                "live",
                channel.Key,
                channel.Name,
                T.Get("Leaf.LiveChannel"),
                0,
                channel: liveChannel));
        }

        foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
        {
            var keys = await _services.VodLibraryStore
                .ListFavoritesAsync(profileId, kind, ct)
                .ConfigureAwait(true);
            foreach (var key in keys)
            {
                var title = await _services.VodLibrary.GetAsync(VodKey.Parse(key), ct).ConfigureAwait(true);
                rows.Add(new LeafRow(
                    kind == VodKind.Movie ? "movie" : "series",
                    key,
                    title?.Name ?? key,
                    title is null ? string.Empty : $"{title.CategoryName} · {title.Year?.ToString(CultureInfo.InvariantCulture) ?? string.Empty}",
                    0,
                    title));
            }
        }

        FavoriteList.ItemsSource = rows
            .Where(row => _favoriteFilter == "all" || row.Kind == _favoriteFilter)
            .OrderBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        SetFilter(FavoriteAll, FavoriteLive, FavoriteMovies, FavoriteSeries, _favoriteFilter);
    }

    private async Task RefreshHistoryAsync(CancellationToken ct = default)
    {
        var profileId = _services.CurrentProfile?.Id ?? 1;
        var rows = new List<LeafRow>();
        var progress = await _services.VodLibraryStore.ListProgressAsync(profileId, ct).ConfigureAwait(true);
        var channels = await LoadChannelsAsync(ct).ConfigureAwait(true);

        foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
        {
            var keys = await _services.VodLibraryStore
                .ListHistoryAsync(profileId, kind, 200, ct)
                .ConfigureAwait(true);
            foreach (var key in keys)
            {
                var title = await _services.VodLibrary.GetAsync(VodKey.Parse(key), ct).ConfigureAwait(true);
                progress.TryGetValue(key, out var item);
                var subtitle = item is { UpdatedAtMs: > 0 }
                    ? T.Get(
                        "Leaf.Watched",
                        DateTimeOffset.FromUnixTimeMilliseconds(item.UpdatedAtMs).ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                        item.DurationMs > 0 && item.PositionMs > 0
                            ? T.Get("Leaf.ResumeAt", TimeSpan.FromMilliseconds(item.PositionMs).ToString(@"mm\:ss"))
                            : string.Empty)
                    : string.Empty;
                rows.Add(new LeafRow(
                    kind == VodKind.Movie ? "movie" : "series",
                    key,
                    title?.Name ?? key,
                    subtitle,
                    item?.UpdatedAtMs ?? 0,
                    title));
            }
        }

        foreach (var item in await _services.WatchHistory.ListAsync(200, ct).ConfigureAwait(true))
        {
            channels.TryGetValue(item.Key, out var liveChannel);
            rows.Add(new LeafRow(
                "live",
                item.Key,
                item.Name,
                T.Get(
                    "Leaf.Watched",
                    item.WatchedAtUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
                    item.Category ?? string.Empty),
                item.WatchedAtUtc.ToUnixTimeMilliseconds(),
                channel: liveChannel));
        }

        HistoryList.ItemsSource = rows
            .Where(row => _historyFilter == "all" || row.Kind == _historyFilter)
            .OrderByDescending(row => row.SortAt)
            .ThenBy(row => row.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        SetFilter(HistoryAll, HistoryLive, HistoryMovies, HistorySeries, _historyFilter);
    }

    private async Task<IReadOnlyDictionary<string, Channel>> LoadChannelsAsync(CancellationToken ct)
    {
        var channels = new Dictionary<string, Channel>(StringComparer.Ordinal);
        await foreach (var channel in _services.Channels
                           .StreamAsync(new ChannelFilter(null, null, null, int.MaxValue), ct)
                           .ConfigureAwait(false))
        {
            var key = string.Concat(
                channel.Id.SourceId.ToString(CultureInfo.InvariantCulture),
                ":",
                channel.Id.NativeId);
            channels[key] = channel;
        }

        return channels;
    }

    private void RefreshBackup()
    {
        var stamp = _services.GeneralSettings.Get("backup.last_at_ms");
        BackupLastText.Text = long.TryParse(stamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value > 0
            ? DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : T.Get("Leaf.Never");
        BackupSectionsText.Text = string.IsNullOrWhiteSpace(_services.GeneralSettings.Get("backup.last_sections"))
            ? string.Empty
            : T.Get("Leaf.Included", _services.GeneralSettings.Get("backup.last_sections"));
    }

    private void RefreshLog()
    {
        var rows = new List<LogRow>();
        if (File.Exists(AppLogger.LogPath))
        {
            using var stream = new FileStream(
                AppLogger.LogPath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                var parts = line.Split(" | ", 4, StringSplitOptions.None);
                rows.Add(parts.Length switch
                {
                    4 => new LogRow(parts[0], parts[1], parts[2], parts[3]),
                    3 => new LogRow(parts[0], "INFO", parts[1], parts[2]),
                    2 => new LogRow(parts[0], "INFO", parts[1], string.Empty),
                    _ => new LogRow(string.Empty, "INFO", line, string.Empty)
                });
            }

            rows.Reverse();
        }

        LogList.ItemsSource = rows;
        StatusText.Text = T.Get("Leaf.LogCount", rows.Count);
    }

    private void RefreshAbout()
    {
        AboutVersion.Text = T.Get("Leaf.Version", _services.CurrentVersion);
        AboutUpdates.Text = UpdateDistribution.UpdatesEnabled
            ? T.Get("Leaf.UpdatesOn")
            : T.Get("Leaf.UpdatesOff", UpdateDistribution.ReleasesPageUrl);
        AboutLicense.Text = T.Get("Leaf.License");
        AboutLinks.Text = T.Get("Leaf.Links");
        if (_languageReady)
        {
            LanguageCombo.SelectedItem = AppLanguages.DisplayName(_services.Language.Culture);
        }
    }

    private async Task RefreshProfilesAsync(CancellationToken ct = default)
    {
        var current = await _services.Profiles.CurrentAsync(ct).ConfigureAwait(true);
        var profiles = await _services.Profiles.ListAsync(ct).ConfigureAwait(true);
        ProfileList.ItemsSource = profiles
            .Select(profile => new ProfileRow(
                profile.Id,
                profile.Id == current?.Id ? T.Get("Leaf.CurrentProfile", profile.Name) : profile.Name,
                profile.IsKids,
                profile.PinHash))
            .ToArray();
    }

    private static void SetFilter(params object[] args)
    {
        var buttons = args.Take(args.Length - 1).OfType<Button>().ToArray();
        var active = args[^1] as string ?? "all";
        foreach (var button in buttons)
        {
            var isActive = string.Equals(button.Tag as string, active, StringComparison.Ordinal);
            button.Opacity = isActive ? 1 : 0.5;
            button.FontWeight = isActive ? FontWeights.ExtraBold : FontWeights.Normal;
        }
    }

    private void OnBack(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnFavoriteFilter(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _favoriteFilter = tag;
            _ = RefreshFavoritesAsync();
        }
    }

    private void OnHistoryFilter(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag })
        {
            _historyFilter = tag;
            _ = RefreshHistoryAsync();
        }
    }

    private void OnFavoritePlay(object sender, RoutedEventArgs e)
    {
        if (GetRow(sender) is not { } row)
        {
            return;
        }

        if (row.Channel is { } channel)
        {
            ChannelRequested?.Invoke(this, channel);
        }
        else if (row.Item is { } item)
        {
            TitleRequested?.Invoke(this, item);
        }
    }

    private void OnHistoryPlay(object sender, RoutedEventArgs e) => OnFavoritePlay(sender, e);

    private async void OnFavoriteRemove(object sender, RoutedEventArgs e)
    {
        if (GetRow(sender) is not { } row)
        {
            return;
        }

        if (row.Kind == "live")
        {
            await _services.ChannelFavorites
                .SetAsync(_services.CurrentProfile?.Id ?? 1, row.Key, row.Title, false)
                .ConfigureAwait(true);
        }
        else if (row.Item is { } item)
        {
            await _services.VodLibrary.SetFavoriteAsync(item, false).ConfigureAwait(true);
        }

        StatusText.Text = T.Get("Leaf.Removed", row.Title);
        await RefreshFavoritesAsync().ConfigureAwait(true);
    }

    private async void OnHistoryRemove(object sender, RoutedEventArgs e)
    {
        if (GetRow(sender) is not { } row)
        {
            return;
        }

        var profileId = _services.CurrentProfile?.Id ?? 1;
        if (row.Kind == "live")
        {
            await _services.WatchHistory.RemoveAsync(row.Key).ConfigureAwait(true);
        }
        else
        {
            await _services.VodLibraryStore.RemoveHistoryAsync(profileId, row.Key).ConfigureAwait(true);
            await _services.VodLibraryStore.ClearProgressAsync(profileId, row.Key).ConfigureAwait(true);
        }

        StatusText.Text = T.Get("Leaf.Removed", row.Title);
        await RefreshHistoryAsync().ConfigureAwait(true);
    }

    private async void OnHistoryClear(object sender, RoutedEventArgs e)
    {
        var answer = MessageBox.Show(
            Window.GetWindow(this)!,
            T.Get("Leaf.ClearConfirm"),
            T.Get("Leaf.Clear"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        var profileId = _services.CurrentProfile?.Id ?? 1;
        await _services.WatchHistory.ClearAsync().ConfigureAwait(true);
        await _services.VodLibraryStore.ClearHistoryAsync(profileId, VodKind.Movie).ConfigureAwait(true);
        await _services.VodLibraryStore.ClearHistoryAsync(profileId, VodKind.Series).ConfigureAwait(true);
        StatusText.Text = T.Get("Leaf.Cleared");
        await RefreshHistoryAsync().ConfigureAwait(true);
    }

    private static LeafRow? GetRow(object sender) =>
        (sender as FrameworkElement)?.DataContext as LeafRow;

    private void OnBackupImport(object sender, RoutedEventArgs e) => BackupImportRequested?.Invoke(this, EventArgs.Empty);

    private async void OnBackupExport(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = T.Get("Main.ExportBackupTitle"),
            Filter = T.Get("Main.BackupExportFilter"),
            FileName = $"owntv-{DateTime.UtcNow:yyyyMMdd-HHmm}.own"
        };
        if (dialog.ShowDialog(Window.GetWindow(this)!) != true)
        {
            return;
        }

        var prompt = new BackupPasswordWindow(false, true) { Owner = Window.GetWindow(this) };
        if (prompt.ShowDialog() != true)
        {
            return;
        }

        var checks = new Dictionary<BackupSection, CheckBox>
        {
            [BackupSection.Playlists] = SectionPlaylists,
            [BackupSection.Customize] = SectionCustomize,
            [BackupSection.Favorites] = SectionFavorites,
            [BackupSection.History] = SectionHistory,
            [BackupSection.Resume] = SectionResume,
            [BackupSection.ManualReorder] = SectionManualReorder,
            [BackupSection.Settings] = SectionSettings
        };
        var selected = checks
            .Where(pair => pair.Value.IsChecked == true)
            .Select(pair => pair.Key)
            .ToHashSet();
        if (selected.Count == 0)
        {
            StatusText.Text = T.Get("Leaf.SelectSection");
            return;
        }

        try
        {
            await _services.ExportBackupAsync(dialog.FileName, prompt.EffectivePassword, selected)
                .ConfigureAwait(true);
            StatusText.Text = T.Get("Main.BackupExported", dialog.FileName);
            RefreshBackup();
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Main.BackupExportFailed", ex.Message);
        }
    }

    private async void OnBackupRemote(object sender, RoutedEventArgs e)
    {
        StatusText.Text = T.Get("Leaf.RemoteRunning");
        try
        {
            var previews = await _services.PreviewSyncAsync().ConfigureAwait(true);
            var failed = previews.FirstOrDefault(preview => !preview.Success);
            if (failed is not null)
            {
                StatusText.Text = T.Get("Preview.SyncFailed", failed.Error ?? T.Get("Common.UnknownError"));
                return;
            }

            var total = previews.Sum(preview => preview.Preview.Total);
            if (total > 0)
            {
                var confirm = MessageBox.Show(
                    T.Get(
                        "Preview.SyncDetail",
                        previews.Count,
                        previews.Sum(preview => preview.Preview.TakeLocal),
                        previews.Sum(preview => preview.Preview.AddRemote),
                        previews.Sum(preview => preview.Preview.Remove),
                        previews.Sum(preview => preview.Preview.Conflicts)),
                    T.Get("Preview.SyncTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    StatusText.Text = T.Get("Main.SyncCancelled");
                    return;
                }
            }

            var report = await _services.RunSyncAsync().ConfigureAwait(true);
            StatusText.Text = report.Success
                ? T.Get("Leaf.RemoteOk", report.AppliedChanges, report.Conflicts)
                : T.Get("Leaf.RemoteFailed", report.Error ?? T.Get("Common.UnknownError"));
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Leaf.RemoteFailed", ex.Message);
        }
    }

    private void OnBackupShare(object sender, RoutedEventArgs e)
    {
        var path = _services.GeneralSettings.Get("backup.last_path");
        if (!File.Exists(path))
        {
            StatusText.Text = T.Get("Leaf.ShareMissing");
            return;
        }

        try
        {
            Clipboard.SetText(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"")
            {
                UseShellExecute = true
            });
            StatusText.Text = T.Get("Leaf.Shared", path);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private void OnLogRefresh(object sender, RoutedEventArgs e) => RefreshLog();

    private void OnLogExport(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new SaveFileDialog
            {
                Title = T.Get("Leaf.Export"),
                Filter = "*.log|*.log",
                FileName = $"owntv-log-{DateTime.UtcNow:yyyyMMdd-HHmm}.log"
            };
            if (dialog.ShowDialog(Window.GetWindow(this)!) == true)
            {
                File.Copy(AppLogger.LogPath, dialog.FileName, true);
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private void OnLogClear(object sender, RoutedEventArgs e)
    {
        AppLogger.Clear();
        RefreshLog();
    }

    private async void OnLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_languageReady || LanguageCombo.SelectedItem is not string name)
        {
            return;
        }

        var culture = AppLanguages.Languages.FirstOrDefault(language =>
            string.Equals(language.Endonym, name, StringComparison.OrdinalIgnoreCase))?.Culture
            ?? AppLanguages.Normalize(name);
        try
        {
            await _services.SaveLanguageAsync(culture).ConfigureAwait(true);
            Show(_kind);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private ProfileRow? SelectedProfile => ProfileList.SelectedItem as ProfileRow;

    private async void OnProfileSwitch(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } profile)
        {
            StatusText.Text = T.Get("Leaf.SelectProfile");
            return;
        }

        // PIN entry stays behind Settings; protected profiles are switched there.
        if (!string.IsNullOrEmpty(profile.PinHash))
        {
            StatusText.Text = T.Get("Leaf.ProfilePinInSettings", profile.Name);
            return;
        }

        var ok = await _services.Profiles.SwitchAsync(profile.Id, null).ConfigureAwait(true);
        StatusText.Text = T.Get(ok ? "Leaf.ProfileSwitched" : "Settings.Lock.Wrong");
        await RefreshProfilesAsync().ConfigureAwait(true);
    }

    private async void OnProfileAdd(object sender, RoutedEventArgs e)
    {
        var name = NewProfileName.Text.Trim();
        if (name.Length == 0)
        {
            StatusText.Text = T.Get("Leaf.ProfileNameRequired");
            return;
        }

        try
        {
            await _services.Profiles
                .CreateAsync(name, NewProfileKids.IsChecked == true, NewProfilePin.Password)
                .ConfigureAwait(true);
            NewProfileName.Clear();
            NewProfilePin.Clear();
            StatusText.Text = T.Get("Leaf.ProfileAdded", name);
            await RefreshProfilesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private async void OnProfileDelete(object sender, RoutedEventArgs e)
    {
        if (SelectedProfile is not { } profile)
        {
            StatusText.Text = T.Get("Leaf.SelectProfile");
            return;
        }

        var answer = MessageBox.Show(
            Window.GetWindow(this)!,
            T.Get("Leaf.DeleteProfileConfirm", profile.Name),
            T.Get("Common.Delete"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _services.Profiles.DeleteAsync(profile.Id).ConfigureAwait(true);
            StatusText.Text = T.Get("Leaf.ProfileDeleted", profile.Name);
            await RefreshProfilesAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (!_languageReady)
        {
            return;
        }

        PageTitle.Text = T.Get(_kind switch
        {
            MoreLeafKind.Favorites => "More.Favorites",
            MoreLeafKind.History => "More.History",
            MoreLeafKind.Backup => "More.Backup",
            MoreLeafKind.ErrorLog => "More.ErrorLog",
            MoreLeafKind.About => "More.About",
            MoreLeafKind.Downloads => "Nav.Downloads",
            _ => "Leaf.Switch"
        });
        _ = RefreshAsync();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        Unloaded -= OnUnloaded;
    }
}
