using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OwnTV.Application;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Core.Sports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Player.Mpv;
using Border = System.Windows.Controls.Border;
using Button = System.Windows.Controls.Button;
using Channel = OwnTV.Core.Domain.Channel;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using ListBox = System.Windows.Controls.ListBox;
using Panel = System.Windows.Controls.Panel;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Sports hub, game pages and four independent mpv tiles, all over public ESPN data.</summary>
public partial class SportsView : UserControl
{
    private readonly AppServices _services;
    private readonly IDisposable _demand;
    private readonly List<AlertRow> _alerts = [];
    private DateOnly _month = DateOnly.FromDateTime(DateTime.Today);
    private Match? _match;
    private MatchSummary? _summary;
    private IReadOnlyList<WatchOption> _watchOptions = Array.Empty<WatchOption>();
    private IReadOnlyList<FollowedTeam> _teams = Array.Empty<FollowedTeam>();
    private MultiviewTile[] _tiles = [];
    private Panel _activePanel = null!;
    private static TranslationSource T => TranslationSource.Instance;

    public SportsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        _demand = services.Sports.Activate(SportsDemand.Hub);
        _services.Sports.Changed += OnSportsChanged;
        _services.SportsNotifier.Alerted += OnAlerted;
        ShowPanel(HubPanel, HubTab);
    }

    public event EventHandler? SettingsRequested;
    public event EventHandler<Channel>? ChannelRequested;

    public Task CloseAsync() => StopMultiviewAsync();

    public async Task RefreshAsync(bool force = false)
    {
        StatusText.Text = T.Get("Sports.Loading");
        try
        {
            await _services.Sports.RefreshAsync(force).ConfigureAwait(true);
            await LoadCurrentPanelAsync().ConfigureAwait(true);
            StatusText.Text = _services.Sports.Status.Error ?? FormatUpdated(_services.Sports.Status.UpdatedAtMs);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    public async Task OpenMatchAsync(Match match)
    {
        _match = match;
        _summary = null;
        ShowPanel(GamePanel, HubTab);
        await LoadGameAsync().ConfigureAwait(true);
    }

    private string FormatUpdated(long? ms) => ms.HasValue
        ? T.Get("Sports.Updated", DateTimeOffset.FromUnixTimeMilliseconds(ms.Value).LocalDateTime
            .ToString("HH:mm:ss", CultureInfo.CurrentCulture))
        : T.Get("Sports.NotUpdated");

    private void ShowPanel(Panel panel, Button tab)
    {
        _activePanel = panel;
        HubPanel.Visibility = panel == HubPanel ? Visibility.Visible : Visibility.Collapsed;
        CalendarPanel.Visibility = panel == CalendarPanel ? Visibility.Visible : Visibility.Collapsed;
        LeaguesPanel.Visibility = panel == LeaguesPanel ? Visibility.Visible : Visibility.Collapsed;
        TeamsPanel.Visibility = panel == TeamsPanel ? Visibility.Visible : Visibility.Collapsed;
        AlertsPanel.Visibility = panel == AlertsPanel ? Visibility.Visible : Visibility.Collapsed;
        GamePanel.Visibility = panel == GamePanel ? Visibility.Visible : Visibility.Collapsed;
        MultiviewPanel.Visibility = panel == MultiviewPanel ? Visibility.Visible : Visibility.Collapsed;
        SetTab(HubTab, tab == HubTab);
        SetTab(CalendarTab, tab == CalendarTab);
        SetTab(LeaguesTab, tab == LeaguesTab);
        SetTab(TeamsTab, tab == TeamsTab);
        SetTab(AlertsTab, tab == AlertsTab);
    }

    private void SetTab(Button button, bool active) => button.Style =
        (Style)FindResource(active ? "BrandButton" : "OverlayButton");

    private async Task LoadCurrentPanelAsync()
    {
        if (_activePanel == HubPanel)
        {
            await LoadHubAsync().ConfigureAwait(true);
        }
        else if (_activePanel == CalendarPanel)
        {
            await LoadCalendarAsync().ConfigureAwait(true);
        }
        else if (_activePanel == LeaguesPanel)
        {
            await LoadLeaguesAsync().ConfigureAwait(true);
        }
        else if (_activePanel == TeamsPanel)
        {
            RenderTeams();
        }
        else if (_activePanel == AlertsPanel)
        {
            RenderAlerts();
        }
        else if (_activePanel == GamePanel && _match is not null)
        {
            await LoadGameAsync().ConfigureAwait(true);
        }
    }

    private Task LoadHubAsync()
    {
        MatchesList.ItemsSource = _services.Sports.HubMatches()
            .Select(match => new MatchRow(match))
            .ToArray();
        return Task.CompletedTask;
    }

    private async Task LoadCalendarAsync()
    {
        MonthText.Text = _month.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
        var matches = await _services.Sports.CalendarAsync(_month).ConfigureAwait(true);
        CalendarList.ItemsSource = matches.Select(match => new MatchRow(match)).ToArray();
    }

    private async Task LoadLeaguesAsync()
    {
        var followed = _services.Sports.Config.FollowedLeagues()
            .ToHashSet(StringComparer.Ordinal);
        var cards = await _services.Sports.LeagueCardsAsync().ConfigureAwait(true);
        LeagueList.ItemsSource = cards.Select(card => new LeagueRow(
            card,
            card.League.Name,
            card.Next is not null
                ? T.Get("Sports.LeagueNext", card.League.Name, When(card.Next))
                : card.Leader is not null
                    ? T.Get("Sports.LeagueLeader", card.Leader.DisplayName)
                    : card.League.Country ?? string.Empty,
            followed.Contains(card.League.Key)
                ? T.Get("Sports.Unfollow")
                : T.Get("Sports.Follow"))).ToArray();
    }

    private void RenderTeams()
    {
        var followed = _services.Sports.Config.Teams.Select(team => team.Key)
            .ToHashSet(StringComparer.Ordinal);
        TeamList.ItemsSource = _teams.Select(team => new TeamRow(
            team,
            team.Name,
            team.LeagueName ?? string.Empty,
            followed.Contains(team.Key) ? T.Get("Sports.Unfollow") : T.Get("Sports.Follow"))).ToArray();
    }

    private void RenderAlerts() => AlertList.ItemsSource = _alerts.AsEnumerable().Reverse().ToArray();

    private async Task LoadGameAsync()
    {
        if (_match is null)
        {
            return;
        }

        GameTitle.Text = _match.LeagueName;
        GameScore.Text = string.Join("  ·  ", _match.Competitors.Select(competitor =>
            $"{competitor.Team.DisplayName} {competitor.Score?.Text ?? string.Empty}".Trim()));
        StatusText.Text = _match.StatusText;
        _summary = await _services.Sports.MatchAsync(_match).ConfigureAwait(true);
        _watchOptions = await _services.Sports.WatchOptionsAsync(_match).ConfigureAwait(true);
        StatsList.ItemsSource = _summary?.Stats.Select(stat => new StatRow(
            stat.Name, stat.Label, stat.Home ?? "–", stat.Away ?? "–")).ToArray()
            ?? Array.Empty<StatRow>();
        WatchList.ItemsSource = _watchOptions.Select(option => new WatchRow(
            option, option.Channel.Name, T.Get("Sports.Tier." + option.Tier))).ToArray();
        GameDetail.Text = BuildDetails(_summary);
        WatchButton.IsEnabled = _watchOptions.Count > 0;
        MultiviewButton.IsEnabled = _watchOptions.Count > 0;
    }

    private static string BuildDetails(MatchSummary? summary)
    {
        if (summary is null)
        {
            return string.Empty;
        }

        var lines = new List<string>();
        lines.AddRange(summary.Timeline.Select(item =>
            ($"{item.Minute ?? string.Empty} {T.Get("Sports.Event." + item.Kind)} " +
            (item.Players is { Count: > 0 } ? string.Join(", ", item.Players) : string.Empty)).Trim()));
        lines.AddRange(summary.Lineups.Select(lineup =>
            $"{lineup.TeamId} · {lineup.Formation ?? string.Empty}: " +
            string.Join(", ", (lineup.Starters ?? Array.Empty<LineupPlayer>())
                .Select(player => player.Name))));
        return string.Join(Environment.NewLine, lines.Where(line => line.Length > 0).Take(40));
    }

    private static string When(Match match) =>
        DateTimeOffset.FromUnixTimeMilliseconds(match.StartMs).LocalDateTime
            .ToString("ddd HH:mm", CultureInfo.CurrentCulture);

    private void OnSportsChanged(object? sender, EventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() => _ = LoadCurrentPanelAsync()));

    private void OnAlerted(object? sender, MatchAlert alert)
    {
        _alerts.Add(new AlertRow(
            DateTimeOffset.Now.LocalDateTime.ToString("HH:mm:ss", CultureInfo.CurrentCulture),
            T.Get("Sports.Alert." + alert.Kind) + ": " + alert.Match.LeagueName));
        if (_alerts.Count > 100)
        {
            _alerts.RemoveAt(0);
        }

        if (_activePanel == AlertsPanel)
        {
            RenderAlerts();
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await RefreshAsync(true);

    private void OnSettings(object sender, RoutedEventArgs e) => SettingsRequested?.Invoke(this, EventArgs.Empty);

    private async void OnHubTab(object sender, RoutedEventArgs e)
    {
        ShowPanel(HubPanel, HubTab);
        await LoadHubAsync();
    }

    private async void OnCalendarTab(object sender, RoutedEventArgs e)
    {
        ShowPanel(CalendarPanel, CalendarTab);
        await LoadCalendarAsync();
    }

    private async void OnLeaguesTab(object sender, RoutedEventArgs e)
    {
        ShowPanel(LeaguesPanel, LeaguesTab);
        await LoadLeaguesAsync();
    }

    private void OnTeamsTab(object sender, RoutedEventArgs e)
    {
        ShowPanel(TeamsPanel, TeamsTab);
        RenderTeams();
    }

    private void OnAlertsTab(object sender, RoutedEventArgs e)
    {
        ShowPanel(AlertsPanel, AlertsTab);
        RenderAlerts();
    }

    private async void OnPreviousMonth(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(-1);
        await LoadCalendarAsync();
    }

    private async void OnNextMonth(object sender, RoutedEventArgs e)
    {
        _month = _month.AddMonths(1);
        await LoadCalendarAsync();
    }

    private async void OnLeagueFollow(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: LeagueRow row })
        {
            return;
        }

        var config = _services.Sports.Config;
        var followed = config.FollowedLeagues().ToHashSet(StringComparer.Ordinal);
        if (!followed.Add(row.League.League.Key))
        {
            followed.Remove(row.League.League.Key);
        }

        await _services.Sports.SaveConfigAsync(config.With(
            leagues: followed.ToArray(),
            allSports: false));
    }

    private async void OnSearchTeams(object sender, RoutedEventArgs e)
    {
        var query = TeamQuery.Text.Trim();
        if (query.Length < 2)
        {
            StatusText.Text = T.Get("Sports.TeamSearchHint");
            return;
        }

        StatusText.Text = T.Get("Sports.Loading");
        try
        {
            _teams = await _services.Sports.SearchTeamsAsync(query).ConfigureAwait(true);
            RenderTeams();
            StatusText.Text = T.Get("Sports.TeamResults", _teams.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private async void OnTeamFollow(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: TeamRow row })
        {
            return;
        }

        var config = _services.Sports.Config;
        var teams = config.Teams.ToList();
        var existing = teams.FirstOrDefault(team => team.Key == row.Team.Key);
        if (existing is not null)
        {
            teams.Remove(existing);
        }
        else
        {
            teams.Add(row.Team);
        }

        await _services.Sports.SaveConfigAsync(config.With(teams: teams));
        RenderTeams();
    }

    private async void OnMatchDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: MatchRow row })
        {
            await OpenMatchAsync(row.Match);
        }
    }

    private async void OnMatchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && sender is ListBox { SelectedItem: MatchRow row })
        {
            await OpenMatchAsync(row.Match);
        }
    }

    private async void OnGameBack(object sender, RoutedEventArgs e)
    {
        await StopMultiviewAsync();
        ShowPanel(HubPanel, HubTab);
        await LoadHubAsync();
    }

    private void OnWatchDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is ListBox { SelectedItem: WatchRow row })
        {
            Watch(row.Option.Channel.Channel);
        }
    }

    private void OnWatchLive(object sender, RoutedEventArgs e)
    {
        var option = (WatchList.SelectedItem as WatchRow)?.Option ?? _watchOptions.FirstOrDefault();
        if (option is not null)
        {
            Watch(option.Channel.Channel);
        }
    }

    private void Watch(Channel? channel)
    {
        if (channel is null)
        {
            StatusText.Text = T.Get("Sports.NoFeed");
            return;
        }

        if (!string.IsNullOrWhiteSpace(channel.DrmScheme))
        {
            StatusText.Text = T.Get("Sports.DrmRefused");
            return;
        }

        ChannelRequested?.Invoke(this, channel);
    }

    private async void OnMultiview(object sender, RoutedEventArgs e) => await StartMultiviewAsync();

    private async void OnMultiviewBack(object sender, RoutedEventArgs e)
    {
        await StopMultiviewAsync();
        ShowPanel(GamePanel, HubTab);
    }

    private async Task StartMultiviewAsync()
    {
        var channels = new List<Channel>();
        var candidates = new List<Match>();
        if (_match is not null)
        {
            candidates.Add(_match);
        }
        candidates.AddRange(_services.Sports.HubMatches());
        foreach (var match in candidates.DistinctBy(match => match.Key))
        {
            var options = match == _match
                ? _watchOptions
                : await _services.Sports.WatchOptionsAsync(match).ConfigureAwait(true);
            foreach (var channel in options.Select(option => option.Channel.Channel)
                         .Where(channel => channel is not null)
                         .Select(channel => channel!))
            {
                if (!string.IsNullOrWhiteSpace(channel.DrmScheme))
                {
                    continue;
                }

                if (channels.All(item => item.Id != channel.Id))
                {
                    channels.Add(channel);
                }
            }

            if (channels.Count >= 4)
            {
                break;
            }
        }

        if (channels.Count == 0)
        {
            StatusText.Text = T.Get("Sports.NoFeed");
            return;
        }

        await StopMultiviewAsync();
        ShowPanel(MultiviewPanel, HubTab);
        _tiles = new[] { Slot0, Slot1, Slot2, Slot3 }.Select((border, index) =>
        {
            IPlaybackService player = new MpvPlayer(new PlayerDiagnostics());
            var host = new MpvHost(player);
            border.Child = host;
            var tile = new MultiviewTile(border, host, player, index < channels.Count ? channels[index] : null);
            host.HostCreated += (_, _) => _ = OpenTileAsync(tile);
            return tile;
        }).ToArray();
        MultiviewStatus.Text = T.Get("Sports.MultiviewHint", channels.Count);
    }

    private async Task OpenTileAsync(MultiviewTile tile)
    {
        if (tile.Opened || tile.Channel is null)
        {
            return;
        }

        tile.Opened = true;
        try
        {
            if (!tile.Host.HasClientArea)
            {
                tile.Opened = false;
                return;
            }

            if (!string.IsNullOrWhiteSpace(tile.Channel.DrmScheme))
            {
                MultiviewStatus.Text = T.Get("Sports.DrmRefused");
                return;
            }

            var resolved = await _services.PlaybackResolver
                .ResolveAsync(tile.Channel, CancellationToken.None).ConfigureAwait(true);
            await tile.Player.OpenAsync(
                new PlaybackRequest(
                    resolved.Url,
                    resolved.UserAgent,
                    resolved.Referer,
                    0,
                    tile.Channel.Name,
                    IsLive: true),
                CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            tile.Opened = false;
            MultiviewStatus.Text = T.Get("Common.Error", ex.Message);
        }
    }

    private async Task StopMultiviewAsync()
    {
        foreach (var tile in _tiles)
        {
            try
            {
                await tile.Player.StopAsync(CancellationToken.None).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                AppLogger.Log("Sports multiview stop failed", ex);
            }

            // Each tile owns a whole mpv instance (native handle + event loop): stopping
            // the file is not enough — dispose it or every multiview session leaks them.
            try
            {
                (tile.Player as IDisposable)?.Dispose();
            }
            catch (Exception ex)
            {
                AppLogger.Log("Sports multiview tile dispose failed", ex);
            }
        }

        _tiles = [];
    }

    public sealed record MatchRow(Match Match)
    {
        public string League => Match.LeagueName;
        public string When => When(Match);
        public string Title => string.Join(" · ", Match.Competitors.Select(
            competitor => competitor.Team.DisplayName));
        public string Status => Match.IsLive
            ? Match.Clock?.Display ?? Match.StatusText
            : Match.State == MatchState.PRE ? When(Match) : Match.StatusText;
    }

    public sealed record LeagueRow(LeagueCard League, string Name, string Detail, string Action);

    public sealed record TeamRow(FollowedTeam Team, string Name, string Detail, string Action);

    public sealed record AlertRow(string When, string Text);

    public sealed record StatRow(string Name, string Label, string Home, string Away);

    public sealed record WatchRow(WatchOption Option, string Name, string Tier);

    private sealed record MultiviewTile(Border Border, MpvHost Host, IPlaybackService Player, Channel? Channel)
    {
        public bool Opened { get; set; }
    }
}
