using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfControl = System.Windows.Controls.Control;
using IoPath = System.IO.Path;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using Orientation = System.Windows.Controls.Orientation;
using ShapePath = System.Windows.Shapes.Path;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Movies and Series library: breadcrumb categories, search, sort, grid/list, posters with
/// progress, a detail page, favourites, downloads and optional PIN-locked categories.
/// </summary>
public sealed partial class MoviesView : UserControl
{
    private sealed record CategoryItem(string Key, string Name, int Count, bool Locked);

    private readonly AppServices _services;
    private readonly VodKind _kind;
    private readonly DispatcherTimer _searchTimer;
    private readonly List<VodCard> _cards = [];
    private readonly Dictionary<VodKey, VodTitle> _titles = new();
    private MovieDetailView? _detail;
    private DownloadsView? _downloads;
    private string _category = VodCategoryKeys.All;
    private string _search = string.Empty;
    private VodSort _sort = VodSort.Provider;
    private bool _grid = true;
    private bool _loading;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler<VodPlaybackRequest>? PlaybackRequested;
    public event EventHandler<string>? StatusMessage;

    public bool HasDownloads => _downloads is not null;

    public MoviesView(AppServices services, VodKind kind)
    {
        _services = services;
        _kind = kind;
        InitializeComponent();

        TitleText.Text = T.Get(kind == VodKind.Movie ? "Movies.Title" : "Series.Title");
        ImportButton.Visibility = kind == VodKind.Movie ? Visibility.Visible : Visibility.Collapsed;
        SubtitleText.Text = string.Empty;

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _search = SearchBox.Text.Trim();
            _ = RefreshAsync();
        };

