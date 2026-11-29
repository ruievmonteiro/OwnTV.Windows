using System.Windows;
using System.Windows.Controls;
using OwnTV.Desktop.App.Localization;
using OwnTV.Infrastructure.Storage;
using Button = System.Windows.Controls.Button;
using ContextMenu = System.Windows.Controls.ContextMenu;
using MenuItem = System.Windows.Controls.MenuItem;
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
    public event EventHandler? BackupImportRequested;
    public event EventHandler? BackupExportRequested;
    public event EventHandler? LocalSyncRequested;
    public event EventHandler? LogRequested;
    public event EventHandler? AboutRequested;

    public MoreView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        T.LanguageChanged += OnLanguageChanged;
        _services.ProfilesChanged += OnProfilesChanged;
        Unloaded += OnUnloaded;
        _ = RefreshAsync();
    }

    public async Task RefreshAsync()
    {
        try
        {
            var profile = await new SqliteProfileRepository(_services.Database)
                .CurrentAsync(CancellationToken.None).ConfigureAwait(true);
            var name = profile?.Name?.Trim();
            ProfileName.Text = string.IsNullOrWhiteSpace(name) ? T.Get("Nav.Profile") : name!;
            ProfileInitial.Text = string.IsNullOrWhiteSpace(name)
                ? "?"
                : char.ToUpperInvariant(name![0]).ToString();

            var count = (await _services.Sources.ListAsync(CancellationToken.None).ConfigureAwait(true)).Count;
            ProfileLine.Text = T.Get("More.AllPlaylists") + " · " + T.Get("More.PlaylistCount", count);
        }
        catch
        {
            ProfileLine.Text = T.Get("More.AllPlaylists");
        }
    }

    private void OnSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private void OnProfiles(object sender, RoutedEventArgs e) => ProfilesRequested?.Invoke(this, EventArgs.Empty);

    private void OnDownloads(object sender, RoutedEventArgs e) => DownloadsRequested?.Invoke(this, EventArgs.Empty);

    private void OnBackup(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = sender as UIElement,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom
        };

        var import = new MenuItem { Header = T.Get("Menu.ImportBackup").Replace("_", string.Empty) };
        import.Click += (_, _) => BackupImportRequested?.Invoke(this, EventArgs.Empty);
        var export = new MenuItem { Header = T.Get("Menu.ExportBackup").Replace("_", string.Empty) };
        export.Click += (_, _) => BackupExportRequested?.Invoke(this, EventArgs.Empty);
        menu.Items.Add(import);
        menu.Items.Add(export);
        menu.IsOpen = true;
    }

    private void OnLocalSync(object sender, RoutedEventArgs e) => LocalSyncRequested?.Invoke(this, EventArgs.Empty);

    private void OnLog(object sender, RoutedEventArgs e) => LogRequested?.Invoke(this, EventArgs.Empty);

    private void OnAbout(object sender, RoutedEventArgs e) => AboutRequested?.Invoke(this, EventArgs.Empty);

    private void OnLanguageChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private void OnProfilesChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        _services.ProfilesChanged -= OnProfilesChanged;
        Unloaded -= OnUnloaded;
    }
}
