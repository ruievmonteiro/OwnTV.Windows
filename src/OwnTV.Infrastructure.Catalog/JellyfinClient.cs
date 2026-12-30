using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OwnTV.Core.Files;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Catalog;

/// <summary>
/// Jellyfin client mirroring Core's <c>JellyfinClient</c>: anonymous discovery may follow
/// redirects (http→https upgrades), but every token-carrying call uses a no-redirect client so
/// the Authorization header can never be resent to an unexpected host. Device profile declares
/// mpv's wide direct-play set; transcoding stays server-side (the profile only describes what
/// the server may transcode to). The token travels only in the Authorization header — never in
/// URLs, exceptions or logs.
/// </summary>
public sealed class JellyfinClient : IJellyfinClient
{
    private const int PageSize = 200;
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan QuickConnectBudget = TimeSpan.FromMinutes(5);

    private static readonly string[] CredentialQueryParameters = ["apikey", "api_key", "token", "access_token"];
    private static readonly string[] SubtitleFormats = ["srt", "subrip", "ass", "ssa", "vtt", "webvtt"];

    private readonly HttpClient _network;
    private readonly HttpClient _discovery;
    private readonly string _deviceName;
    private readonly string _clientVersion;
    private readonly TimeSpan _requestTimeout;
    private readonly TimeSpan _quickConnectPollInterval;

    public JellyfinClient(
        HttpClient? http = null,
        HttpClient? discoveryHttp = null,
        string? deviceName = null,
        string? clientVersion = null,
        TimeSpan? requestTimeout = null,
        TimeSpan? quickConnectPollInterval = null)
    {
        _network = http ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        _discovery = discoveryHttp ?? http ?? new HttpClient();
        _deviceName = string.IsNullOrWhiteSpace(deviceName) ? Environment.MachineName : deviceName;
        _clientVersion = string.IsNullOrWhiteSpace(clientVersion) ? "1.0" : clientVersion;
        _requestTimeout = requestTimeout ?? DefaultRequestTimeout;
        _quickConnectPollInterval = quickConnectPollInterval ?? TimeSpan.FromSeconds(2);
    }

    // ---- discovery & sign-in -------------------------------------------------------------

    public async Task<JellyfinServerInfo> DiscoverServerAsync(string address, CancellationToken ct = default)
    {
        var typed = ServerUrl(address);
        var (info, finalUri) = await RequestAsync(
            _discovery, Endpoint(typed, "System/Info/Public"), authorization: null, body: null, ct)
            .ConfigureAwait(false);
        if (!SupportedVersion(GetString(info, "Version")))
        {
            throw new JellyfinUnsupportedVersionException();
        }

        var path = finalUri.AbsolutePath;
        var basePath = path.EndsWith("System/Info/Public", StringComparison.Ordinal)
            ? path[..^"System/Info/Public".Length]
            : "/";
        var baseUri = new UriBuilder(finalUri) { Path = basePath.Length == 0 ? "/" : basePath, Query = string.Empty, Fragment = string.Empty }.Uri;
        var url = baseUri.AbsoluteUri.TrimEnd('/');
        var name = GetString(info, "ServerName");
        return new JellyfinServerInfo(string.IsNullOrWhiteSpace(name) ? baseUri.Host : name, url);
    }

    public async Task<(JellyfinServerInfo Server, JellyfinSession Session, IReadOnlyList<JellyfinItem> Libraries)> ConnectAsync(
        string address, string username, string password, CancellationToken ct = default)
    {
        var server = await DiscoverServerAsync(address, ct).ConfigureAwait(false);
        var session = await SignInAsync(server, username.Trim(), password, Guid.NewGuid().ToString(), ct)
            .ConfigureAwait(false);
        var libraries = await GetLibrariesAsync(server.Url, session, ct).ConfigureAwait(false);
        return (server, session, libraries);
    }

