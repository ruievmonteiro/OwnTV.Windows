using System.IO;
using OwnTV.Application.Files;
using OwnTV.Core.Files;
using OwnTV.Infrastructure.Catalog;

namespace OwnTV.Desktop.App.Views;

/// <summary>Outcome of a server test-connection attempt, kept distinct for the UI (15.2).</summary>
public enum ServerTestState
{
    NotTested,
    Loading,
    Connected,
    AuthenticationFailed,
    ConnectionFailed,
    MissingCredential,
}

/// <summary>
/// Testable state behind <see cref="ServersView"/>: the active profile's server list, the
/// add/edit form's save operations, per-kind test-connection outcomes (resolved credentials at
/// use time; failures mapped to secret-free states), and content browsing for SMB/WebDAV
/// (segment stack, like Files) and Jellyfin (library → children → show levels). Playback
/// itself stays with the shell's existing Play* seams — this class only resolves sessions.
/// </summary>
public sealed class ServersViewModel(
    RemoteServerConfigService configs,
    SmbFilesService smb,
    WebDavFilesService webDav,
    JellyfinLibraryService jellyfin,
    JellyfinCatalogSyncer jellyfinSync)
{
    private readonly RemoteServerConfigService _configs =
        configs ?? throw new ArgumentNullException(nameof(configs));
    private readonly SmbFilesService _smb = smb ?? throw new ArgumentNullException(nameof(smb));
    private readonly WebDavFilesService _webDav = webDav ?? throw new ArgumentNullException(nameof(webDav));
    private readonly JellyfinLibraryService _jellyfin =
        jellyfin ?? throw new ArgumentNullException(nameof(jellyfin));
    private readonly JellyfinCatalogSyncer _jellyfinSync =
        jellyfinSync ?? throw new ArgumentNullException(nameof(jellyfinSync));

    private readonly List<string> _segments = [];
    private readonly List<IReadOnlyList<JellyfinItem>> _jellyfinParents = [];

    public long ProfileId { get; private set; }
    public IReadOnlyList<RemoteServerConfig> Servers { get; private set; } = [];
    public RemoteServerConfig? Selected { get; private set; }
    public ServerTestState TestState { get; private set; } = ServerTestState.NotTested;

    /// <summary>Current SMB/WebDAV folder segments below the source base.</summary>
    public IReadOnlyList<string> Segments => _segments;

    /// <summary>Current SMB/WebDAV listing, or null before a successful test/open.</summary>
    public FileListing? Listing { get; private set; }

    /// <summary>Current Jellyfin level items, or null outside Jellyfin browsing.</summary>
    public IReadOnlyList<JellyfinItem>? JellyfinItems { get; private set; }

    public bool IsJellyfinMode { get; private set; }
    public bool CanGoBack => IsJellyfinMode ? _jellyfinParents.Count > 0 : _segments.Count > 0;

    private JellyfinServerInfo? _jellyfinServer;
    private JellyfinSession? _jellyfinSession;

    /// <summary>Loads (or reloads, on profile switch) the active profile's servers.</summary>
    public async Task LoadAsync(long profileId, CancellationToken ct = default)
    {
        ProfileId = profileId;
        Servers = await _configs.ListAsync(profileId, null, ct).ConfigureAwait(false);
        if (Selected is not null && Servers.All(server => server.Id != Selected.Id))
        {
            Selected = null;
        }

        Selected ??= Servers.FirstOrDefault();
        TestState = ServerTestState.NotTested;
        ClearContent();
    }

    public void Select(RemoteServerConfig? config)
    {
        Selected = config;
        TestState = ServerTestState.NotTested;
        ClearContent();
    }

    // ---- add / edit ---------------------------------------------------------------------------

    public Task<RemoteServerConfig> SaveSmbAsync(
        SmbSource source, SmbCredentials? credentials, string? editingId, CancellationToken ct = default) =>
        editingId is null
            ? _configs.CreateSmbAsync(ProfileId, source, credentials, ct)
            : _configs.EditSmbAsync(ProfileId, editingId, source, credentials, ct);

    public Task<RemoteServerConfig> SaveWebDavAsync(
        WebDavSource source, WebDavCredentials? credentials, string? editingId, CancellationToken ct = default) =>
        editingId is null
            ? _configs.CreateWebDavAsync(ProfileId, source, credentials, ct)
            : _configs.EditWebDavAsync(ProfileId, editingId, source, credentials, ct);

    public Task<RemoteServerConfig> SaveJellyfinAsync(
        string serverUrl, string userId, string? username, string? deviceId, string? accessToken,
        string? editingId, CancellationToken ct = default) =>
        editingId is null
            ? _configs.CreateJellyfinAsync(ProfileId, serverUrl, userId, username, deviceId, accessToken, ct)
            : _configs.EditJellyfinAsync(ProfileId, editingId, serverUrl, userId, username, deviceId, accessToken, ct);

    /// <summary>After a save, refresh the list (keeping the saved entry selected).</summary>
    public async Task ReloadAfterSaveAsync(string savedId, CancellationToken ct = default)
    {
        await LoadAsync(ProfileId, ct).ConfigureAwait(false);
        Selected = Servers.FirstOrDefault(server => server.Id == savedId) ?? Selected;
    }

    public async Task RemoveSelectedAsync(CancellationToken ct = default)
    {
        if (Selected is null)
        {
            return;
        }

        await _configs.RemoveAsync(ProfileId, Selected.Id, ct).ConfigureAwait(false);
        Selected = null;
        await LoadAsync(ProfileId, ct).ConfigureAwait(false);
    }

    public async Task RemoveSelectedCredentialsAsync(CancellationToken ct = default)
    {
        if (Selected is null)
        {
            return;
        }

        await _configs.RemoveCredentialsAsync(ProfileId, Selected.Id, ct).ConfigureAwait(false);
        TestState = ServerTestState.NotTested;
    }

    // ---- test connection ------------------------------------------------------------------------

    /// <summary>
    /// Resolves the stored credential at use time and reads the server's root: SMB/WebDAV list
    /// the share root into <see cref="Listing"/>; Jellyfin loads the account libraries.
    /// Failures map to distinct secret-free states.
    /// </summary>
    public async Task TestConnectionAsync(CancellationToken ct = default)
    {
        if (Selected is null)
        {
            return;
        }

        TestState = ServerTestState.Loading;
        try
        {
            switch (Selected.Kind)
            {
                case RemoteServerKind.Smb:
                {
                    var source = Selected.ToSmbSource();
                    var credentials = await _configs.ResolveSmbCredentialsAsync(ProfileId, Selected.Id, ct)
                        .ConfigureAwait(false);
                    _segments.Clear();
                    Listing = await _smb.ListAsync(source, [], credentials, ct).ConfigureAwait(false);
                    break;
                }
                case RemoteServerKind.WebDav:
                {
                    var source = Selected.ToWebDavSource();
                    var credentials = await _configs.ResolveWebDavCredentialsAsync(ProfileId, Selected.Id, ct)
                        .ConfigureAwait(false);
                    _segments.Clear();
                    Listing = await _webDav.ListAsync(source, [], credentials, ct).ConfigureAwait(false);
                    break;
                }
                case RemoteServerKind.Jellyfin:
                {
                    _jellyfinSession = await _configs.ResolveJellyfinSessionAsync(ProfileId, Selected.Id, ct)
                        .ConfigureAwait(false);
                    _jellyfinServer = new JellyfinServerInfo(string.Empty, Selected.ServerUrl ?? string.Empty);
                    _jellyfinParents.Clear();
                    JellyfinItems = await _jellyfin.GetLibrariesAsync(_jellyfinServer, _jellyfinSession, ct)
                        .ConfigureAwait(false);
                    break;
                }
            }

            IsJellyfinMode = Selected.Kind == RemoteServerKind.Jellyfin;
            TestState = ServerTestState.Connected;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            TestState = ServerTestState.NotTested;
            throw;
        }
        catch (CredentialMissingException)
        {
            TestState = ServerTestState.MissingCredential;
        }
        catch (Exception ex) when (IsAuthenticationFailure(Selected.Kind, ex))
        {
            TestState = ServerTestState.AuthenticationFailed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException
            or WebDavException or JellyfinFailureException)
        {
            TestState = ServerTestState.ConnectionFailed;
        }
    }

    private static bool IsAuthenticationFailure(RemoteServerKind kind, Exception ex) => kind switch
    {
        RemoteServerKind.Smb => ex is SmbAuthenticationException,
        RemoteServerKind.WebDav => ex is WebDavException { StatusCode: 401 or 403 },
        RemoteServerKind.Jellyfin => ex is JellyfinFailureException { Status: 401 },
        _ => false,
    };

    // ---- SMB/WebDAV content browsing -------------------------------------------------------------

    private async Task<SmbCredentials> ResolveSmbOrNullAsync(RemoteServerConfig config, CancellationToken ct) =>
        await _configs.ResolveSmbCredentialsAsync(config.ProfileId, config.Id, ct).ConfigureAwait(false);

    private async Task<WebDavCredentials> ResolveWebDavOrNullAsync(RemoteServerConfig config, CancellationToken ct) =>
        await _configs.ResolveWebDavCredentialsAsync(config.ProfileId, config.Id, ct).ConfigureAwait(false);

    /// <summary>Descends into a folder row (segment = folder name), then reloads.</summary>
    public async Task EnterFolderAsync(LocalFile folder, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(folder);
        _segments.Add(folder.Name);
        await ReloadRemoteAsync(ct).ConfigureAwait(false);
    }

    /// <summary>Pops one folder level; false at the share root.</summary>
    public async Task<bool> BackAsync(CancellationToken ct = default)
    {
        if (IsJellyfinMode)
        {
            if (_jellyfinParents.Count == 0)
            {
                return false;
            }

            JellyfinItems = _jellyfinParents[^1];
            _jellyfinParents.RemoveAt(_jellyfinParents.Count - 1);
            return true;
        }

        if (_segments.Count == 0)
        {
            return false;
        }

        _segments.RemoveAt(_segments.Count - 1);
        await ReloadRemoteAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <summary>Truncates the segment stack to a breadcrumb index.</summary>
    public async Task JumpToAsync(int index, CancellationToken ct = default)
    {
        if ((uint)index >= (uint)_segments.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        _segments.RemoveRange(index + 1, _segments.Count - index - 1);
        await ReloadRemoteAsync(ct).ConfigureAwait(false);
    }

    private async Task ReloadRemoteAsync(CancellationToken ct)
    {
        if (Selected is null)
        {
            return;
        }

        try
        {
            Listing = Selected.Kind switch
            {
                RemoteServerKind.Smb => await _smb.ListAsync(
                    Selected.ToSmbSource(), _segments,
                    await ResolveSmbOrNullAsync(Selected, ct).ConfigureAwait(false), ct).ConfigureAwait(false),
                RemoteServerKind.WebDav => await _webDav.ListAsync(
                    Selected.ToWebDavSource(), _segments,
                    await ResolveWebDavOrNullAsync(Selected, ct).ConfigureAwait(false), ct).ConfigureAwait(false),
                _ => Listing,
            };
            TestState = ServerTestState.Connected;
        }
        catch (CredentialMissingException)
        {
            Listing = null;
            TestState = ServerTestState.MissingCredential;
        }
    }

    /// <summary>Resolves credentials + playback session for an SMB file (shell plays via PlaySmbFileAsync).</summary>
    public async Task<(SmbFilesService.PlaybackSession Session, SmbCredentials Credentials)> OpenSmbFileAsync(
        LocalFile file, CancellationToken ct = default)
    {
        var config = RequireKind(RemoteServerKind.Smb);
        var credentials = await _configs.ResolveSmbCredentialsAsync(ProfileId, config.Id, ct).ConfigureAwait(false);
        var visible = (Listing ?? throw new InvalidOperationException("No folder is loaded."))
            .Visible(FileSort.Name, descending: false);
        var session = await _smb.OpenAsync(visible, file, config.ToSmbSource(), ProfileId, credentials, ct)
            .ConfigureAwait(false);
        return (session, credentials);
    }

    /// <summary>Resolves credentials + playback session for a WebDAV file.</summary>
    public async Task<(WebDavFilesService.PlaybackSession Session, WebDavCredentials Credentials)> OpenWebDavFileAsync(
        LocalFile file, CancellationToken ct = default)
    {
        var config = RequireKind(RemoteServerKind.WebDav);
        var credentials = await _configs.ResolveWebDavCredentialsAsync(ProfileId, config.Id, ct).ConfigureAwait(false);
        var visible = (Listing ?? throw new InvalidOperationException("No folder is loaded."))
            .Visible(FileSort.Name, descending: false);
        var session = await _webDav.OpenAsync(visible, file, config.ToWebDavSource(), ProfileId, credentials, ct)
            .ConfigureAwait(false);
        return (session, credentials);
    }

    // ---- Jellyfin browsing ---------------------------------------------------------------------------

    /// <summary>
    /// Enters a Jellyfin folder-like item (library/show): shows its children, or a show's
    /// episodes in season/episode order. Returns false for playable items (use OpenJellyfinItemAsync).
    /// </summary>
    public async Task<bool> EnterJellyfinItemAsync(JellyfinItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_jellyfinServer is null || _jellyfinSession is null || JellyfinItems is null)
        {
            return false;
        }

        IReadOnlyList<JellyfinItem> next;
        if (item.Type == "Series")
        {
            var (_, episodes) = await _jellyfin.GetShowAsync(_jellyfinServer, _jellyfinSession, item.Id, ct)
                .ConfigureAwait(false);
            next = episodes
                .OrderBy(episode => episode.ParentIndex ?? 0)
                .ThenBy(episode => episode.Index ?? 0)
                .ToList();
        }
        else if (item.IsFolder || item.Type is "CollectionFolder" or "UserView" or "Folder")
        {
            next = await _jellyfin.GetChildrenAsync(_jellyfinServer, _jellyfinSession, item.Id, ct)
                .ConfigureAwait(false);
        }
        else
        {
            return false;
        }

        _jellyfinParents.Add(JellyfinItems);
        JellyfinItems = next;
        return true;
    }

    /// <summary>Opens a playable Jellyfin item through the library service (shell plays via PlayJellyfinAsync).</summary>
    public async Task<JellyfinLibraryService.PlaybackSession> OpenJellyfinItemAsync(
        JellyfinItem item, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        if (_jellyfinServer is null || _jellyfinSession is null)
        {
            throw new InvalidOperationException("Connect to the Jellyfin server first.");
        }

        return await _jellyfin.OpenAsync(_jellyfinServer, _jellyfinSession, item, ProfileId, ct)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Syncs the selected Jellyfin server's catalog and pulls remote progress for the captured
    /// profile (15.3). Returns null when the selection is not a Jellyfin source.
    /// </summary>
    public async Task<OwnTV.Infrastructure.Catalog.JellyfinSyncResult?> SyncSelectedAsync(CancellationToken ct = default) =>
        Selected is { Kind: RemoteServerKind.Jellyfin } selected
            ? await _jellyfinSync.SyncAsync(ProfileId, selected.Id, ct).ConfigureAwait(false)
            : null;

    private RemoteServerConfig RequireKind(RemoteServerKind kind) =>
        Selected is { } selected && selected.Kind == kind
            ? selected
            : throw new InvalidOperationException($"The selected server is not a {kind} source.");

    private void ClearContent()
    {
        _segments.Clear();
        Listing = null;
        JellyfinItems = null;
        IsJellyfinMode = false;
        _jellyfinParents.Clear();
        _jellyfinServer = null;
        _jellyfinSession = null;
    }
}
