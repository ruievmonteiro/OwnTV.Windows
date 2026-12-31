using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OwnTV.Application.Files;
using OwnTV.Core.Files;
using OwnTV.Desktop.App.Localization;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Servers section (15.2): the active profile's SMB/WebDAV/Jellyfin configurations from
/// <see cref="RemoteServerConfigService"/>, add/edit forms per kind (the password/access-token
/// box is cleared after every save and its content only ever goes to the credential service
/// call), per-server test-connection with distinct secret-free states, and content browsing
/// that hands playback to the shell's existing Play* seams.
/// </summary>
public sealed partial class ServersView : UserControl
{
    /// <summary>Shell playback handoff for an opened SMB file (session + credentials resolved at use).</summary>
    public sealed record SmbPlaybackRequest(SmbFilesService.PlaybackSession Session, SmbCredentials Credentials);

    /// <summary>Shell playback handoff for an opened WebDAV file.</summary>
    public sealed record WebDavPlaybackRequest(WebDavFilesService.PlaybackSession Session, WebDavCredentials Credentials);

    private sealed class ServerRow(RemoteServerConfig config)
    {
        public RemoteServerConfig Config { get; } = config;
        public string Title { get; } = config.Kind switch
        {
            RemoteServerKind.Smb => $@"\\{config.Host}\{config.Share}",
            RemoteServerKind.WebDav => config.BaseUrl ?? string.Empty,
            _ => config.ServerUrl ?? string.Empty,
        };
        public string MetaText { get; } = config.Kind switch
        {
            RemoteServerKind.Smb => "SMB",
            RemoteServerKind.WebDav => "WebDAV",
            _ => "Jellyfin",
        } + (string.IsNullOrWhiteSpace(config.Username) ? string.Empty : $" · {config.Username}");
    }

    private sealed class ContentRow(string title, string metaText, string resumeText, LocalFile? file, JellyfinItem? jellyItem)
    {
        public string Title { get; } = title;
        public string MetaText { get; } = metaText;
        public string ResumeText { get; } = resumeText;
        public bool HasMeta => !string.IsNullOrEmpty(MetaText) || !string.IsNullOrEmpty(ResumeText);
        public LocalFile? File { get; } = file;
        public JellyfinItem? JellyItem { get; } = jellyItem;
    }

    private readonly AppServices _services;
    private readonly ServersViewModel _vm;
    private RemoteServerKind _formKind = RemoteServerKind.Smb;
    private string? _editingId;
    private CancellationTokenSource? _loadCts;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler<SmbPlaybackRequest>? SmbPlaybackRequested;
    public event EventHandler<WebDavPlaybackRequest>? WebDavPlaybackRequested;
    public event EventHandler<JellyfinLibraryService.PlaybackSession>? JellyfinPlaybackRequested;
    public event EventHandler<string>? StatusMessage;

    public ServersView(AppServices services)
    {
        _services = services;
        _vm = new ServersViewModel(
            services.RemoteServerConfigs, services.SmbFiles, services.WebDavFiles, services.JellyfinLibrary,
            services.JellyfinSync);
        InitializeComponent();
        SelectKind(RemoteServerKind.Smb);
        Unloaded += (_, _) =>
        {
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            _loadCts = null;
        };
    }

    /// <summary>Shown by the shell when the Servers section becomes active (and on profile change).</summary>
    public void Show() => _ = LoadAsync();

    /// <summary>Reloads for the now-active profile (profile switch refresh).</summary>
    public void Refresh() => _ = LoadAsync();

    private async Task LoadAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = new CancellationTokenSource();
        var ct = _loadCts.Token;
        SetStatus(T.Get("Files.Loading"));
        try
        {
            await _vm.LoadAsync(_services.VodLibrary.ProfileId, ct).ConfigureAwait(true);
            if (ct.IsCancellationRequested)
            {
                return;
            }

            RenderServers();
            if (_vm.Selected is { } selected)
            {
                FillForm(selected);
            }

            SetStatus(_vm.Servers.Count == 0 ? T.Get("Servers.Empty") : null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Superseded by a newer load.
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load servers.", ex);
            SetStatus(T.Get("Common.Error", ex.Message), isError: true);
        }
    }

    // ---- server list ----------------------------------------------------------------------------

    private void UpdateSyncButton() =>
        SyncButton.IsEnabled = _vm.Selected?.Kind == RemoteServerKind.Jellyfin;

    private void RenderServers()
    {
        UpdateSyncButton();
        ServerList.ItemsSource = _vm.Servers.Select(config => new ServerRow(config)).ToArray();
        ServerList.SelectedItem = _vm.Servers
            .Select((config, index) => (config, index))
            .FirstOrDefault(pair => pair.config.Id == _vm.Selected?.Id).index >= 0
                ? ServerList.Items.Cast<ServerRow>().FirstOrDefault(row => row.Config.Id == _vm.Selected?.Id)
                : null;
    }