    public async Task<(JellyfinServerInfo Server, JellyfinSession Session, IReadOnlyList<JellyfinItem> Libraries)> ConnectWithCodeAsync(
        string address, Action<string> onCode, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(onCode);
        var server = await DiscoverServerAsync(address, ct).ConfigureAwait(false);
        var deviceId = Guid.NewGuid().ToString();
        string code;
        string secret;
        try
        {
            var initiated = await RequestJsonAsync(
                Endpoint(ServerUrl(server.Url), "QuickConnect/Initiate"),
                AuthHeaderOf(null, deviceId), new JsonObject(), ct).ConfigureAwait(false);
            code = initiated.GetProperty("Code").GetString() ?? throw new IOException("Invalid Jellyfin response");
            secret = initiated.GetProperty("Secret").GetString() ?? throw new IOException("Invalid Jellyfin response");
        }
        catch (JellyfinFailureException ex) when (ex.Status == 401)
        {
            throw new JellyfinQuickConnectDisabledException();
        }

        onCode(code);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(QuickConnectBudget);
        JellyfinSession? session = null;
        while (session is null)
        {
            ct.ThrowIfCancellationRequested();
            if (timeout.IsCancellationRequested)
            {
                throw new JellyfinQuickConnectExpiredException();
            }

            session = await FinishQuickConnectAsync(server, secret, deviceId, timeout.Token).ConfigureAwait(false);
            if (session is null)
            {
                await Task.Delay(_quickConnectPollInterval, timeout.Token).ConfigureAwait(false);
            }
        }

        var libraries = await GetLibrariesAsync(server.Url, session, ct).ConfigureAwait(false);
        return (server, session, libraries);
    }

    public Task SignOutAsync(string serverUrl, JellyfinSession session, CancellationToken ct = default) =>
        RequestUnitAsync(Endpoint(ServerUrl(serverUrl), "Sessions/Logout"), AuthorizationHeader(session), new JsonObject(), ct);

    private async Task<JellyfinSession> SignInAsync(
        JellyfinServerInfo server, string username, string password, string deviceId, CancellationToken ct)
    {
        var body = new JsonObject { ["Username"] = username, ["Pw"] = password };
        var result = await RequestJsonAsync(
            Endpoint(ServerUrl(server.Url), "Users/AuthenticateByName"), AuthHeaderOf(null, deviceId), body, ct)
            .ConfigureAwait(false);
        return SessionFromAuthResult(result, deviceId);
    }

    private async Task<JellyfinSession?> FinishQuickConnectAsync(
        JellyfinServerInfo server, string secret, string deviceId, CancellationToken ct)
    {
        var ready = await RequestJsonAsync(
            Endpoint(ServerUrl(server.Url), "QuickConnect/Connect", [("secret", secret)]),
            AuthHeaderOf(null, deviceId), body: null, ct).ConfigureAwait(false);
        if (!ready.TryGetProperty("Authenticated", out var authenticated) || !authenticated.GetBoolean())
        {
            return null;
        }

        var body = new JsonObject { ["Secret"] = secret };
        var result = await RequestJsonAsync(
            Endpoint(ServerUrl(server.Url), "Users/AuthenticateWithQuickConnect"), AuthHeaderOf(null, deviceId), body, ct)
            .ConfigureAwait(false);
        return SessionFromAuthResult(result, deviceId);
    }

    private static JellyfinSession SessionFromAuthResult(JsonElement result, string deviceId) =>
        new(
            result.GetProperty("User").GetProperty("Id").GetString() ?? throw new IOException("Invalid Jellyfin response"),
            result.GetProperty("AccessToken").GetString() ?? throw new IOException("Invalid Jellyfin response"),
            deviceId);

    // ---- browsing ------------------------------------------------------------------------

    public Task<IReadOnlyList<JellyfinItem>> GetLibrariesAsync(
        string serverUrl, JellyfinSession session, CancellationToken ct = default) =>
        PageAsync(ServerUrl(serverUrl), "UserViews", session, [], ct);

    public Task<IReadOnlyList<JellyfinItem>> GetChildrenAsync(
        string serverUrl, JellyfinSession session, string? parentId, CancellationToken ct = default) =>
        parentId is null
            ? GetLibrariesAsync(serverUrl, session, ct)
            : PagesAsync(ServerUrl(serverUrl), "Items", session,
                [("ParentId", parentId), ("EnableUserData", "true"), ("Fields", "DateCreated")], ct);

    public Task<IReadOnlyList<JellyfinItem>> GetItemsAsync(
        string serverUrl, JellyfinSession session, string parentId, string kind, CancellationToken ct = default) =>
        PagesAsync(ServerUrl(serverUrl), "Items", session,
            [("ParentId", parentId), ("Recursive", "true"), ("IncludeItemTypes", kind),
             ("Fields", "Overview,ProviderIds,DateCreated")], ct);

