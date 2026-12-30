using System.IO;
using System.Windows;
using System.Windows.Controls;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Infrastructure.Storage;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// The rail's last destination, mirroring OwnTV Mobile's More screen: a profile card, then
/// Settings/Downloads and the Your things · Keep it safe · App groups. Local sync lives here,
/// not inside Settings, so it stays reachable when settings are locked.
/// </summary>
public partial class MoreView : UserControl
{
    private readonly AppServices _services;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler? SettingsRequested;
    public event EventHandler? ProfilesRequested;
    public event EventHandler? DownloadsRequested;
    public event EventHandler? FilesRequested;
    public event EventHandler? ServersRequested;
    public event EventHandler? FavoritesRequested;
    public event EventHandler? HistoryRequested;
    public event EventHandler? BackupRequested;
    public event EventHandler? LocalSyncRequested;
    public event EventHandler? LogRequested;
    public event EventHandler? AboutRequested;

    public MoreView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        T.LanguageChanged += OnLanguageChanged;
        _services.ProfilesChanged += OnProfilesChanged;
        _services.GeneralSettingsChanged += OnGeneralSettingsChanged;
        Unloaded += OnUnloaded;
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        try
        {
            var profile = await _services.Profiles.CurrentAsync(CancellationToken.None).ConfigureAwait(true);
            var name = profile?.Name?.Trim();
            ProfileName.Text = string.IsNullOrWhiteSpace(name) ? T.Get("Nav.Profile") : name!;
            ProfileInitial.Text = string.IsNullOrWhiteSpace(name)
                ? "?"
                : char.ToUpperInvariant(name![0]).ToString();

            var count = (await _services.Sources.ListAsync(CancellationToken.None).ConfigureAwait(true)).Count;
            ProfileLine.Text = T.Get("More.AllPlaylists") + " · " + T.Get("More.PlaylistCount", count);

            var profileId = profile?.Id ?? 1;
            var favoriteCount = (await _services.ChannelFavorites.ListAsync(profileId).ConfigureAwait(true)).Count;
            favoriteCount += (await _services.VodLibraryStore
                .ListFavoritesAsync(profileId, VodKind.Movie).ConfigureAwait(true)).Count;
            favoriteCount += (await _services.VodLibraryStore
                .ListFavoritesAsync(profileId, VodKind.Series).ConfigureAwait(true)).Count;
            FavoritesRow.ToolTip = T.Get("Leaf.Count", favoriteCount);

            var historyCount = (await _services.WatchHistory.ListAsync(500).ConfigureAwait(true)).Count;
            historyCount += (await _services.VodLibraryStore
                .ListHistoryAsync(profileId, VodKind.Movie, 500).ConfigureAwait(true)).Count;
            historyCount += (await _services.VodLibraryStore
                .ListHistoryAsync(profileId, VodKind.Series, 500).ConfigureAwait(true)).Count;
            HistoryRow.ToolTip = T.Get("Leaf.Count", historyCount);
            DownloadsRow.Visibility = FeatureVisibility.Enabled(RolloutFeature.F5, _services.GeneralSettings)
                ? Visibility.Visible
                : Visibility.Collapsed;
            DownloadsRow.ToolTip = T.Get("Leaf.Count", _services.VodDownload.Downloads.Count);

            var backupStamp = _services.GeneralSettings.Get("backup.last_at_ms");
            BackupRow.ToolTip = "⚠ " + (long.TryParse(backupStamp, out var value) && value > 0
                ? DateTimeOffset.FromUnixTimeMilliseconds(value).ToLocalTime().ToString("g")
                : T.Get("Leaf.Never"));

            var paired = await _services.ListPairedAsync().ConfigureAwait(true);
            SyncRow.ToolTip = T.Get(
                "Leaf.SyncState",
                paired.Count,
                T.Get(_services.IsSyncRunning ? "Leaf.SyncOn" : "Leaf.SyncOff"));
            LogRow.ToolTip = T.Get("Leaf.Count", File.Exists(AppLogger.LogPath)
                ? File.ReadAllLines(AppLogger.LogPath).Length
                : 0);
            AboutRow.ToolTip = _services.CurrentVersion;
        }
        catch
        {
            ProfileLine.Text = T.Get("More.AllPlaylists");
        }
    }

    private void OnSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OnProfiles(object sender, RoutedEventArgs e) => ProfilesRequested?.Invoke(this, EventArgs.Empty);

    private void OnDownloads(object sender, RoutedEventArgs e) => DownloadsRequested?.Invoke(this, EventArgs.Empty);

    private void OnFiles(object sender, RoutedEventArgs e) => FilesRequested?.Invoke(this, EventArgs.Empty);

    private void OnServers(object sender, RoutedEventArgs e) => ServersRequested?.Invoke(this, EventArgs.Empty);

    private void OnFavorites(object sender, RoutedEventArgs e) => FavoritesRequested?.Invoke(this, EventArgs.Empty);

    private void OnHistory(object sender, RoutedEventArgs e) => HistoryRequested?.Invoke(this, EventArgs.Empty);

    private void OnBackup(object sender, RoutedEventArgs e) => BackupRequested?.Invoke(this, EventArgs.Empty);

    private void OnLocalSync(object sender, RoutedEventArgs e) => LocalSyncRequested?.Invoke(this, EventArgs.Empty);

    private void OnLog(object sender, RoutedEventArgs e) => LogRequested?.Invoke(this, EventArgs.Empty);

    private void OnAbout(object sender, RoutedEventArgs e) => AboutRequested?.Invoke(this, EventArgs.Empty);

    private void OnLanguageChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private void OnProfilesChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private void OnGeneralSettingsChanged(object? sender, GeneralSettings settings) =>
        DownloadsRow.Visibility = FeatureVisibility.Enabled(RolloutFeature.F5, settings)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        _services.ProfilesChanged -= OnProfilesChanged;
        _services.GeneralSettingsChanged -= OnGeneralSettingsChanged;
        Unloaded -= OnUnloaded;
    }
}
