using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Episode row with a localized season label; Specials keep season 0 but sort last.
/// <see cref="Line"/> is the Mobile episodeLine (date · duration · time left / Watched),
/// <see cref="Plot"/> the one-line synopsis, <see cref="Watched"/> dims the still.</summary>
public sealed record EpisodeCard(
    VodEpisode Episode,
    string Name,
    string EpisodeNumber,
    string? StillUrl,
    string SeasonLabel,
    double Progress = 0,
    string Line = "",
    string? Plot = null,
    bool Watched = false)
{
    public Visibility ProgressVisible => Progress > 0.5 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LineVisible => string.IsNullOrWhiteSpace(Line) ? Visibility.Collapsed : Visibility.Visible;
    public Visibility PlotVisible => string.IsNullOrWhiteSpace(Plot) ? Visibility.Collapsed : Visibility.Visible;
    public double StillOpacity => Watched ? 0.55 : 1.0;
}

/// <summary>Detail page for one movie or series, mirroring the mobile MoviePage.</summary>
public sealed partial class MovieDetailView : UserControl
{
    private readonly AppServices _services;
    private readonly VodTitle _title;
    private readonly Func<VodTitle, VodEpisode?, long, Task> _play;
    private readonly Func<VodTitle, Task> _trailer;
    private readonly Func<VodTitle, bool, Task> _favoriteChanged;
    private readonly Func<VodTitle, Task> _download;
    private readonly Func<VodTitle, Task> _metadata;
    private readonly Action _close;
    private readonly Action _back;
    private readonly Action<VodTitle> _more;
    private bool _favorite;
    private EpisodeCard[] _episodeCards = [];
    private int _selectedSeason;
    private bool _hasSeasonSelection;

    private static TranslationSource T => TranslationSource.Instance;

    public MovieDetailView(
        AppServices services,
        VodTitle title,
        Func<VodTitle, VodEpisode?, long, Task> play,
        Func<VodTitle, Task> trailer,
        Func<VodTitle, bool, Task> favoriteChanged,
        Func<VodTitle, Task> download,
        Func<VodTitle, Task> metadata,
        Action close,
        Action back,
        Action<VodTitle> more)
    {
        _services = services;
        _title = title;
        _play = play;
        _trailer = trailer;
        _favoriteChanged = favoriteChanged;
        _download = download;
        _metadata = metadata;
        _close = close;
        _back = back;
        _more = more;
        InitializeComponent();

        VodArtwork.SetUrl(BackdropImage, title.BackdropUrl);
        KickerText.Text = string.Format(
            CultureInfo.CurrentCulture,
            "{0} · {1}",
            T.Get(title.Kind == VodKind.Movie ? "Movies.Title" : "Series.Title"),
            title.CategoryName);
        TitleText.Text = title.Name;
        MetaText.Text = BuildMeta(title);
        PlotText.Text = string.IsNullOrWhiteSpace(title.Plot) ? T.Get("Movies.NoPlot") : title.Plot;

        TrailerButton.Visibility = Visibility.Visible;
        _ = LoadAsync();
    }

