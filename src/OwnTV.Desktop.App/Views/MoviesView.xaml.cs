using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using OwnTV.Application.Ports;
using OwnTV.Application.Vod;
using OwnTV.Core.Domain;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Theming;
using Button = System.Windows.Controls.Button;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using ListBox = System.Windows.Controls.ListBox;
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

    // Android grid: poster cell pitch comes from the 104dp poster plus its margins; the row
    // height is the 156dp poster plus title/meta block (load-more threshold only).
    private static readonly double PosterColumnWidth = StageMetrics.PosterWidthDip + 2 * StageMetrics.Dp(5);
    private static readonly double GridRowHeight = StageMetrics.VodPosterHeightDip + 42;
    private static readonly double ListRowHeight = StageMetrics.VodListRowHeightDip;
    private const int PageSize = VodLibraryService.DefaultPageSize;

    private readonly AppServices _services;
    private readonly VodKind _kind;
    private readonly DispatcherTimer _searchTimer;
    private readonly ObservableCollection<VodCard> _cards = [];
    private readonly ObservableCollection<VodCard[]> _posterRows = [];
    private readonly ObservableCollection<EpisodeCard> _previewEpisodes = [];
    private readonly Dictionary<string, long> _previewResumeSecs = new(StringComparer.Ordinal);
    private readonly Dictionary<VodKey, VodTitle> _titles = new();
    private int _posterColumns = 1;
    private MovieDetailView? _detail;
    private DownloadsView? _downloads;
    private string _category = VodCategoryKeys.All;
    private string _search = string.Empty;
    private VodSort _sort = VodSort.Provider;
    private bool _grid = true;
    private bool _loading;
    private bool _previewPinned;
    private VodTitle? _previewTitle;
    private int _previewGeneration;
    private bool _refreshRequested;
    private bool _loadingMore;
    private bool _hasMore;
    private bool _pageFailed;
    private int _offset;
    private int _total;
    private long _generation;
    private string _hiddenMovieCategories = "";
    private string _hiddenSeriesCategories = "";
    private string _metadataSource = "provider";

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler<VodPlaybackRequest>? PlaybackRequested;
    public event EventHandler<string>? StatusMessage;

    public bool HasDownloads => _downloads is not null;

    /// <summary>True after a snapshot was applied; the shell uses it to avoid duplicate loads.</summary>
    public bool HasSnapshot { get; private set; }

    public MoviesView(AppServices services, VodKind kind)
    {
        _services = services;
        _kind = kind;
        InitializeComponent();
        ListItems.ItemsSource = _cards;
        PosterItems.ItemsSource = _posterRows;
        PosterItems.SizeChanged += OnPosterSizeChanged;
        PreviewKeyDown += OnPreviewKeyDown;
        Unloaded += OnMoviesUnloaded;
        SetView(services.GeneralSettings.Get("vod_view") != "list");
        _hiddenMovieCategories = services.GeneralSettings.Get("customize_hidden_movie");
        _hiddenSeriesCategories = services.GeneralSettings.Get("customize_hidden_series");
        _metadataSource = services.GeneralSettings.Get("metadata_source");
        if (services.GeneralSettings.GetBool("browse_last_category"))
        {
            var last = services.GeneralSettings.Get("browse_last_category_value");
            if (!string.IsNullOrWhiteSpace(last))
            {
                _category = last;
            }
        }
        services.GeneralSettingsChanged += OnGeneralSettingsChanged;

        TitleText.Text = T.Get(kind == VodKind.Movie ? "Movies.Title" : "Series.Title");
        ImportMenuItem.Visibility = kind == VodKind.Movie ? Visibility.Visible : Visibility.Collapsed;
        SortLabel.Text = T.Get("Movies.SortProvider");
        SearchPlaceholder.Text = T.Get(kind == VodKind.Movie ? "Movies.SearchPlaceholder" : "Series.SearchPlaceholder");
        _previewEpisodes.CollectionChanged += (_, _) => RebuildPreviewEpisodeRows();
        SubtitleText.Text = string.Empty;

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(320) };
        _searchTimer.Tick += (_, _) =>
        {
            _searchTimer.Stop();
            _search = SearchBox.Text.Trim();
            _previewPinned = false;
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
            _refreshRequested = true;
            return;
        }

        do
        {
            _refreshRequested = false;
            await RefreshCoreAsync().ConfigureAwait(true);
        }
        while (_refreshRequested);
    }

    private async Task RefreshCoreAsync()
    {
        var generation = ++_generation;
        _loading = true;
        _offset = 0;
        _total = 0;
        _hasMore = false;
        _pageFailed = false;
        _loadingMore = false;
        HasSnapshot = false;
        try
        {
            var snapshot = await _services.VodLibrary
                .LoadPageAsync(_kind, _category, _search, _sort, 0, PageSize)
                .ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            MorePanel.Visibility = Visibility.Collapsed;
            // The source REGEX is an allowlist already applied by SqliteVodQuery. Do not apply it
            // here: hiding matching categories would cancel the allowlist and empty the library.
            var hiddenCategories = HiddenCategoryNames(_kind);
            bool IsHidden(string category) => hiddenCategories.Contains(category);
            var titles = snapshot.Titles
                .Where(title => !IsHidden(title.CategoryName))
                .ToList();

            _cards.Clear();
            _titles.Clear();
            foreach (var title in titles)
            {
                _titles[title.Key] = title;
                snapshot.Progress.TryGetValue(title.Key.Value, out var progress);
                _cards.Add(new VodCard(title, snapshot.Favorites.Contains(title.Key.Value), progress));
            }

            _total = snapshot.Total;
            _offset = snapshot.Titles.Count;
            _hasMore = snapshot.Titles.Count >= PageSize;
            UpdatePosterRows();
            EmptyText.Visibility = _cards.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            EmptyText.Text = T.Get(string.IsNullOrWhiteSpace(_search) ? "Movies.Empty" : "Movies.NoResults");

            // Detail pane fallback (Android two-pane): first tile until the user hovers/focuses
            // another one; category/search/sort changes clear the pin (see their handlers).
            if (!_previewPinned)
            {
                if (_cards.Count > 0)
                {
                    ShowPreview(_cards[0].Title);
                }
                else
                {
                    ResetPreview();
                }
            }

            var categories = new List<CategoryItem>
            {
                new(VodCategoryKeys.All, T.Get("Movies.All"), _total, false),
                new(VodCategoryKeys.Favorites, T.Get("Movies.Favorites"), 0, false),
                new(VodCategoryKeys.History, T.Get("Movies.History"), 0, false)
            };

            var locked = snapshot.LockedCategories;
            foreach (var category in snapshot.Categories
                .Where(category => !IsHidden(category.Name))
                .OrderBy(c => c.ProviderName).ThenBy(c => c.Name))
            {
                categories.Add(new CategoryItem(
                    category.Name,
                    category.Name,
                    category.Count,
                    locked.Contains(category.Name)));
            }

            CategoryList.ItemsSource = categories;
            var selected = categories.FirstOrDefault(c => string.Equals(c.Key, _category, StringComparison.Ordinal))
                ?? categories[0];
            _category = selected.Key;
            CategoryList.SelectedItem = selected;
            RestoreLastItem();

            var label = selected.Name;
            CrumbText.Text = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1}",
                label,
                T.Get("Movies.Count", _total));
            System.Windows.Automation.AutomationProperties.SetName(CrumbButton, CrumbText.Text);
            CountText.Text = T.Get("Movies.Count", _total);
            SubtitleText.Text = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1}",
                T.Get(_kind == VodKind.Movie ? "Movies.Title" : "Series.Title"),
                label);
            HasSnapshot = true;
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
            if (EmptyText is not null)
            {
                EmptyText.Visibility = Visibility.Visible;
                EmptyText.Text = T.Get("Movies.LoadFailed");
            }
        }
        finally
        {
            if (generation == _generation)
            {
                _loading = false;
            }
        }
    }

    /// <summary>Appends the next page when the scroll position approaches the end of the list.</summary>
    private async Task LoadMoreAsync()
    {
        if (_loading || _loadingMore || !HasSnapshot || !_hasMore || _pageFailed)
        {
            return;
        }

        _loadingMore = true;
        var generation = _generation;
        MoreText.Text = T.Get("Movies.LoadingMore");
        RetryMoreButton.Visibility = Visibility.Collapsed;
        MorePanel.Visibility = Visibility.Visible;
        try
        {
            var snapshot = await _services.VodLibrary
                .LoadPageAsync(_kind, _category, _search, _sort, _offset, PageSize)
                .ConfigureAwait(true);
            if (generation != _generation)
            {
                return;
            }

            var hidden = HiddenCategoryNames(_kind);
            var added = new List<VodCard>();
            foreach (var title in snapshot.Titles)
            {
                if (hidden.Contains(title.CategoryName) || _titles.ContainsKey(title.Key))
                {
                    continue;
                }

                snapshot.Progress.TryGetValue(title.Key.Value, out var progress);
                _titles[title.Key] = title;
                var card = new VodCard(title, snapshot.Favorites.Contains(title.Key.Value), progress);
                _cards.Add(card);
                added.Add(card);
            }

            _offset += snapshot.Titles.Count;
            _hasMore = snapshot.Titles.Count >= PageSize;
            AppendPosterRows(added);
        }
        catch (Exception ex)
        {
            if (generation != _generation)
            {
                return;
            }

            _pageFailed = true;
            MoreText.Text = T.Get("Movies.LoadFailed");
            RetryMoreButton.Visibility = Visibility.Visible;
            AppLogger.Log("Failed to load more VOD titles.", ex);
        }
        finally
        {
            if (generation == _generation)
            {
                _loadingMore = false;
                if (!_pageFailed)
                {
                    MorePanel.Visibility = Visibility.Collapsed;
                }
            }
        }
    }

    private void OnLibraryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (e.OriginalSource is not ScrollViewer viewer || sender is not ListBox list ||
            !ReferenceEquals(list, _grid ? PosterItems : ListItems))
        {
            return;
        }

        var threshold = _grid ? GridRowHeight * 3 : ListRowHeight * 10;
        if (viewer.VerticalOffset + viewer.ViewportHeight >= viewer.ScrollableHeight - threshold)
        {
            _ = LoadMoreAsync();
        }
    }

    private async void OnRetryMoreClick(object sender, RoutedEventArgs e)
    {
        _pageFailed = false;
        RetryMoreButton.Visibility = Visibility.Collapsed;
        await LoadMoreAsync();
    }

    private void OnPosterSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && _cards.Count > 0)
        {
            UpdatePosterRows();
        }
    }

    /// <summary>
    /// Groups cards into rows so a standard VirtualizingStackPanel can recycle them. A plain
    /// WrapPanel generates every card up front, which stalls the dispatcher on large libraries.
    /// </summary>
    private void UpdatePosterRows()
    {
        var usable = Math.Max(0, PosterItems.ActualWidth - 22);
        // Android clamps the grid to 2..8 columns (LibraryScreen MIN/MAX_COLUMNS).
        _posterColumns = Math.Clamp((int)Math.Floor((usable + 10) / PosterColumnWidth), 2, 8);
        _posterRows.Clear();
        for (var offset = 0; offset < _cards.Count; offset += _posterColumns)
        {
            var count = Math.Min(_posterColumns, _cards.Count - offset);
            _posterRows.Add(_cards.Skip(offset).Take(count).ToArray());
        }
    }

    /// <summary>Extends the row collection in place so the scroll offset survives a page append.</summary>
    private void AppendPosterRows(IReadOnlyList<VodCard> added)
    {
        if (added.Count == 0)
        {
            return;
        }

        var index = 0;
        if (_posterRows.Count > 0)
        {
            var lastIndex = _posterRows.Count - 1;
            var last = _posterRows[lastIndex];
            if (last.Length < _posterColumns)
            {
                var take = Math.Min(_posterColumns - last.Length, added.Count);
                var merged = new VodCard[last.Length + take];
                Array.Copy(last, merged, last.Length);
                for (var i = 0; i < take; i++)
                {
                    merged[last.Length + i] = added[index++];
                }

                _posterRows[lastIndex] = merged;
            }
        }

        while (index < added.Count)
        {
            var count = Math.Min(_posterColumns, added.Count - index);
            var row = new VodCard[count];
            for (var i = 0; i < count; i++)
            {
                row[i] = added[index++];
            }

            _posterRows.Add(row);
        }
    }

    private void RestoreLastItem()
    {
        if (!_services.GeneralSettings.GetBool("browse_last_item"))
        {
            return;
        }

        var key = _services.GeneralSettings.Get("browse_last_item_value");
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        var card = _cards.FirstOrDefault(candidate =>
            string.Equals(candidate.Title.Key.Value, key, StringComparison.Ordinal));
        if (card is null)
        {
            return;
        }

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_grid)
            {
                ListItems.ScrollIntoView(card);
                return;
            }

            var rowIndex = -1;
            for (var i = 0; i < _posterRows.Count; i++)
            {
                if (_posterRows[i].Any(item => ReferenceEquals(item, card)))
                {
                    rowIndex = i;
                    break;
                }
            }

            if (rowIndex >= 0)
            {
                PosterItems.ScrollIntoView(_posterRows[rowIndex]);
            }
        }), DispatcherPriority.Background);
    }

    private async Task PersistLastItemAsync(string key)
    {
        try
        {
            await _services.SaveGeneralSettingAsync("browse_last_item_value", key).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save the last browsed item.", ex);
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(SearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    /// <summary>Android sort tool: cycles Provider → Name → Rating → Added → Provider,
    /// keeping every existing sort mode and the Provider default.</summary>
    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        _sort = _sort switch
        {
            VodSort.Provider => VodSort.Name,
            VodSort.Name => VodSort.Rating,
            VodSort.Rating => VodSort.Added,
            _ => VodSort.Provider,
        };
        SortLabel.Text = T.Get(_sort switch
        {
            VodSort.Name => "Movies.SortName",
            VodSort.Rating => "Movies.SortRating",
            VodSort.Added => "Movies.SortAdded",
            _ => "Movies.SortProvider",
        });
        _previewPinned = false;
        _ = RefreshAsync();
    }

    private void OnMoreClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { ContextMenu: { } menu } button)
        {
            menu.PlacementTarget = button;
            menu.IsOpen = true;
        }
    }

    private HashSet<string> HiddenCategoryNames(VodKind kind)
    {
        var stored = kind == VodKind.Movie ? _hiddenMovieCategories : _hiddenSeriesCategories;
        return stored.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);
    }

    private void OnGeneralSettingsChanged(object? sender, GeneralSettings settings)
    {
        SetView(settings.Get("vod_view") != "list");
        var hiddenMovie = settings.Get("customize_hidden_movie");
        var hiddenSeries = settings.Get("customize_hidden_series");
        var metadata = settings.Get("metadata_source");
        if (hiddenMovie == _hiddenMovieCategories && hiddenSeries == _hiddenSeriesCategories &&
            metadata == _metadataSource)
        {
            return;
        }

        _hiddenMovieCategories = hiddenMovie;
        _hiddenSeriesCategories = hiddenSeries;
        _metadataSource = metadata;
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
        // Selected-toggle wash (Android segmented selected chip).
        var activeBrush = (System.Windows.Media.Brush)FindResource("AccentSoftBrush");
        var inactiveBrush = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF));
        GridButton.Background = grid ? activeBrush : inactiveBrush;
        ListButton.Background = grid ? inactiveBrush : activeBrush;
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
        _previewPinned = false;
        if (_services.GeneralSettings.GetBool("browse_last_category"))
        {
            await _services.SaveGeneralSettingAsync("browse_last_category_value", _category);
        }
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

    private void OnCardContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Border { ContextMenu: { } menu })
        {
            return;
        }

        var quick = _services.GeneralSettings.GetBool("menu_quick_actions");
        var details = _services.GeneralSettings.GetBool("menu_details");
        if (menu.Items.Count >= 10)
        {
            SetMenuVisibility(menu, 1, details);
            SetMenuVisibility(menu, 3, quick);
            SetMenuVisibility(menu, 4, quick);
            SetMenuVisibility(menu, 9, details);
        }
        else
        {
            SetMenuVisibility(menu, 1, quick);
            SetMenuVisibility(menu, 2, quick);
        }
    }

    private static void SetMenuVisibility(System.Windows.Controls.ContextMenu menu, int index, bool visible)
    {
        if (index < menu.Items.Count && menu.Items[index] is UIElement item)
        {
            item.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void OnPosterClick(object sender, MouseButtonEventArgs e)
    {
        if (GetCard(e.OriginalSource) is not { } card)
        {
            return;
        }

        ShowDetail(card.Title);
    }

    private void OnCardMouseEnter(object sender, System.Windows.Input.MouseEventArgs e) => PinPreviewFromCard(sender);

    private void OnCardGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => PinPreviewFromCard(sender);

    private void PinPreviewFromCard(object sender)
    {
        _previewPinned = true;
        if (GetCard(sender) is { } card)
        {
            ShowPreview(card.Title);
        }
    }

    private void OnMoviesUnloaded(object sender, RoutedEventArgs e) =>
        PreviewKeyDown -= OnPreviewKeyDown;

    // Esc closes the detail overlay through the same back button the mouse uses
    // (BackNavigation priority SubView=80 in MovieDetailView); inside a text field
    // Esc is left to the field itself.
    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape
            && DetailHost.Visibility == Visibility.Visible
            && System.Windows.Input.Keyboard.FocusedElement is not TextBoxBase
            && BackNavigation.TryHandleBack(DetailHost))
        {
            e.Handled = true;
        }
    }

    private void OnCardKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: VodCard card } current)
        {
            return;
        }

        if (e.Key is Key.Enter or Key.Space)
        {
            if (ReferenceEquals(Keyboard.FocusedElement, current))
            {
                e.Handled = true;
                ShowDetail(card.Title);
            }

            return;
        }

        var delta = _grid
            ? e.Key switch
            {
                Key.Left => -1,
                Key.Right => 1,
                Key.Up => -_posterColumns,
                Key.Down => _posterColumns,
                _ => 0,
            }
            : e.Key switch
            {
                Key.Left or Key.Up => -1,
                Key.Right or Key.Down => 1,
                _ => 0,
            };
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        FocusAdjacentCard(current, delta);
    }

    private void FocusAdjacentCard(FrameworkElement current, int delta)
    {
        var cards = new List<FrameworkElement>();
        CollectFocusableCards(_grid ? PosterItems : ListItems, cards);
        var index = cards.IndexOf(current);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= cards.Count)
        {
            return;
        }

        cards[target].Focus();
    }

    private static void CollectFocusableCards(DependencyObject parent, List<FrameworkElement> result)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is FrameworkElement { Focusable: true, DataContext: VodCard } element &&
                element.Visibility == Visibility.Visible)
            {
                result.Add(element);
            }

            CollectFocusableCards(child, result);
        }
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

    /// <summary>Opens a title from the More leaves without duplicating the detail sheet.</summary>
    public void Open(VodTitle title) => ShowDetail(title);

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
    // CatalogChanged can be raised off the UI thread; marshal back before touching the UI.
    private void OnCatalogChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() => _ = RefreshAsync());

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
        var value = AskTmdbKey(current);
        if (value is null)
        {
            return;
        }

        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        await _services.VodLibraryStore.SetSettingAsync("tmdbKey", trimmed);
        if (trimmed is null)
        {
            StatusMessage?.Invoke(this, T.Get("Movies.TmdbSaved"));
            return;
        }

        var trending = await _services.TmdbVod.TrendingAsync(OwnTV.Core.Domain.VodKind.Movie, 1);
        if (trending.Count > 0)
        {
            StatusMessage?.Invoke(this, T.Get("Movies.TmdbVerified"));
            _services.QueueTrendingRefresh();
        }
        else
        {
            StatusMessage?.Invoke(this, T.Get("Movies.TmdbCheckFailed"));
        }
    }

    /// <summary>
    /// TMDB key dialog with a shortcut to the TMDB API page and an inline "Test" action, so the key
    /// can be validated before it is saved and a broken key never silently disables Trending.
    /// </summary>
    private string? AskTmdbKey(string? current)
    {
        var dialog = new Window
        {
            Title = T.Get("Movies.TmdbKey"),
            Width = 420,
            Height = 260,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = Window.GetWindow(this),
            ResizeMode = ResizeMode.NoResize
        };

        var stack = new StackPanel { Margin = new Thickness(18) };
        stack.Children.Add(new TextBlock
        {
            Text = T.Get("Movies.TmdbKeyHint"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var input = new TextBox { Height = 30, Text = current ?? string.Empty };
        stack.Children.Add(input);

        var status = new TextBlock
        {
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = System.Windows.Media.Brushes.Gray
        };
        stack.Children.Add(status);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 10, 0, 0)
        };
        var getKey = new Button
        {
            Content = T.Get("Movies.TmdbGetKey"),
            Padding = new Thickness(10, 4, 10, 4)
        };
        getKey.Click += (_, _) => OpenExternal("https://www.themoviedb.org/settings/api");
        var test = new Button
        {
            Content = T.Get("Movies.TmdbTest"),
            Padding = new Thickness(10, 4, 10, 4),
            Margin = new Thickness(8, 0, 0, 0)
        };
        test.Click += async (_, _) =>
        {
            var key = input.Text.Trim();
            if (key.Length == 0)
            {
                status.Text = T.Get("Movies.TmdbInvalid");
                return;
            }

            status.Text = T.Get("Movies.TmdbTesting");
            test.IsEnabled = false;
            try
            {
                var valid = await _services.TmdbVod.VerifyKeyAsync(key);
                status.Text = valid ? T.Get("Movies.TmdbValid") : T.Get("Movies.TmdbInvalid");
            }
            catch (Exception)
            {
                status.Text = T.Get("Movies.TmdbInvalid");
            }
            finally
            {
                test.IsEnabled = true;
            }
        };
        actions.Children.Add(getKey);
        actions.Children.Add(test);
        stack.Children.Add(actions);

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

        return dialog.ShowDialog() == true ? input.Text : null;
    }

    private static void OpenExternal(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url)
            {
                UseShellExecute = true
            });
        }
        catch (Exception)
        {
            // A missing browser must not break the settings flow.
        }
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

    /// <summary>Presents a title in the persistent detail pane (artwork/name/meta/plot).
    /// Presentation only: activation still goes through ShowDetail/PlayAsync as before;
    /// Android's wide pane embeds video here, which on Windows belongs to the player.</summary>
    private void ShowPreview(VodTitle title)
    {
        _previewTitle = title;
        // Android selected marker follows the pane's title (openItem in two-pane).
        foreach (var card in _cards)
        {
            card.SelectedVisible = card.Title.Key == title.Key
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        PreviewScroll.Visibility = Visibility.Visible;
        VodArtwork.SetUrl(PreviewArtwork, title.BackdropUrl ?? title.PosterUrl);
        PreviewName.Text = title.Name;

        var meta = new List<string>();
        if (title.Year is { } year && year > 0)
        {
            meta.Add(year.ToString(CultureInfo.CurrentCulture));
        }

        var genres = VodCard.ParseGenres(title.GenresJson);
        if (genres.Count > 0)
        {
            meta.Add(string.Join(" · ", genres.Take(3)));
        }

        if (title.Rating is { } rating && rating > 0)
        {
            meta.Add("★ " + rating.ToString("0.0", CultureInfo.CurrentCulture));
        }

        if (title.DurationSecs is { } secs && secs >= 60)
        {
            meta.Add(TimeSpan.FromSeconds(secs).ToString(@"h\:mm"));
        }

        PreviewMeta.Text = string.Join(" · ", meta);
        PreviewMeta.Visibility = meta.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        PreviewPlot.Text = title.Plot ?? string.Empty;
        PreviewPlot.Visibility = string.IsNullOrWhiteSpace(title.Plot) ? Visibility.Collapsed : Visibility.Visible;

        // Series: the pane action opens the episodes (the existing detail overlay), and the
        // episode list itself is presented right here (Android wide pane behavior adapted to
        // the preserved Windows activation contract).
        PreviewPlayText.Text = T.Get(title.Kind == VodKind.Series ? "Movies.OpenEpisodes" : "Movies.Play");
        var generation = ++_previewGeneration;
        _previewEpisodes.Clear();
        _previewResumeSecs.Clear();
        if (title.Kind == VodKind.Series)
        {
            _ = LoadPreviewEpisodesAsync(title, generation);
        }
    }

    private async Task LoadPreviewEpisodesAsync(VodTitle title, int generation)
    {
        try
        {
            var episodes = await _services.VodLibrary.ListEpisodesAsync(title.Key).ConfigureAwait(true);
            if (generation != _previewGeneration || !ReferenceEquals(_previewTitle, title))
            {
                return;
            }

            var resumes = await Task.WhenAll(
                episodes.Select(episode => GetResumeSecondsSafeAsync(title, episode))).ConfigureAwait(true);
            if (generation != _previewGeneration || !ReferenceEquals(_previewTitle, title))
            {
                return;
            }

            _previewResumeSecs.Clear();
            for (var i = 0; i < episodes.Count; i++)
            {
                _previewResumeSecs[episodes[i].NativeId] = resumes[i];
            }

            _previewEpisodes.Clear();
            foreach (var episode in episodes)
            {
                _previewEpisodes.Add(new EpisodeCard(
                    episode,
                    episode.Name,
                    episode.EpisodeNumber.ToString(CultureInfo.CurrentCulture),
                    episode.StillUrl,
                    episode.SeasonNumber == 0
                        ? T.Get("Movies.Special")
                        : "S" + episode.SeasonNumber.ToString(CultureInfo.CurrentCulture)));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load preview episodes.", ex);
        }
    }

    private async Task<long> GetResumeSecondsSafeAsync(VodTitle series, VodEpisode episode)
    {
        try
        {
            return await _services.VodLibrary.GetResumeSecondsAsync(series.Key.Value + ":" + episode.NativeId)
                .ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load episode resume position.", ex);
            return 0;
        }
    }

    private void RebuildPreviewEpisodeRows()
    {
        PreviewEpisodesHost.Children.Clear();
        PreviewEpisodesTitle.Visibility = _previewEpisodes.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        string? lastSeason = null;
        foreach (var card in _previewEpisodes)
        {
            if (card.SeasonLabel != lastSeason)
            {
                lastSeason = card.SeasonLabel;
                PreviewEpisodesHost.Children.Add(new TextBlock
                {
                    Text = card.SeasonLabel,
                    FontSize = 11.5,
                    FontWeight = FontWeights.Bold,
                    Foreground = (System.Windows.Media.Brush)FindResource("MutedTextBrush"),
                    Margin = new Thickness(0, 10.8, 0, 3.6),
                });
            }

            PreviewEpisodesHost.Children.Add(CreatePreviewEpisodeRow(card));
        }
    }

    private Border CreatePreviewEpisodeRow(EpisodeCard card)
    {
        var episode = card.Episode;
        var resumeSecs = _previewResumeSecs.TryGetValue(episode.NativeId, out var secs) ? secs : 0;
        var durationSecs = episode.DurationSecs ?? 0;
        var progress = durationSecs > 0 && resumeSecs > 0
            ? Math.Clamp(resumeSecs * 100.0 / durationSecs, 0, 100)
            : 0;

        var still = new System.Windows.Controls.Image
        {
            Width = StageMetrics.Dp(StageMetrics.VodEpisodeStillWDp),
            Height = StageMetrics.Dp(StageMetrics.VodEpisodeStillHDp),
            Stretch = Stretch.UniformToFill,
        };
        VodArtwork.SetUrl(still, card.StillUrl);
        VodArtwork.SetDecodeWidth(still, 144);
        var stillBorder = new Border
        {
            Width = StageMetrics.Dp(StageMetrics.VodEpisodeStillWDp),
            Height = StageMetrics.Dp(StageMetrics.VodEpisodeStillHDp),
            CornerRadius = new CornerRadius(StageMetrics.Dp(10)),
            ClipToBounds = true,
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x11, 0x1A, 0x1E)),
            VerticalAlignment = VerticalAlignment.Top,
            Child = still,
        };

        var lineParts = new List<string>();
        if (durationSecs >= 60)
        {
            lineParts.Add(TimeSpan.FromSeconds(durationSecs).ToString(@"h\:mm"));
        }

        var progressBar = new System.Windows.Controls.ProgressBar
        {
            Value = progress,
            Maximum = 100,
            Height = 2.4,
            Width = 84,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 3.6, 0, 0),
            Foreground = (System.Windows.Media.Brush)FindResource("AccentBrush"),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Visibility = progress > 0.5 ? Visibility.Visible : Visibility.Collapsed,
        };

        var text = new StackPanel
        {
            Margin = new Thickness(StageMetrics.Dp(11), 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        text.Children.Add(new TextBlock
        {
            Text = $"{card.EpisodeNumber}. {card.Name}",
            FontSize = 13.5,
            FontWeight = FontWeights.Bold,
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        if (lineParts.Count > 0)
        {
            text.Children.Add(new TextBlock
            {
                Text = string.Join(" · ", lineParts),
                FontSize = 12,
                FontWeight = FontWeights.Medium,
                Foreground = (System.Windows.Media.Brush)FindResource("MutedTextBrush"),
                Margin = new Thickness(0, 1.8, 0, 0),
            });
        }

        if (!string.IsNullOrWhiteSpace(episode.Plot))
        {
            text.Children.Add(new TextBlock
            {
                Text = episode.Plot,
                FontSize = 11,
                FontWeight = FontWeights.Medium,
                Foreground = (System.Windows.Media.Brush)FindResource("DimTextBrush"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 1.8, 0, 0),
            });
        }

        text.Children.Add(progressBar);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(stillBorder);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var row = new Border
        {
            Style = (Style)FindResource("VodCardBorder"),
            Height = StageMetrics.Dp(StageMetrics.VodEpisodeRowHeightDp),
            Padding = new Thickness(StageMetrics.Dp(12), StageMetrics.Dp(10), StageMetrics.Dp(12), 0),
            CornerRadius = StageMetrics.RowRadius,
            Focusable = true,
            Cursor = System.Windows.Input.Cursors.Hand,
            Child = grid,
        };
        row.MouseLeftButtonUp += (_, _) =>
        {
            if (_previewTitle is { } series)
            {
                ShowDetail(series);
            }
        };
        System.Windows.Automation.AutomationProperties.SetName(row, $"{card.EpisodeNumber}. {card.Name}");
        row.KeyDown += OnPreviewEpisodeKeyDown;
        return row;
    }

    private void OnPreviewEpisodeKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not Border current)
        {
            return;
        }

        if (e.Key is Key.Enter or Key.Space)
        {
            if (ReferenceEquals(Keyboard.FocusedElement, current) && _previewTitle is { } series)
            {
                e.Handled = true;
                ShowDetail(series);
            }

            return;
        }

        var delta = e.Key switch
        {
            Key.Up => -1,
            Key.Down => 1,
            _ => 0,
        };
        if (delta == 0)
        {
            return;
        }

        e.Handled = true;
        var rows = PreviewEpisodesHost.Children.OfType<Border>().ToList();
        var index = rows.IndexOf(current);
        var target = index + delta;
        if (index >= 0 && target >= 0 && target < rows.Count)
        {
            rows[target].Focus();
        }
    }

    private void ResetPreview()
    {
        _previewTitle = null;
        foreach (var card in _cards)
        {
            card.SelectedVisible = Visibility.Collapsed;
        }
        _previewGeneration++;
        _previewEpisodes.Clear();
        PreviewPlaceholder.Visibility = Visibility.Visible;
        PreviewScroll.Visibility = Visibility.Collapsed;
    }

    private void OnPreviewPlayClick(object sender, RoutedEventArgs e)
    {
        if (_previewTitle is { } title)
        {
            ShowDetail(title);
        }
    }

    private void ShowDetail(VodTitle title)
    {
        if (_services.GeneralSettings.GetBool("browse_last_item"))
        {
            _ = PersistLastItemAsync(title.Key.Value);
        }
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
            trailer: item => PlayTrailerAsync(item),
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
            // Capture the watching profile once: resolution below awaits the network, and a switch
            // meanwhile must not redirect resume/history/progress into the new profile.
            var profileId = _services.VodLibrary.ProfileId;
            var resume = startSeconds < 0
                ? await _services.VodLibrary.GetResumeSecondsAsync(title.Key.Value, profileId)
                : startSeconds;
            var playback = await _services.VodPlaybackResolver.ResolveAsync(
                title.StreamUrl, movieId: title.Kind == VodKind.Movie ? title.Key.NativeId : null, httpHeaders: title.HttpHeaders);
            await _services.VodLibrary.RecordHistoryAsync(title, profileId);
            PlaybackRequested?.Invoke(this, new VodPlaybackRequest(
                playback,
                title.Name,
                title.Key.Value,
                resume,
                snapshot => SaveProgress(title.Key.Value, snapshot, profileId),
                ct => _services.VodPlaybackResolver.ResolveAsync(
                    title.StreamUrl, ct, movieId: title.Kind == VodKind.Movie ? title.Key.NativeId : null, httpHeaders: title.HttpHeaders),
                TrackKey: $"{title.Key.SourceId}:{(title.Kind == VodKind.Movie ? "MOVIE" : "EPISODE")}:{title.Key.NativeId}"));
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
            var profileId = _services.VodLibrary.ProfileId;
            var itemKey = series.Key.Value + ":" + episode.NativeId;
            var resume = startSeconds > 0
                ? startSeconds
                : await _services.VodLibrary.GetResumeSecondsAsync(itemKey, profileId);
            var playback = await _services.VodPlaybackResolver.ResolveAsync(episode.StreamUrl, isEpisode: true, episodeNumber: episode.EpisodeNumber, httpHeaders: episode.HttpHeaders);
            await _services.VodLibrary.RecordHistoryAsync(series, profileId);
            var next = await FindNextEpisodeAsync(series, episode);
            PlaybackRequested?.Invoke(this, new VodPlaybackRequest(
                playback,
                $"{series.Name} · {episode.Name}",
                itemKey,
                resume,
                snapshot => SaveProgress(itemKey, snapshot, profileId),
                ct => _services.VodPlaybackResolver.ResolveAsync(episode.StreamUrl, ct, isEpisode: true, episodeNumber: episode.EpisodeNumber, httpHeaders: episode.HttpHeaders),
                next is null ? null : async _ =>
                {
                    await PlayEpisodeAsync(series, next, 0);
                    return true;
                },
                TrackKey: $"{series.Key.SourceId}:EPISODE:{series.Key.NativeId}"));
        }
        catch (Exception ex)
        {
            StatusMessage?.Invoke(this, ex.Message);
        }
    }

    private async Task<VodEpisode?> FindNextEpisodeAsync(VodTitle series, VodEpisode episode)
    {
        var episodes = await _services.VodLibrary.ListEpisodesAsync(series.Key);
        for (var i = 0; i < episodes.Count - 1; i++)
        {
            if (string.Equals(episodes[i].NativeId, episode.NativeId, StringComparison.Ordinal))
            {
                return episodes[i + 1];
            }
        }

        return null;
    }

    private async Task PlayTrailerAsync(VodTitle title, CancellationToken ct = default)
    {
        try
        {
            var metadata = await _services.VodLibraryStore.GetMetadataAsync(title.Key.Value, ct);
            var key = TrailerKeys.FirstValidKey(metadata?.TrailerKey);

            if (key is null &&
                string.Equals(_services.VodLibrary.MetadataSource, "tmdb", StringComparison.OrdinalIgnoreCase))
            {
                await _services.VodLibrary.RefreshMetadataAsync(title, ct);
                metadata = await _services.VodLibraryStore.GetMetadataAsync(title.Key.Value, ct);
                key = TrailerKeys.FirstValidKey(metadata?.TrailerKey);
            }

            if (key is null)
            {
                StatusMessage?.Invoke(this, T.Get("Movies.NoTrailer"));
                return;
            }

            var url = "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(key);
            PlaybackRequested?.Invoke(this, new VodPlaybackRequest(
                new ResolvedPlayback(url, null, null),
                title.Name + " · " + T.Get("Movies.Trailer"),
                title.Key.Value + ":trailer",
                0,
                _ => { },
                null,
                ForceInternalPlayer: true));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to play trailer", ex);
            StatusMessage?.Invoke(this, T.Get("Common.Error", ex.Message));
        }
    }

    private async Task EnqueueDownloadAsync(VodTitle title)
    {
        if (string.IsNullOrWhiteSpace(title.StreamUrl) || title.StreamUrl.StartsWith("stalkervod:", StringComparison.Ordinal))
        {
            StatusMessage?.Invoke(this, T.Get("Movies.DownloadUnavailable"));
            return;
        }

        await _services.VodDownload.EnqueueAsync(
            title.Key.Value,
            title.Name,
            title.StreamUrl,
            provider: title.ProviderName);
        StatusMessage?.Invoke(this, T.Get("Movies.DownloadQueued"));
    }

    private async void SaveProgress(string itemKey, VodPlaybackSnapshot snapshot, long profileId)
    {
        if (snapshot.DurationMs <= 0)
        {
            return;
        }

        try
        {
            // Finished means the Core end tolerance, not a percentage: clearing at 95% threw away
            // the resume point minutes early, and a mid-stream drop (EndReached with position far
            // from the end) keeps its position instead of being marked watched.
            if (VodEndPolicy.ReachedEnd(snapshot.DurationMs, snapshot.PositionMs))
            {
                await _services.VodLibrary.ClearProgressAsync(itemKey, profileId).ConfigureAwait(true);
            }
            else
            {
                await _services.VodLibrary.SaveProgressAsync(itemKey, snapshot.PositionMs, snapshot.DurationMs, profileId).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save VOD progress.", ex);
            return;
        }

        // The detail underneath the player computed its Resume label when it opened;
        // refresh it now that the saved position changed (also covers the clear above).
        if (_detail is not null)
        {
            await _detail.RefreshResumeAsync().ConfigureAwait(true);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        TitleText.Text = T.Get(_kind == VodKind.Movie ? "Movies.Title" : "Series.Title");
        SortLabel.Text = T.Get(_sort switch
        {
            VodSort.Name => "Movies.SortName",
            VodSort.Rating => "Movies.SortRating",
            VodSort.Added => "Movies.SortAdded",
            _ => "Movies.SortProvider",
        });
        SearchPlaceholder.Text = T.Get(_kind == VodKind.Movie ? "Movies.SearchPlaceholder" : "Series.SearchPlaceholder");
        _ = RefreshAsync();
    }
}