    public Task<IReadOnlyList<JellyfinItem>> GetSeasonsAsync(
        string serverUrl, JellyfinSession session, string seriesId, CancellationToken ct = default) =>
        PageAsync(ServerUrl(serverUrl), $"Shows/{EscapeSegment(seriesId)}/Seasons", session, [], ct);

    public Task<IReadOnlyList<JellyfinItem>> GetEpisodesAsync(
        string serverUrl, JellyfinSession session, string seriesId, CancellationToken ct = default) =>
        PagesAsync(ServerUrl(serverUrl), $"Shows/{EscapeSegment(seriesId)}/Episodes", session,
            [("Fields", "Overview,ProviderIds")], ct);

    private async Task<IReadOnlyList<JellyfinItem>> PageAsync(
        Uri baseUrl, string path, JellyfinSession session, IReadOnlyList<(string, string)> query, CancellationToken ct)
    {
        var fullQuery = query.Concat([("UserId", session.UserId)]).ToList();
        var page = await FetchPageAsync(baseUrl, path, session, fullQuery, ct).ConfigureAwait(false);
        return page.Items;
    }

    private async Task<IReadOnlyList<JellyfinItem>> PagesAsync(
        Uri baseUrl, string path, JellyfinSession session, IReadOnlyList<(string, string)> query, CancellationToken ct)
    {
        var result = new Dictionary<string, JellyfinItem>(StringComparer.Ordinal);
        var offset = 0;
        while (true)
        {
            var pagedQuery = new List<(string, string)> { ("SortBy", "SortName,Id") };
            pagedQuery.AddRange(query);
            pagedQuery.Add(("UserId", session.UserId));
            pagedQuery.Add(("StartIndex", offset.ToString(CultureInfo.InvariantCulture)));
            pagedQuery.Add(("Limit", PageSize.ToString(CultureInfo.InvariantCulture)));
            pagedQuery.Add(("EnableTotalRecordCount", "true"));
            var page = await FetchPageAsync(baseUrl, path, session, pagedQuery, ct).ConfigureAwait(false);
            if (page.Items.Count == 0)
            {
                if (offset < page.Total)
                {
                    throw new IOException("Incomplete Jellyfin catalog");
                }

                break;
            }

            foreach (var item in page.Items)
            {
                result[item.Id] = item;
            }

            offset += page.Items.Count;
            if (offset >= page.Total)
            {
                break;
            }

            if (result.Count < offset)
            {
                throw new IOException("Repeated Jellyfin catalog entries");
            }
        }

        return result.Values.ToList();
    }

    private async Task<(IReadOnlyList<JellyfinItem> Items, int Total)> FetchPageAsync(
        Uri baseUrl, string path, JellyfinSession session, IReadOnlyList<(string, string)> query, CancellationToken ct)
    {
        var doc = await RequestJsonAsync(Endpoint(baseUrl, path, query), AuthorizationHeader(session), body: null, ct)
            .ConfigureAwait(false);
        var items = new List<JellyfinItem>();
        if (doc.TryGetProperty("Items", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var element in array.EnumerateArray())
            {
                items.Add(ReadItem(element));
            }
        }

        var total = doc.TryGetProperty("TotalRecordCount", out var totalElement) && totalElement.TryGetInt32(out var t)
            ? t
            : items.Count;
        return (items, total);
    }

    // ---- playback --------------------------------------------------------------------------

    public async Task<JellyfinPlayback> GetPlaybackAsync(
        string serverUrl, JellyfinSession session, string itemId,
        bool audio = false, bool transcode = false, string? mediaSourceId = null, CancellationToken ct = default)
    {
        var baseUrl = ServerUrl(serverUrl);
        var query = new List<(string, string)>
        {
            ("UserId", session.UserId),
            ("IsPlayback", "true"),
            ("AutoOpenLiveStream", "false"),
        };
        if (mediaSourceId is not null)
        {
            query.Add(("MediaSourceId", mediaSourceId));
        }

        if (transcode)
        {
            query.Add(("EnableDirectPlay", "false"));
            query.Add(("EnableDirectStream", "false"));
            query.Add(("AllowVideoStreamCopy", "false"));
            query.Add(("AllowAudioStreamCopy", "false"));
        }

        var body = new JsonObject { ["DeviceProfile"] = DeviceProfile() };
        var info = await RequestJsonAsync(
            Endpoint(baseUrl, $"Items/{EscapeSegment(itemId)}/PlaybackInfo", query),
            AuthorizationHeader(session), body, ct).ConfigureAwait(false);
        return ReadPlayback(baseUrl, itemId, info, audio);
    }