    private async Task LoadAsync()
    {
        _favorite = await _services.VodLibrary.IsFavoriteAsync(_title.Key);
        UpdateFavoriteButton();

        await RefreshResumeAsync();

        var metadata = await _services.VodLibraryStore.GetMetadataAsync(_title.Key.Value);
        var cast = VodCard.ParseCast(metadata?.CastJson);
        if (cast.Count > 0)
        {
            CastTitle.Visibility = Visibility.Visible;
            CastText.Visibility = Visibility.Visible;
            CastTitle.Text = T.Get("Movies.Cast");
            CastText.Text = string.Join(", ", cast);
        }

        if (_title.Kind == VodKind.Series)
        {
            var episodes = await _services.VodLibrary.ListEpisodesAsync(_title.Key);
            // Per-episode resume, computed exactly like the library preview pane rows.
            var resumes = await Task.WhenAll(
                episodes.Select(episode => GetResumeSecondsSafeAsync(episode)));
            _episodeCards = episodes.Select((episode, i) =>
            {
                var durationSecs = episode.DurationSecs ?? 0;
                var progress = durationSecs > 0 && resumes[i] > 0
                    ? Math.Clamp(resumes[i] * 100.0 / durationSecs, 0, 100)
                    : 0;
                var watched = durationSecs > 0 && resumes[i] >= durationSecs * 0.95;
                return new EpisodeCard(
                    episode,
                    episode.Name,
                    episode.EpisodeNumber.ToString(CultureInfo.CurrentCulture),
                    episode.StillUrl,
                    episode.SeasonNumber == 0
                        ? T.Get("Movies.Special")
                        : "S" + episode.SeasonNumber.ToString(CultureInfo.CurrentCulture),
                    progress,
                    BuildEpisodeLine(episode, durationSecs, resumes[i], watched),
                    episode.Plot,
                    watched);
            }).ToArray();

            // Season tabs (Android SeasonBar): numbered seasons ascending, Specials last;
            // the bar only appears when there is more than one season to choose between.
            var seasons = _episodeCards.Select(card => card.Episode.SeasonNumber)
                .Distinct()
                .OrderBy(season => season == 0 ? int.MaxValue : season)
                .ToArray();
            _hasSeasonSelection = seasons.Length > 0;
            _selectedSeason = seasons.FirstOrDefault();
            RebuildSeasonBar(seasons);
            ApplySeasonFilter();
            EpisodeTitle.Text = T.Get("Movies.Episodes");
        }

        var more = await _services.VodLibrary.MoreInCategoryAsync(_title, _title.Key);
        MoreItems.ItemsSource = more.Select(item => new VodCard(item, false, null)).ToArray();
        MoreTitle.Text = string.Format(CultureInfo.CurrentCulture, T.Get("Movies.MoreIn"), _title.CategoryName);
        MoreTitle.Visibility = more.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Re-reads the saved position into the Resume/Start-over label. Called on
    /// load and after the player saves progress, so returning from playback never shows
    /// the position that was current when this detail was first opened.</summary>
    public async Task RefreshResumeAsync()
    {
        var progress = await _services.VodLibraryStore.GetProgressAsync(_services.VodLibrary.ProfileId, _title.Key.Value);
        if (progress is { DurationMs: > 0 } && progress.PositionMs < progress.DurationMs * 0.95)
        {
            ResumeButton.Content = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1}",
                T.Get("Movies.Resume"),
                TimeSpan.FromMilliseconds(progress.PositionMs).ToString(@"mm\:ss"));
        }
        else
        {
            ResumeButton.Content = T.Get("Movies.StartOver");
        }
    }

    private static string BuildMeta(VodTitle title)
    {
        var parts = new List<string>();
        if (title.Year is { } year)
        {
            parts.Add(year.ToString(CultureInfo.CurrentCulture));
        }

        var genres = VodCard.ParseGenres(title.GenresJson);
        if (genres.Count > 0)
        {
            parts.Add(string.Join(" · ", genres.Take(3)));
        }

        if (title.DurationSecs is { } seconds && seconds > 0)
        {
            parts.Add(TimeSpan.FromSeconds(seconds).ToString(@"mm\:ss"));
        }

        if (title.Rating is { } rating && rating > 0)
        {
            parts.Add("★ " + rating.ToString("0.0", CultureInfo.CurrentCulture));
        }

        return string.Join(" · ", parts);
    }

    private void UpdateFavoriteButton()
    {
        FavoriteButton.Content = T.Get(_favorite ? "Movies.RemoveFavorite" : "Movies.Favorite");
    }

    /// <summary>Mobile <c>episodeLine</c>: only the parts that are known, joined with " · ".</summary>
    private static string BuildEpisodeLine(VodEpisode episode, int durationSecs, long resumeSecs, bool watched)
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(episode.AirDate))
        {
            parts.Add(DateTime.TryParse(episode.AirDate, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var aired)
                ? aired.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)
                : episode.AirDate.Trim());
        }

        if (durationSecs >= 60)
        {
            parts.Add(FormatDurationText(durationSecs));
        }

        if (watched)
        {
            parts.Add(T.Get("Movies.Watched"));
        }
        else if (resumeSecs > 0 && durationSecs > resumeSecs)
        {
            parts.Add(T.Get("Live.TimeLeft",
                FormatDurationText(Math.Max(60, durationSecs - resumeSecs))));
        }

        return string.Join(" · ", parts);
    }

    /// <summary>Mobile <c>durationText</c>: "24 min" / "1 h 05 min".</summary>
    private static string FormatDurationText(long totalSeconds)
    {
        var minutes = totalSeconds / 60;
        return minutes >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{minutes / 60} h {minutes % 60:00} min")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes} min");
    }

    private async Task<long> GetResumeSecondsSafeAsync(VodEpisode episode)
    {
        try
        {
            return await _services.VodLibrary.GetResumeSecondsAsync(_title.Key.Value + ":" + episode.NativeId);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load episode resume position.", ex);
            return 0;
        }
    }

    private void RebuildSeasonBar(int[] seasons)
    {
        SeasonBar.Children.Clear();
        SeasonBar.Visibility = seasons.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
        foreach (var season in seasons)
        {
            var count = _episodeCards.Count(card => card.Episode.SeasonNumber == season);
            var label = season == 0
                ? T.Get("Movies.Special")
                : "S" + season.ToString(CultureInfo.CurrentCulture);
            var button = new Button
            {
                Content = string.Format(CultureInfo.CurrentCulture, "{0} · {1}", label, count),
                Style = (Style)FindResource("VodToolButton"),
                Tag = season,
                Margin = new Thickness(0, 0, 6, 6),
            };
            button.Click += OnSeasonTabClick;
            SeasonBar.Children.Add(button);
        }

        RefreshSeasonBarSelection();
    }

    private void RefreshSeasonBarSelection()
    {
        var accentBrush = (Brush)FindResource("AccentBrush");
        var onAccentBrush = (Brush)FindResource("OnAccentBrush");
        foreach (var child in SeasonBar.Children.OfType<Button>())
        {
            var selected = _hasSeasonSelection && child.Tag is int season && season == _selectedSeason;
            child.Background = selected ? accentBrush : (Brush)FindResource("SurfaceBrush");
            child.Foreground = selected ? onAccentBrush : (Brush)FindResource("SoftTextBrush");
        }
    }

    private void OnSeasonTabClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: int season })
        {
            _selectedSeason = season;
            _hasSeasonSelection = true;
            RefreshSeasonBarSelection();
            ApplySeasonFilter();
        }
    }

    private void ApplySeasonFilter()
    {
        var shown = _hasSeasonSelection
            ? _episodeCards.Where(card => card.Episode.SeasonNumber == _selectedSeason).ToArray()
            : _episodeCards;
        EpisodeItems.ItemsSource = shown;
        EpisodeTitle.Visibility = shown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        EpisodeItems.Visibility = shown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Play starts from the beginning (0); Resume uses the saved position (-1 asks
    // MoviesView.PlayAsync to resolve it via GetResumeSecondsAsync).
    private async void OnPlay(object sender, RoutedEventArgs e) => await _play(_title, null, 0);

    private async void OnResume(object sender, RoutedEventArgs e) => await _play(_title, null, -1);

    private async void OnTrailer(object sender, RoutedEventArgs e) => await _trailer(_title);

    private async void OnFavorite(object sender, RoutedEventArgs e)
    {
        _favorite = !_favorite;
        UpdateFavoriteButton();
        await _favoriteChanged(_title, _favorite);
    }

    private async void OnDownload(object sender, RoutedEventArgs e) => await _download(_title);

    private async void OnMetadata(object sender, RoutedEventArgs e) => await _metadata(_title);

    private void OnBack(object sender, RoutedEventArgs e) => _back();

    private void OnMoreClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is VodCard card)
        {
            _more(card.Title);
        }
    }

    private async void OnEpisodeClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is EpisodeCard card)
        {
            await _play(_title, card.Episode, 0);
        }
    }

    // Keyboard parity with the library preview rows: Enter/Space plays the episode,
    // Up/Down move between the visible (season-filtered) episode rows.
    private async void OnEpisodeKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (sender is not FrameworkElement current)
        {
            return;
        }

        if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space)
        {
            if (ReferenceEquals(System.Windows.Input.Keyboard.FocusedElement, current)
                && current.DataContext is EpisodeCard card)
            {
                e.Handled = true;
                await _play(_title, card.Episode, 0);
            }

            return;
        }

        var delta = e.Key switch
        {
            System.Windows.Input.Key.Up => -1,
            System.Windows.Input.Key.Down => 1,
            _ => 0,
        };
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        var rows = new List<FrameworkElement>();
        CollectFocusableEpisodeRows(EpisodeItems, rows);
        var index = rows.IndexOf(current);
        var target = index + delta;
        if (index >= 0 && target >= 0 && target < rows.Count)
        {
            rows[target].Focus();
        }
    }

    private static void CollectFocusableEpisodeRows(DependencyObject parent, List<FrameworkElement> result)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Focusable: true, DataContext: EpisodeCard } element
                && element.Visibility == Visibility.Visible)
            {
                result.Add(element);
            }

            CollectFocusableEpisodeRows(child, result);
        }
    }
}