    private void OnServerSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ServerList.SelectedItem is ServerRow row)
        {
            _vm.Select(row.Config);
            FillForm(row.Config);
            ClearContent();
            UpdateSyncButton();
            SetStatus(null);
        }
    }

    // ---- add / edit form --------------------------------------------------------------------------

    private void SelectKind(RemoteServerKind kind)
    {
        _formKind = kind;
        SmbFields.Visibility = kind == RemoteServerKind.Smb ? Visibility.Visible : Visibility.Collapsed;
        WebDavFields.Visibility = kind == RemoteServerKind.WebDav ? Visibility.Visible : Visibility.Collapsed;
        JellyfinFields.Visibility = kind == RemoteServerKind.Jellyfin ? Visibility.Visible : Visibility.Collapsed;
        PasswordLabel.Text = T.Get(kind == RemoteServerKind.Jellyfin ? "Servers.AccessToken" : "Servers.Password");
        HighlightKindButton(KindSmbButton, kind == RemoteServerKind.Smb);
        HighlightKindButton(KindWebDavButton, kind == RemoteServerKind.WebDav);
        HighlightKindButton(KindJellyfinButton, kind == RemoteServerKind.Jellyfin);
    }

    private void HighlightKindButton(Button button, bool selected) =>
        button.Background = (Brush)FindResource(selected ? "AccentBrush" : "StageControlFillBrush");

    private void OnKindSmb(object sender, RoutedEventArgs e) => SelectKind(RemoteServerKind.Smb);

    private void OnKindWebDav(object sender, RoutedEventArgs e) => SelectKind(RemoteServerKind.WebDav);

    private void OnKindJellyfin(object sender, RoutedEventArgs e) => SelectKind(RemoteServerKind.Jellyfin);

    private void FillForm(RemoteServerConfig config)
    {
        _editingId = config.Id;
        SelectKind(config.Kind);
        HostBox.Text = config.Host ?? string.Empty;
        ShareBox.Text = config.Share ?? string.Empty;
        BaseBox.Text = config.BaseSegments is { Count: > 0 } segments ? string.Join("\\", segments) : string.Empty;
        EncryptedBox.IsChecked = config.Encrypted;
        BaseUrlBox.Text = config.BaseUrl ?? string.Empty;
        ServerUrlBox.Text = config.ServerUrl ?? string.Empty;
        UserIdBox.Text = config.UserId ?? string.Empty;
        DeviceIdBox.Text = config.DeviceId ?? string.Empty;
        UsernameBox.Text = config.Username ?? string.Empty;
        PasswordBox.Password = string.Empty; // blank on edit = keep the stored secret
    }

    private void ClearForm()
    {
        _editingId = null;
        HostBox.Clear();
        ShareBox.Clear();
        BaseBox.Clear();
        EncryptedBox.IsChecked = false;
        BaseUrlBox.Clear();
        ServerUrlBox.Clear();
        UserIdBox.Clear();
        DeviceIdBox.Clear();
        UsernameBox.Clear();
        PasswordBox.Password = string.Empty;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        var password = PasswordBox.Password;
        PasswordBox.Password = string.Empty; // the secret leaves the control immediately
        try
        {
            var username = NullIfBlank(UsernameBox.Text);
            RemoteServerConfig saved;
            switch (_formKind)
            {
                case RemoteServerKind.Smb:
                {
                    var source = new SmbSource(
                        HostBox.Text.Trim(), ShareBox.Text.Trim(), ParseBasePath(BaseBox.Text),
                        username, EncryptedBox.IsChecked == true);
                    var credentials = password.Length > 0 ? new SmbCredentials(username, password) : null;
                    saved = await _vm.SaveSmbAsync(source, credentials, _editingId).ConfigureAwait(true);
                    break;
                }
                case RemoteServerKind.WebDav:
                {
                    var source = WebDavSource.Parse(BaseUrlBox.Text.Trim(), username);
                    var credentials = password.Length > 0 ? new WebDavCredentials(username, password) : null;
                    saved = await _vm.SaveWebDavAsync(source, credentials, _editingId).ConfigureAwait(true);
                    break;
                }
                default:
                {
                    saved = await _vm.SaveJellyfinAsync(
                        ServerUrlBox.Text.Trim(), UserIdBox.Text.Trim(), username,
                        NullIfBlank(DeviceIdBox.Text),
                        password.Length > 0 ? password : null, _editingId).ConfigureAwait(true);
                    break;
                }
            }

            await _vm.ReloadAfterSaveAsync(saved.Id).ConfigureAwait(true);
            RenderServers();
            SetStatus(null);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save server.", ex);
            SetStatus(T.Get("Common.Error", ex.Message), isError: true);
        }
    }

    private static string? NullIfBlank(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static List<string> ParseBasePath(string text) =>
        text.Split('\\', '/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

    // ---- actions ------------------------------------------------------------------------------------

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (_vm.Selected is not { } selected)
        {
            return;
        }

        var answer = MessageBox.Show(
            T.Get("Servers.RemoveConfirm", ServerListTitle(selected)),
            T.Get("Servers.Remove"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _vm.RemoveSelectedAsync().ConfigureAwait(true);
            ClearForm();
            RenderServers();
            ClearContent();
            SetStatus(_vm.Servers.Count == 0 ? T.Get("Servers.Empty") : null);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to remove server.", ex);
            SetStatus(T.Get("Common.Error", ex.Message), isError: true);
        }
    }

    private async void OnSync(object sender, RoutedEventArgs e)
    {
        try
        {
            var result = await _vm.SyncSelectedAsync().ConfigureAwait(true);
            SetStatus(result is null ? null : T.Get("Servers.SyncDone", result.Movies, result.Series, result.Episodes), isSuccess: result is not null);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to sync Jellyfin server.", ex);
            SetStatus(T.Get("Common.Error", ex.Message), isError: true);
        }
    }

    private async void OnRemoveCredentials(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vm.RemoveSelectedCredentialsAsync().ConfigureAwait(true);
            UpdateTestStatus();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to remove server credentials.", ex);
            SetStatus(T.Get("Common.Error", ex.Message), isError: true);
        }
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        SetStatus(T.Get("Servers.Testing"));
        try
        {
            await _vm.TestConnectionAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppLogger.Log("Server test connection failed.", ex);
        }

        UpdateTestStatus();
        await RenderContentAsync().ConfigureAwait(true);
    }

    private void UpdateTestStatus()
    {
        switch (_vm.TestState)
        {
            case ServerTestState.Connected:
                SetStatus(T.Get("Servers.Connected"), isSuccess: true);
                break;
            case ServerTestState.AuthenticationFailed:
                SetStatus(T.Get("Servers.AuthFailed"), isError: true);
                break;
            case ServerTestState.ConnectionFailed:
                SetStatus(T.Get("Servers.ConnectionFailed"), isError: true);
                break;
            case ServerTestState.MissingCredential:
                SetStatus(T.Get("Servers.MissingCredential"), isError: true);
                break;
            default:
                SetStatus(null);
                break;
        }
    }

    // State presentation parity (Mobile server sheet answer line,
    // DownloadDestinationDialogs.kt:218-224): an error in the danger colour, a
    // success in accent; neutral notices keep the muted header colour.
    private void SetStatus(string? message, bool isError = false, bool isSuccess = false)
    {
        StatusText.Text = message ?? string.Empty;
        StatusText.Foreground = (Brush)FindResource(
            isError ? "StageDangerBrush" : isSuccess ? "AccentBrush" : "MutedTextBrush");
    }

    private static string ServerListTitle(RemoteServerConfig config) => config.Kind switch
    {
        RemoteServerKind.Smb => $@"\\{config.Host}\{config.Share}",
        RemoteServerKind.WebDav => config.BaseUrl ?? string.Empty,
        _ => config.ServerUrl ?? string.Empty,
    };

    // ---- content browsing -----------------------------------------------------------------------------

    private async Task RenderContentAsync()
    {
        RenderBreadcrumbs();
        ContentBackButton.IsEnabled = _vm.CanGoBack;
        if (_vm.IsJellyfinMode && _vm.JellyfinItems is { } jellyItems)
        {
            ContentList.ItemsSource = jellyItems.Select(item => new ContentRow(
                item.Name,
                JellyfinMeta(item),
                item.UserData is { PositionMs: > 0 } data
                    ? T.Get("Files.Resume", TimeSpan.FromMilliseconds(data.PositionMs).ToString(@"mm\:ss", CultureInfo.CurrentCulture))
                    : string.Empty,
                file: null,
                jellyItem: item)).ToArray();
            return;
        }

        if (_vm.Listing is not { } listing)
        {
            ContentList.ItemsSource = null;
            return;
        }

        var profileId = _vm.ProfileId;
        var progress = _vm.Selected?.Kind switch
        {
            RemoteServerKind.Smb => await _services.SmbFiles.ObserveProgressAsync(profileId).ConfigureAwait(true),
            RemoteServerKind.WebDav => await _services.WebDavFiles.ObserveProgressAsync(profileId).ConfigureAwait(true),
            _ => new Dictionary<string, LocalFileProgress>(),
        };
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ContentList.ItemsSource = listing.Visible(FileSort.Name, descending: false)
            .Select(file => new ContentRow(
                file.Name,
                MetaFor(file),
                ResumeTextFor(file, progress, now),
                file: file,
                jellyItem: null)).ToArray();
    }

    private static string MetaFor(LocalFile file) => file.Kind == LocalFileKind.Folder
        ? string.Empty
        : file.SizeBytes is { } size ? FormatBytes(size) : string.Empty;

    private static string JellyfinMeta(JellyfinItem item) =>
        item.Type ?? item.MediaType ?? string.Empty;

    private string ResumeTextFor(LocalFile file, IReadOnlyDictionary<string, LocalFileProgress> progress, long nowMs)
    {
        if (file.Kind is not (LocalFileKind.Audio or LocalFileKind.Video) || file.SizeBytes is not { } size)
        {
            return string.Empty;
        }

        var resumeMs = LocalFileResume.ResumePosition(progress, file.Location, size, nowMs);
        return resumeMs is { } position && position > 0
            ? T.Get("Files.Resume", TimeSpan.FromMilliseconds(position).ToString(@"mm\:ss", CultureInfo.CurrentCulture))
            : string.Empty;
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1_073_741_824 => string.Format(CultureInfo.CurrentCulture, "{0:0.0} GB", bytes / 1073741824.0),
        >= 1_048_576 => string.Format(CultureInfo.CurrentCulture, "{0:0.0} MB", bytes / 1048576.0),
        >= 1024 => string.Format(CultureInfo.CurrentCulture, "{0:0} KB", bytes / 1024.0),
        _ => string.Format(CultureInfo.CurrentCulture, "{0} B", bytes),
    };

    private void RenderBreadcrumbs()
    {
        BreadcrumbPanel.Children.Clear();
        if (_vm.IsJellyfinMode)
        {
            return;
        }

        for (var i = 0; i < _vm.Segments.Count; i++)
        {
            var index = i;
            var button = new Button
            {
                Content = _vm.Segments[i],
                Margin = new Thickness(0, 0, 4, 0),
                Style = (Style)FindResource("StageTool"),
            };
            button.Click += async (_, _) =>
            {
                try
                {
                    await _vm.JumpToAsync(index).ConfigureAwait(true);
                    await RenderContentAsync().ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    AppLogger.Log("Failed to jump in server folder.", ex);
                    SetStatus(T.Get("Common.Error", ex.Message), isError: true);
                }
            };
            BreadcrumbPanel.Children.Add(button);
        }
    }

    private void ClearContent()
    {
        ContentList.ItemsSource = null;
        BreadcrumbPanel.Children.Clear();
        ContentBackButton.IsEnabled = false;
    }

    private async void OnContentBack(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await _vm.BackAsync().ConfigureAwait(true))
            {
                await RenderContentAsync().ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to go back in server folder.", ex);
            SetStatus(T.Get("Common.Error", ex.Message), isError: true);
        }
    }

    private void OnContentDoubleClick(object sender, MouseButtonEventArgs e) => OpenSelectedContent();

    private void OnContentKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            OpenSelectedContent();
            e.Handled = true;
        }
        else if (e.Key == Key.Back)
        {
            OnContentBack(sender, e);
            e.Handled = true;
        }
    }

    private void OpenSelectedContent()
    {
        if (ContentList.SelectedItem is not ContentRow row)
        {
            return;
        }

        _ = OpenContentAsync(row);
    }

    private async Task OpenContentAsync(ContentRow row)
    {
        try
        {
            if (row.JellyItem is { } jellyItem)
            {
                if (await _vm.EnterJellyfinItemAsync(jellyItem).ConfigureAwait(true))
                {
                    await RenderContentAsync().ConfigureAwait(true);
                    return;
                }

                var session = await _vm.OpenJellyfinItemAsync(jellyItem).ConfigureAwait(true);
                JellyfinPlaybackRequested?.Invoke(this, session);
                return;
            }

            if (row.File is not { } file)
            {
                return;
            }

            if (file.Kind == LocalFileKind.Folder)
            {
                await _vm.EnterFolderAsync(file).ConfigureAwait(true);
                await RenderContentAsync().ConfigureAwait(true);
                return;
            }

            switch (_vm.Selected?.Kind)
            {
                case RemoteServerKind.Smb:
                {
                    var (session, credentials) = await _vm.OpenSmbFileAsync(file).ConfigureAwait(true);
                    SmbPlaybackRequested?.Invoke(this, new SmbPlaybackRequest(session, credentials));
                    break;
                }
                case RemoteServerKind.WebDav:
                {
                    var (session, credentials) = await _vm.OpenWebDavFileAsync(file).ConfigureAwait(true);
                    WebDavPlaybackRequested?.Invoke(this, new WebDavPlaybackRequest(session, credentials));
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to open server item.", ex);
            StatusMessage?.Invoke(this, T.Get("Common.Error", ex.Message));
        }
    }
}