    public async Task<(string Url, bool OwnServer)> ResolveDirectTargetAsync(
        string serverUrl, JellyfinSession session, string url, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address))
        {
            return (url, true);
        }

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.TryAddWithoutValidation("Range", "bytes=0-0");
            request.Headers.TryAddWithoutValidation("Authorization", AuthorizationHeader(session));
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_requestTimeout);
            using var response = await _network.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                var location = response.Headers.Location;
                if (location is null)
                {
                    return (url, true);
                }

                var target = new Uri(address, location);
                var sameServer = target.Scheme == address.Scheme
                    && string.Equals(target.Host, address.Host, StringComparison.OrdinalIgnoreCase)
                    && target.Port == address.Port;
                return sameServer ? (url, true) : (target.AbsoluteUri, false);
            }

            return (url, true);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TimeoutException)
        {
            return (url, true);
        }
    }

    public string AuthorizationHeader(JellyfinSession session) => AuthHeaderOf(session.AccessToken, session.DeviceId);

    public string? GetImageUrl(string serverUrl, string itemId, string kind, string? tag) =>
        tag is null ? null : Endpoint(ServerUrl(serverUrl), $"Items/{EscapeSegment(itemId)}/Images/{EscapeSegment(kind)}", [("tag", tag)]).AbsoluteUri;

    // ---- progress reporting ------------------------------------------------------------------

    public async Task ReportPlaybackAsync(
        string serverUrl, JellyfinSession session, string itemId, JellyfinProgressEvent progress, CancellationToken ct = default)
    {
        var path = progress.Kind switch
        {
            JellyfinProgressKind.Start => "Sessions/Playing",
            JellyfinProgressKind.Progress => "Sessions/Playing/Progress",
            _ => "Sessions/Playing/Stopped",
        };
        var body = new JsonObject
        {
            ["ItemId"] = itemId,
            ["PositionTicks"] = progress.PositionMs * 10_000L,
            ["MediaSourceId"] = progress.MediaSourceId,
            ["PlaySessionId"] = progress.PlaySessionId,
            ["PlayMethod"] = progress.Transcode ? "Transcode" : "DirectPlay",
            ["IsPaused"] = progress.Paused,
        };
        await RequestUnitAsync(Endpoint(ServerUrl(serverUrl), path), AuthorizationHeader(session), body, ct)
            .ConfigureAwait(false);
        if (progress.Watched)
        {
            var playedQuery = new List<(string, string)>
            {
                ("UserId", session.UserId),
                ("DatePlayed", DateTimeOffset.FromUnixTimeMilliseconds(progress.AtMs).ToString("O", CultureInfo.InvariantCulture)),
            };
            await RequestUnitAsync(
                Endpoint(ServerUrl(serverUrl), $"UserPlayedItems/{EscapeSegment(itemId)}", playedQuery),
                AuthorizationHeader(session), new JsonObject(), ct).ConfigureAwait(false);
        }
    }

    public async Task ReportOfflinePlaybackAsync(
        string serverUrl, JellyfinSession session, string itemId, JellyfinProgressEvent progress, CancellationToken ct = default)
    {
        var server = await GetUserDataAsync(serverUrl, session, itemId, ct).ConfigureAwait(false);
        if (!OfflinePlayWins(server?.LastPlayedAtMs, progress.AtMs))
        {
            return;
        }

        var body = new JsonObject
        {
            ["PlaybackPositionTicks"] = progress.Watched ? 0L : progress.PositionMs * 10_000L,
            ["LastPlayedDate"] = DateTimeOffset.FromUnixTimeMilliseconds(progress.AtMs).ToString("O", CultureInfo.InvariantCulture),
            ["Played"] = progress.Watched || server?.Played == true,
        };
        await RequestUnitAsync(
            Endpoint(ServerUrl(serverUrl), $"UserItems/{EscapeSegment(itemId)}/UserData", [("UserId", session.UserId)]),
            AuthorizationHeader(session), body, ct).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<JellyfinItem>> GetWatchedItemsAsync(
        string serverUrl, JellyfinSession session, string kinds, string filter, CancellationToken ct = default) =>
        PagesAsync(ServerUrl(serverUrl), "Items", session,
            [("Recursive", "true"), ("IncludeItemTypes", kinds), ("Filters", filter), ("EnableUserData", "true")], ct);

    public async Task<JellyfinUserData?> GetUserDataAsync(
        string serverUrl, JellyfinSession session, string itemId, CancellationToken ct = default)
    {
        var doc = await RequestJsonAsync(
            Endpoint(ServerUrl(serverUrl), $"UserItems/{EscapeSegment(itemId)}/UserData", [("UserId", session.UserId)]),
            AuthorizationHeader(session), body: null, ct).ConfigureAwait(false);
        return ReadUserData(doc);
    }

    public async Task<IReadOnlyList<JellyfinMediaSegment>> GetSegmentsAsync(
        string serverUrl, JellyfinSession session, string itemId, CancellationToken ct = default)
    {
        try
        {
            var doc = await RequestJsonAsync(
                Endpoint(ServerUrl(serverUrl), $"MediaSegments/{EscapeSegment(itemId)}"),
                AuthorizationHeader(session), body: null, ct).ConfigureAwait(false);
            var segments = new List<JellyfinMediaSegment>();
            if (doc.TryGetProperty("Items", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in array.EnumerateArray())
                {
                    var kind = GetString(part, "Type") switch
                    {
                        "Intro" => JellyfinSegmentKind.Intro,
                        "Outro" => JellyfinSegmentKind.Credits,
                        "Recap" => JellyfinSegmentKind.Recap,
                        "Preview" => JellyfinSegmentKind.Preview,
                        _ => (JellyfinSegmentKind?)null,
                    };
                    var start = GetInt64(part, "StartTicks");
                    var end = GetInt64(part, "EndTicks");
                    if (kind is { } segmentKind && start is >= 0 && end is { } endTicks && endTicks > start.Value)
                    {
                        segments.Add(new JellyfinMediaSegment(segmentKind, start.Value / 10_000L, endTicks / 10_000L));
                    }
                }
            }

            return segments;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is JellyfinFailureException or IOException)
        {
            return [];
        }
    }

    /// <summary>An offline play is sent only when it is newer than the last play the server knows of.</summary>
    internal static bool OfflinePlayWins(long? serverLastPlayedAtMs, long playedAtMs) =>
        (serverLastPlayedAtMs ?? 0L) < playedAtMs;

    internal static bool SupportedVersion(string? version)
    {
        var parts = version?.Split('.') ?? [];
        if (parts.Length == 0 || !int.TryParse(parts[0], out var major))
        {
            return false;
        }

        return major > 10
            || (major == 10 && parts.Length > 1 && int.TryParse(parts[1], out var minor) && minor >= 10);
    }

    // ---- transport ---------------------------------------------------------------------------

    private async Task<JsonElement> RequestJsonAsync(Uri url, string? authorization, JsonObject? body, CancellationToken ct)
    {
        var (doc, _) = await RequestAsync(_network, url, authorization, body, ct).ConfigureAwait(false);
        return doc;
    }

    private async Task RequestUnitAsync(Uri url, string? authorization, JsonObject? body, CancellationToken ct)
    {
        _ = await RequestAsync(_network, url, authorization, body, ct).ConfigureAwait(false);
    }

    private async Task<(JsonElement Json, Uri FinalUri)> RequestAsync(
        HttpClient client, Uri url, string? authorization, JsonObject? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, url);
        request.Headers.TryAddWithoutValidation("Authorization", authorization ?? AuthHeaderOf(null, null));
        if (body is not null)
        {
            request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_requestTimeout);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The Jellyfin server did not answer in time.");
        }
        catch (HttpRequestException ex)
        {
            throw new IOException($"Jellyfin connection failed: {ex.GetType().Name}: {ex.Message}", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                throw new JellyfinFailureException((int)response.StatusCode);
            }

            var text = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            var finalUri = response.RequestMessage?.RequestUri ?? url;
            if (string.IsNullOrWhiteSpace(text))
            {
                // 204 No Content answers (logout, progress reports) carry no body to parse.
                using var empty = JsonDocument.Parse("{}");
                return (empty.RootElement.Clone(), finalUri);
            }

            try
            {
                using var parsed = JsonDocument.Parse(text);
                return (parsed.RootElement.Clone(), finalUri);
            }
            catch (JsonException)
            {
                throw new IOException("Invalid Jellyfin response");
            }
        }
    }

    private string AuthHeaderOf(string? token, string? deviceId)
    {
        var id = string.IsNullOrWhiteSpace(deviceId) ? Guid.NewGuid().ToString() : deviceId;
        var header = $"MediaBrowser Client=\"OwnTV\", Device=\"{Escape(_deviceName)}\", DeviceId=\"{Escape(id)}\", Version=\"{Escape(_clientVersion)}\"";
        return token is null ? header : header + $", Token=\"{Escape(token)}\"";
    }

    private static string Escape(string value) => Uri.EscapeDataString(value);

    private static Uri ServerUrl(string address)
    {
        var trimmed = address.Trim();
        var candidate = trimmed.Contains("://") ? trimmed : "http://" + trimmed;
        if (!Uri.TryCreate(candidate, UriKind.Absolute, out var url)
            || !string.IsNullOrEmpty(url.UserInfo)
            || !string.IsNullOrEmpty(url.Query)
            || !string.IsNullOrEmpty(url.Fragment))
        {
            throw new ArgumentException("Invalid Jellyfin server address", nameof(address));
        }

        return url;
    }

    private static Uri Endpoint(Uri baseUrl, string path, IReadOnlyList<(string, string)>? query = null)
    {
        var builder = new UriBuilder(baseUrl)
        {
            Path = baseUrl.AbsolutePath.TrimEnd('/') + "/" + path,
            Query = string.Empty,
            Fragment = string.Empty,
        };
        if (query is { Count: > 0 })
        {
            builder.Query = string.Join("&", query.Select(pair =>
                $"{Uri.EscapeDataString(pair.Item1)}={Uri.EscapeDataString(pair.Item2)}"));
        }

        return builder.Uri;
    }

    private static string EscapeSegment(string segment) => Uri.EscapeDataString(segment);

    // ---- JSON readers (Core readJellyfinItem / readJellyfinPlayback ports) ---------------------

    private static JellyfinItem ReadItem(JsonElement item)
    {
        string? Scalar(string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : item.TryGetProperty(name, out var number) && number.ValueKind == JsonValueKind.Number
                ? number.GetRawText()
                : null;

        string? ImageTag(string key) =>
            item.TryGetProperty("ImageTags", out var tags)
            && tags.ValueKind == JsonValueKind.Object
            && tags.TryGetProperty(key, out var tag)
                ? tag.GetString()
                : null;

        string? Backdrop() =>
            item.TryGetProperty("BackdropImageTags", out var tags)
            && tags.ValueKind == JsonValueKind.Array
            && tags.GetArrayLength() > 0
                ? tags[0].GetString()
                : null;

        var tmdb = item.TryGetProperty("ProviderIds", out var providers)
            && providers.ValueKind == JsonValueKind.Object
            && providers.TryGetProperty("Tmdb", out var tmdbValue)
            && int.TryParse(tmdbValue.GetString(), out var tmdbId)
            && tmdbId > 0
                ? tmdbId
                : (int?)null;

        int? TicksToSecs(string name) =>
            item.TryGetProperty(name, out var value) && value.TryGetInt64(out var ticks)
                ? (int)(ticks / 10_000_000L)
                : null;

        return new JellyfinItem(
            Id: Scalar("Id") ?? throw new IOException("Invalid Jellyfin response"),
            Name: Scalar("Name") ?? string.Empty,
            Type: Scalar("Type"),
            CollectionType: Scalar("CollectionType"),
            Overview: Scalar("Overview"),
            Year: int.TryParse(Scalar("ProductionYear"), out var year) ? year : null,
            Rating: double.TryParse(Scalar("CommunityRating"), NumberStyles.Float, CultureInfo.InvariantCulture, out var rating) ? rating : null,
            DurationSecs: TicksToSecs("RunTimeTicks"),
            AddedAtMs: ParseDate(Scalar("DateCreated")),
            AirDateMs: ParseDate(Scalar("PremiereDate")),
            Index: int.TryParse(Scalar("IndexNumber"), out var index) ? index : null,
            ParentIndex: int.TryParse(Scalar("ParentIndexNumber"), out var parentIndex) ? parentIndex : null,
            SeriesId: Scalar("SeriesId"),
            PrimaryTag: ImageTag("Primary"),
            BackdropTag: Backdrop(),
            TmdbId: tmdb,
            UserData: item.TryGetProperty("UserData", out var userData) && userData.ValueKind == JsonValueKind.Object
                ? ReadUserData(userData)
                : null,
            Artist: Scalar("AlbumArtist"),
            Album: Scalar("Album"),
            AlbumId: Scalar("AlbumId"),
            AlbumArtTag: Scalar("AlbumPrimaryImageTag"),
            IsFolder: item.TryGetProperty("IsFolder", out var folder) && folder.ValueKind == JsonValueKind.True,
            MediaType: Scalar("MediaType"));
    }

    private static JellyfinUserData? ReadUserData(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var ticks = data.TryGetProperty("PlaybackPositionTicks", out var value) && value.TryGetInt64(out var parsed)
            ? Math.Max(0, parsed)
            : 0L;
        return new JellyfinUserData(
            ticks / 10_000L,
            data.TryGetProperty("Played", out var played) && played.ValueKind == JsonValueKind.True,
            ParseDate(GetString(data, "LastPlayedDate")));
    }

    private static JellyfinPlayback ReadPlayback(Uri baseUrl, string itemId, JsonElement info, bool audio)
    {
        var sources = new List<JsonElement>();
        if (info.TryGetProperty("MediaSources", out var array) && array.ValueKind == JsonValueKind.Array)
        {
            foreach (var source in array.EnumerateArray())
            {
                if (!string.IsNullOrWhiteSpace(GetString(source, "Id"))
                    && !(source.TryGetProperty("RequiresOpening", out var requires) && requires.ValueKind == JsonValueKind.True))
                {
                    sources.Add(source);
                }
            }
        }

        var media = sources.FirstOrDefault(source => GetBool(source, "SupportsDirectPlay"));
        if (media.ValueKind == JsonValueKind.Undefined)
        {
            media = sources.FirstOrDefault(source =>
                GetBool(source, "SupportsDirectStream") || GetBool(source, "SupportsTranscoding"));
        }

        if (media.ValueKind == JsonValueKind.Undefined)
        {
            throw new IOException("Jellyfin returned no playable media source");
        }

        var sourceId = GetString(media, "Id") ?? throw new IOException("Invalid Jellyfin response");
        string? direct = null;
        if (GetBool(media, "SupportsDirectPlay"))
        {
            direct = Endpoint(baseUrl, $"{(audio ? "Audio" : "Videos")}/{EscapeSegment(itemId)}/stream",
                [("Static", "true"), ("MediaSourceId", sourceId)]).AbsoluteUri;
        }

        var transcode = GetString(media, "TranscodingUrl") is { } rawTranscode
            ? MediaUrl(baseUrl, rawTranscode)
            : null;
        if (direct is null && transcode is null)
        {
            throw new IOException("Jellyfin returned no playable URL");
        }

        var subtitles = new List<JellyfinSubtitle>();
        if (media.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
        {
            foreach (var track in streams.EnumerateArray())
            {
                if (GetString(track, "Type") != "Subtitle"
                    || !GetBool(track, "IsExternal")
                    || !GetBool(track, "IsTextSubtitleStream"))
                {
                    continue;
                }

                var index = track.TryGetProperty("Index", out var indexValue) && indexValue.TryGetInt32(out var i) && i >= 0
                    ? i
                    : -1;
                var deliveryUrl = GetString(track, "DeliveryUrl");
                var format = GetString(track, "Codec");
                if (index < 0 || deliveryUrl is null || format is null || !SubtitleFormats.Contains(format))
                {
                    continue;
                }

                var language = GetString(track, "Language");
                subtitles.Add(new JellyfinSubtitle(
                    MediaUrl(baseUrl, deliveryUrl),
                    index,
                    GetString(track, "DisplayTitle") ?? language ?? string.Empty,
                    language,
                    format));
            }
        }

        return new JellyfinPlayback(direct, transcode, GetString(info, "PlaySessionId"), sourceId, subtitles);
    }

    /// <summary>
    /// Resolves a server-supplied media URL under the server root, refusing other hosts and
    /// stripping credential query parameters (Core <c>jellyfinMediaUrl</c>).
    /// </summary>
    private static string MediaUrl(Uri baseUrl, string raw)
    {
        var prefix = baseUrl.AbsolutePath.TrimEnd('/');
        var serverRoot = new UriBuilder(baseUrl) { Path = prefix + "/", Query = string.Empty, Fragment = string.Empty }.Uri;
        var relative = raw.StartsWith('/') && !raw.StartsWith("//", StringComparison.Ordinal)
            && (prefix.Length == 0 || !raw.StartsWith(prefix + "/", StringComparison.Ordinal))
                ? raw[1..]
                : raw;
        if (!Uri.TryCreate(serverRoot, relative, out var url)
            || url.Scheme != baseUrl.Scheme
            || !string.Equals(url.Host, baseUrl.Host, StringComparison.OrdinalIgnoreCase)
            || url.Port != baseUrl.Port
            || !string.IsNullOrEmpty(url.UserInfo)
            || !url.AbsolutePath.StartsWith(prefix + "/", StringComparison.Ordinal))
        {
            throw new IOException("Invalid Jellyfin media URL");
        }

        var builder = new UriBuilder(url) { Fragment = string.Empty };
        var kept = url.Query.TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(pair =>
            {
                var key = pair.Split('=', 2)[0];
                return !CredentialQueryParameters.Contains(Uri.UnescapeDataString(key).ToLowerInvariant());
            })
            .ToArray();
        builder.Query = string.Join("&", kept);
        return builder.Uri.AbsoluteUri;
    }

    private static JsonObject DeviceProfile()
    {
        // mpv opens almost any container/codec, so the lists are wide (Core jellyfinDeviceProfile,
        // without the Android hardware-codec restriction).
        const string videoContainers = "mkv,mp4,m4v,mov,ts,mpegts,m2ts,mpg,mpeg,vob,webm,avi,wmv,asf,flv,3gp,ogv";
        const string videoCodecs = "h264,hevc,av1,vp9,vp8,mpeg2video,mpeg4";
        const string audioCodecs = "aac,mp3,mp2,flac,alac,opus,vorbis,pcm_s16le,pcm_s24le,pcm_s16be,ac3,eac3,dts,truehd,wmav2,wmapro,ape,wavpack";
        return new JsonObject
        {
            ["MaxStreamingBitrate"] = 140_000_000,
            ["MaxStaticBitrate"] = 140_000_000,
            ["DirectPlayProfiles"] = new JsonArray
            {
                new JsonObject
                {
                    ["Type"] = "Video",
                    ["Container"] = videoContainers,
                    ["VideoCodec"] = videoCodecs,
                    ["AudioCodec"] = audioCodecs,
                },
                new JsonObject
                {
                    ["Type"] = "Audio",
                    ["Container"] = "mp3,m4a,m4b,aac,flac,ogg,oga,opus,wav,aiff,wma,mka,ape,wv",
                    ["AudioCodec"] = audioCodecs,
                },
            },
            ["TranscodingProfiles"] = new JsonArray
            {
                new JsonObject
                {
                    ["Type"] = "Video",
                    ["Context"] = "Streaming",
                    ["Protocol"] = "hls",
                    ["Container"] = "ts",
                    ["VideoCodec"] = "h264",
                    ["AudioCodec"] = "aac",
                },
                new JsonObject
                {
                    ["Type"] = "Audio",
                    ["Context"] = "Streaming",
                    ["Protocol"] = "http",
                    ["Container"] = "mp3",
                    ["AudioCodec"] = "mp3",
                },
            },
            ["SubtitleProfiles"] = new JsonArray
            {
                External("srt"), External("ass"), External("ssa"), External("vtt"),
                Embed("srt"), Embed("subrip"), Embed("ass"), Embed("ssa"), Embed("vtt"), Embed("webvtt"),
                Embed("mov_text"), Embed("pgssub"), Embed("dvdsub"), Embed("dvbsub"),
            },
        };

        static JsonObject External(string format) => new() { ["Format"] = format, ["Method"] = "External" };
        static JsonObject Embed(string format) => new() { ["Format"] = format, ["Method"] = "Embed" };
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static long? GetInt64(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out var parsed) ? parsed : null;

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static long? ParseDate(string? value) =>
        value is not null
        && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed.ToUnixTimeMilliseconds()
            : null;
}