        _services.VodDownload.Changed += OnDownloadsChanged;
        _services.CatalogChanged += OnCatalogChanged;
        T.LanguageChanged += OnLanguageChanged;
    }

    public async Task RefreshAsync()
    {
        if (_loading)
        {
            return;
        }

        _loading = true;
        try
        {
            var snapshot = await _services.VodLibrary.LoadAsync(_kind, _category, _search, _sort).ConfigureAwait(true);
            _cards.Clear();
            _titles.Clear();
            foreach (var title in snapshot.Titles)
            {
                _titles[title.Key] = title;
                snapshot.Progress.TryGetValue(title.Key.Value, out var progress);
                _cards.Add(new VodCard(title, snapshot.Favorites.Contains(title.Key.Value), progress));
            }

            PosterItems.ItemsSource = _cards.ToArray();
            ListItems.ItemsSource = _cards.ToArray();
            EmptyText.Visibility = _cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Text = T.Get(string.IsNullOrWhiteSpace(_search) ? "Movies.Empty" : "Movies.NoResults");

            var categories = new List<CategoryItem>
            {
                new(VodCategoryKeys.All, T.Get("Movies.All"), snapshot.Titles.Count, false),
                new(VodCategoryKeys.Favorites, T.Get("Movies.Favorites"), 0, false),
                new(VodCategoryKeys.History, T.Get("Movies.History"), 0, false)
            };

            var locked = await _services.VodLibrary.ListLockedCategoriesAsync().ConfigureAwait(true);
            foreach (var category in snapshot.Categories.OrderBy(c => c.ProviderName).ThenBy(c => c.Name))
            {
                categories.Add(new CategoryItem(
                    category.Name,
                    category.Name,
                    category.Count,
                    locked.Contains(category.Name)));
            }

            CategoryList.ItemsSource = categories;
            var selected = categories.FirstOrDefault(c => string.Equals(c.Key, _category, StringComparison.Ordinal));
            CategoryList.SelectedItem = selected ?? categories[0];

            var label = selected?.Name ?? T.Get("Movies.All");
            CrumbText.Text = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1}",
                label,
                T.Get("Movies.Count", snapshot.Total));
            CountText.Text = T.Get("Movies.Count", snapshot.Total);
            SubtitleText.Text = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1}",
                T.Get(_kind == VodKind.Movie ? "Movies.Title" : "Series.Title"),
                label);
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
            EmptyText.Visibility = Visibility.Visible;
            EmptyText.Text = T.Get("Movies.LoadFailed");
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void OnSortChanged(object sender, SelectionChangedEventArgs e)
    {
        _sort = SortCombo.SelectedIndex switch
        {
            1 => VodSort.Name,
            2 => VodSort.Rating,
            3 => VodSort.Added,
            _ => VodSort.Provider
        };
        _ = RefreshAsync();
    }

    private void OnGridClick(object sender, RoutedEventArgs e) => SetView(true);

    private void OnListClick(object sender, RoutedEventArgs e) => SetView(false);

    private void SetView(bool grid)
    {
        _grid = grid;
        PosterItems.Visibility = grid ? Visibility.Visible : Visibility.Collapsed;
        ListItems.Visibility = grid ? Visibility.Collapsed : Visibility.Visible;
        ((ShapePath)GridButton.Content).Fill = grid
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("SoftTextBrush");
        ((ShapePath)ListButton.Content).Fill = grid
            ? (System.Windows.Media.Brush)FindResource("SoftTextBrush")
            : (System.Windows.Media.Brush)FindResource("AccentBrush");
    }

    private void OnCategoriesClick(object sender, RoutedEventArgs e) =>
        CategoryPanel.Visibility = CategoryPanel.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;

    private async void OnCategorySelected(object sender, SelectionChangedEventArgs e)
    {
        if (CategoryList.SelectedItem is not CategoryItem item || _loading)
        {
            return;
        }

        if (item.Locked && _services.VodLibrary.HasPin &&
            !_services.VodLibrary.IsUnlocked(item.Key) &&
            !AskPin(item.Name))
        {
            CategoryPanel.Visibility = Visibility.Collapsed;
            _ = RefreshAsync();
            return;
        }

        _category = item.Key;
        CategoryPanel.Visibility = Visibility.Collapsed;
        await RefreshAsync();
    }

    private bool AskPin(string category)
    {
        var dialog = new Window
        {
            Title = T.Get("Movies.PinTitle"),
            Width = 340,
            Height = 170,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize
        };
        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = string.Format(CultureInfo.CurrentCulture, T.Get("Movies.PinHint"), category),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });
        var password = new PasswordBox { Height = 30 };
        stack.Children.Add(password);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var ok = new Button { Content = T.Get("Common.OK"), Width = 80, Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = T.Get("Common.Cancel"), Width = 80, IsCancel = true };
        ok.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        cancel.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        dialog.Content = stack;

        if (dialog.ShowDialog() == true && _services.VodLibrary.TryUnlock(category, password.Password))
        {
            return true;
        }

        StatusMessage?.Invoke(this, T.Get("Movies.PinWrong"));
        return false;
    }

    private void OnPosterClick(object sender, MouseButtonEventArgs e)
    {
        if (GetCard(e.OriginalSource) is not { } card)
        {
            return;
        }

        ShowDetail(card.Title);
    }

    private VodCard? GetCard(object source)
    {
        FrameworkElement? element = source as FrameworkElement;
        while (element is not null && element.DataContext is not VodCard)
        {
            element = element.Parent as FrameworkElement;
        }

        return element?.DataContext as VodCard;
    }

    private VodTitle? GetTitle(object sender) =>
        (sender as FrameworkElement)?.DataContext is VodCard card ? card.Title : null;

    private async void OnMenuPlay(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is { } title)
        {
            await PlayAsync(title);
        }
    }

    private async void OnMenuTrailer(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is { } title)
        {
            await PlayTrailerAsync(title);
        }
    }

    private async void OnMenuFavorite(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is not { } title)
        {
            return;
        }

        var favorite = !await _services.VodLibrary.IsFavoriteAsync(title.Key);
        await _services.VodLibrary.SetFavoriteAsync(title, favorite);
        StatusMessage?.Invoke(this, T.Get(favorite ? "Movies.FavoriteOn" : "Movies.FavoriteOff"));
        await RefreshAsync();
    }

    private async void OnMenuDownload(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is { } title)
        {
            await EnqueueDownloadAsync(title);
        }
    }

    private async void OnMenuWatched(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is not { } title)
        {
            return;
        }

        await _services.VodLibrary.ClearProgressAsync(title.Key.Value);
        StatusMessage?.Invoke(this, T.Get("Movies.MarkedWatched"));
        await RefreshAsync();
    }

    private async void OnMenuHide(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is not { } title)
        {
            return;
        }

        await _services.VodLibrary.SetHiddenAsync(title, true);
        StatusMessage?.Invoke(this, T.Get("Movies.Hidden"));
        await RefreshAsync();
    }

    private async void OnMenuLock(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is not { } title)
        {
            return;
        }

        var locked = !(await _services.VodLibrary.ListLockedCategoriesAsync()).Contains(title.CategoryName);
        await _services.VodLibrary.SetCategoryLockedAsync(title.CategoryName, locked);
        StatusMessage?.Invoke(this, T.Get(locked ? "Movies.Locked" : "Movies.Unlocked"));
        await RefreshAsync();
    }

    private async void OnMenuMetadata(object sender, RoutedEventArgs e)
    {
        if (GetTitle(sender) is not { } title)
        {
            return;
        }

        StatusMessage?.Invoke(this, T.Get("Movies.MetadataSearching"));
        await _services.VodLibrary.RefreshMetadataAsync(title);
        await RefreshAsync();
    }

    private void OnDownloadsClick(object sender, RoutedEventArgs e)
    {
        if (_downloads is not null)
        {
            DetailHost.Children.Clear();
            DetailHost.Visibility = Visibility.Collapsed;
            _downloads = null;
            return;
        }

        _downloads = new DownloadsView(_services, CloseDownloads);
        _downloads.PlaybackRequested += (_, path) => PlaybackRequested?.Invoke(
            this,
            new VodPlaybackRequest(
                new ResolvedPlayback(path, null, null),
                IoPath.GetFileNameWithoutExtension(path),
                string.Empty,
                0,
                _ => { },
                null));
        DetailHost.Children.Add(_downloads);
        DetailHost.Visibility = Visibility.Visible;
    }

    public void ShowDownloads()
    {
        if (_downloads is null)
        {
            OnDownloadsClick(this, new RoutedEventArgs());
        }
    }

    private void CloseDownloads()
    {
        DetailHost.Children.Clear();
        DetailHost.Visibility = Visibility.Collapsed;
        _downloads = null;
    }

    private void OnDownloadsChanged(object? sender, EventArgs e)
    {
        // Progress rows update their own bindings; nothing to do here.
    }

    // Saving the category regex or re-syncing a source changes what this view should show.
    private void OnCatalogChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private async void OnRefreshClick(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void OnImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "M3U playlists (*.m3u;*.m3u8)|*.m3u;*.m3u8|All files (*.*)|*.*",
            Title = T.Get("Movies.Import")
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await using var stream = dialog.OpenFile();
            var result = await _services.ImportM3uVodAsync(dialog.SafeFileName, stream);
            StatusMessage?.Invoke(this, T.Get("Movies.Imported", result.Titles));
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
        }
    }

    private async void OnImportStalkerClick(object sender, RoutedEventArgs e)
    {
        try
        {
            StatusMessage?.Invoke(this, T.Get("Movies.StalkerImporting"));
            var result = await _services.ImportStalkerVodAsync(_kind, "Stalker");
            var status = T.Get("Movies.StalkerImported", result.Titles, result.Episodes);
            if (result.Warnings.Count > 0)
            {
                status += " · " + T.Get("Movies.ImportWarnings", string.Join("; ", result.Warnings));
            }

            StatusMessage?.Invoke(this, status);
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
        }
    }

    private async void OnPinClick(object sender, RoutedEventArgs e)
    {
        var value = AskText(
            T.Get("Movies.PinSetup"),
            T.Get("Movies.PinSetupHint"),
            true);
        if (value is null)
        {
            return;
        }

        var enabled = await _services.VodLibrary.SetPinAsync(value.Length == 0 ? null : value);
        StatusMessage?.Invoke(this, T.Get(enabled ? "Movies.PinEnabled" : "Movies.PinCleared"));
        await RefreshAsync();
    }

    private async void OnTmdbClick(object sender, RoutedEventArgs e)
    {
        var current = await _services.VodLibraryStore.GetSettingAsync("tmdbKey");
        var value = AskText(
            T.Get("Movies.TmdbKey"),
            T.Get("Movies.TmdbKeyHint"),
            false,
            current);
        if (value is null)
        {
            return;
        }

        await _services.VodLibraryStore.SetSettingAsync(
            "tmdbKey",
            string.IsNullOrWhiteSpace(value) ? null : value.Trim());
        StatusMessage?.Invoke(this, T.Get("Movies.TmdbSaved"));
    }

    private string? AskText(string title, string hint, bool password, string? initial = null)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 380,
            Height = 180,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize
        };
        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = hint,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        WpfControl input = password
            ? new PasswordBox { Height = 30, Password = initial ?? string.Empty }
            : new TextBox { Height = 30, Text = initial ?? string.Empty };
        stack.Children.Add(input);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0)
        };
        var ok = new Button
        {
            Content = T.Get("Common.OK"),
            Width = 80,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true
        };
        var cancel = new Button { Content = T.Get("Common.Cancel"), Width = 80, IsCancel = true };
        ok.Click += (_, _) => { dialog.DialogResult = true; dialog.Close(); };
        cancel.Click += (_, _) => { dialog.DialogResult = false; dialog.Close(); };
        buttons.Children.Add(ok);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        dialog.Content = stack;

        return dialog.ShowDialog() == true
            ? input is PasswordBox box ? box.Password : ((TextBox)input).Text
            : null;
    }

    private void ShowDetail(VodTitle title)
    {
        _detail = new MovieDetailView(
            _services,
            title,
            play: async (item, episode, start) =>
            {
                if (episode is null)
                {
                    await PlayAsync(item, start);
                }
                else
                {
                    await PlayEpisodeAsync(item, episode, start);
                }
            },
            trailer: PlayTrailerAsync,
            favoriteChanged: async (item, favorite) =>
            {
                await _services.VodLibrary.SetFavoriteAsync(item, favorite);
                await RefreshAsync();
            },
            download: EnqueueDownloadAsync,
            metadata: async item =>
            {
                await _services.VodLibrary.RefreshMetadataAsync(item);
                await RefreshAsync();
            },
            close: CloseDetail,
            back: () => DetailHost.Visibility = Visibility.Collapsed,
            more: ShowDetail);

        DetailHost.Children.Clear();
        DetailHost.Children.Add(_detail);
        DetailHost.Visibility = Visibility.Visible;
    }

    private void CloseDetail()
    {
        DetailHost.Children.Clear();
        DetailHost.Visibility = Visibility.Collapsed;
        _detail = null;
    }

    private async Task PlayAsync(VodTitle title, long startSeconds = -1)
    {
        try
        {
            var resume = startSeconds < 0
                ? await _services.VodLibrary.GetResumeSecondsAsync(title.Key.Value)
                : startSeconds;
            var playback = await _services.VodPlaybackResolver.ResolveAsync(title.StreamUrl);
            await _services.VodLibrary.RecordHistoryAsync(title);
            PlaybackRequested?.Invoke(this, new VodPlaybackRequest(
                playback,
                title.Name,
                title.Key.Value,
                resume,
                snapshot => SaveProgress(title.Key.Value, snapshot),
                ct => _services.VodPlaybackResolver.ResolveAsync(title.StreamUrl, ct)));
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
        }
    }

    private async Task PlayEpisodeAsync(VodTitle series, VodEpisode episode, long startSeconds = 0)
    {
        try
        {
            var itemKey = series.Key.Value + ":" + episode.NativeId;
            var resume = startSeconds > 0
                ? startSeconds
                : await _services.VodLibrary.GetResumeSecondsAsync(itemKey);
            var playback = await _services.VodPlaybackResolver.ResolveAsync(episode.StreamUrl);
            await _services.VodLibrary.RecordHistoryAsync(series);
            PlaybackRequested?.Invoke(this, new VodPlaybackRequest(
                playback,
                $"{series.Name} · {episode.Name}",
                itemKey,
                resume,
                snapshot => SaveProgress(itemKey, snapshot),
                ct => _services.VodPlaybackResolver.ResolveAsync(episode.StreamUrl, ct)));
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
        }
    }

    private async Task PlayTrailerAsync(VodTitle title)
    {
        var metadata = await _services.VodLibraryStore.GetMetadataAsync(title.Key.Value);
        var key = metadata?.TrailerKey;
        var url = string.IsNullOrWhiteSpace(key)
            ? null
            : "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(key);
        if (url is null)
        {
            StatusMessage?.Invoke(this, T.Get("Movies.NoTrailer"));
            return;
        }

        PlaybackRequested?.Invoke(this, new VodPlaybackRequest(
            new ResolvedPlayback(url, null, null),
            title.Name + " · " + T.Get("Movies.Trailer"),
            title.Key.Value + ":trailer",
            0,
            _ => { },
            null));
    }

    private async Task EnqueueDownloadAsync(VodTitle title)
    {
        if (string.IsNullOrWhiteSpace(title.StreamUrl) || title.StreamUrl.StartsWith("stalkervod:", StringComparison.Ordinal))
        {
            StatusMessage?.Invoke(this, T.Get("Movies.DownloadUnavailable"));
            return;
        }

        await _services.VodDownload.EnqueueAsync(title.Key.Value, title.Name, title.StreamUrl);
        StatusMessage?.Invoke(this, T.Get("Movies.DownloadQueued"));
    }

    private void SaveProgress(string itemKey, VodPlaybackSnapshot snapshot)
    {
        if (snapshot.DurationMs <= 0)
        {
            return;
        }

        if (snapshot.PositionMs >= snapshot.DurationMs * 0.95 || snapshot.EndReached)
        {
            _ = _services.VodLibrary.ClearProgressAsync(itemKey);
        }
        else
        {
            _ = _services.VodLibrary.SaveProgressAsync(itemKey, snapshot.PositionMs, snapshot.DurationMs);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        TitleText.Text = T.Get(_kind == VodKind.Movie ? "Movies.Title" : "Series.Title");
        _ = RefreshAsync();
    }
}
