using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using Brush = System.Windows.Media.Brush;
using GuideRequest = OwnTV.Core.Ports.GuideWindow;
using Panel = System.Windows.Controls.Panel;
using ScrollBar = System.Windows.Controls.Primitives.ScrollBar;
using TextSearch = OwnTV.Core.TextSearch;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// The programme guide: channels down the left, time across the top. The data is the cached
/// Stalker EPG; the shape follows the mobile guide's grid (ruler, now line, gap cells).
/// </summary>
public partial class GuideView : UserControl
{
    private static readonly TimeSpan Tick = TimeSpan.FromMinutes(30);
    private const double WheelHorizontalStep = 120.0;

    public static readonly DependencyProperty GuideRowHeightProperty = DependencyProperty.Register(
        nameof(GuideRowHeight), typeof(double), typeof(GuideView), new PropertyMetadata(54.0));

    public static readonly DependencyProperty GuideCellHeightProperty = DependencyProperty.Register(
        nameof(GuideCellHeight), typeof(double), typeof(GuideView), new PropertyMetadata(50.0));

    public double GuideRowHeight
    {
        get => (double)GetValue(GuideRowHeightProperty);
        private set => SetValue(GuideRowHeightProperty, value);
    }

    public double GuideCellHeight
    {
        get => (double)GetValue(GuideCellHeightProperty);
        private set => SetValue(GuideCellHeightProperty, value);
    }

    private readonly AppServices _services;
    private readonly DispatcherTimer _searchTimer;
    private readonly List<GuideCell> _cells = [];
    private readonly List<CategoryChoice> _categories = [];
    private CancellationTokenSource? _refreshCts;
    private CancellationTokenSource? _loadCts;
    private ScrollViewer? _channelScroller;
    private ScrollViewer? _rowScroller;
    private DateTimeOffset _windowStart;
    private DateTimeOffset _windowEnd;
    private DateTimeOffset? _lastUpdated;
    private GuideCell? _selected;
    private double _minuteWidth = 2.8;
    private int _dayOffset;
    private bool _loadedOnce;
    private bool _followApplied;
    private bool _suppressDayChange;
    private bool _suppressCategoryChange;
    private bool _syncing;
    private bool _scrollHooked;
    private string? _guideSettingsStamp;
    private ScrollBar? _pageScrollBar;
    private readonly DispatcherTimer _wheelTimer;
    private double _wheelTarget;
    private double _horizontalWheelTarget;
    private bool _wheelHorizontal;

    private static TranslationSource T => TranslationSource.Instance;

    /// <summary>Raised when a catch-up programme should play inside the main window.</summary>
    public event EventHandler<(string Url, string Title)>? CatchupRequested;

    /// <summary>Raised when the guide asks to watch a catalogue channel live.</summary>
    public event EventHandler<Channel>? ChannelRequested;

    private sealed record CategoryChoice(long? Id, string Name);

    public GuideView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        ApplyGuideSize();
        ApplyGuideDensity();
        _guideSettingsStamp = GuideSettingsStamp();
        services.GeneralSettingsChanged += OnGeneralSettingsChanged;
        HideWithoutEpgCheck.IsChecked = services.UiPreferences.HideGuideChannelsWithoutEpg;

        _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _searchTimer.Tick += OnSearchTimerTick;
        _wheelTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnWheelTick, Dispatcher)
        {
            IsEnabled = false,
        };
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        SizeChanged += OnSizeChanged;
        T.LanguageChanged += OnLanguageChanged;
        StatusText.Text = T.Get("Common.Ready");
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        _suppressDayChange = true;
        DayPicker.SelectedDate = DateTime.Today;
        _suppressDayChange = false;
        _ = Dispatcher.BeginInvoke(WireScrollSync);
        _ = RefreshAsync();
    }

    /// <summary>Reloads categories, the sync stamp and the grid. Called when the shell opens the guide.</summary>
    public async Task RefreshAsync()
    {
        try
        {
            var current = CategoryCombo.SelectedItem as CategoryChoice;
            var categories = await _services.Categories.ListAsync(null, CancellationToken.None);
            _categories.Clear();
            _categories.Add(new CategoryChoice(null, T.Get("Guide.AllCategories")));
            foreach (var category in categories.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                _categories.Add(new CategoryChoice(category.Id, category.Name));
            }

            CategoryCombo.ItemsSource = _categories.ToList();
            _suppressCategoryChange = true;
            CategoryCombo.SelectedItem = current is null
                ? _categories[0]
                : _categories.FirstOrDefault(c => c.Id == current.Id) ?? _categories[0];
            _suppressCategoryChange = false;

            _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
            UpdateUpdatedText();
            await LoadAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to refresh guide", ex);
            StatusText.Text = T.Get("Guide.LoadFailed", ex.Message);
        }
    }

    private async Task LoadAsync()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        var cts = new CancellationTokenSource();
        _loadCts = cts;

        try
        {
            ComputeWindow();
            var categoryId = (CategoryCombo.SelectedItem as CategoryChoice)?.Id;
            var search = string.IsNullOrWhiteSpace(SearchBox.Text) ? null : SearchBox.Text.Trim();
            var programmeSearch = string.IsNullOrWhiteSpace(ProgrammeSearchBox.Text)
                ? null
                : ProgrammeSearchBox.Text.Trim();
            var foldedSearch = TextSearch.Fold(programmeSearch);
            var channels = await _services.Channels.ListGuideChannelsAsync(
                categoryId, search, cts.Token).ConfigureAwait(true);

            var byKey = new Dictionary<string, List<Programme>>(StringComparer.Ordinal);
            var matchedKeys = new HashSet<string>(StringComparer.Ordinal);
            if (channels.Count > 0)
            {
                var keys = channels.Select(c => c.EpgKey).Distinct(StringComparer.Ordinal).ToArray();
                var programmes = await _services.Programmes.ListAsync(
                    new GuideRequest(keys, _windowStart, _windowEnd), cts.Token).ConfigureAwait(true);
                foreach (var programme in programmes)
                {
                    if (!byKey.TryGetValue(programme.ChannelKey, out var list))
                    {
                        byKey[programme.ChannelKey] = list = [];
                    }

                    list.Add(programme);
                    if (foldedSearch.Length > 0 &&
                        TextSearch.MatchesFolded(foldedSearch, programme.Title, programme.Description))
                    {
                        matchedKeys.Add(programme.ChannelKey);
                    }
                }
            }

            cts.Token.ThrowIfCancellationRequested();
            var byEpg = new Dictionary<string, List<GuideChannel>>(StringComparer.Ordinal);
            foreach (var channel in channels)
            {
                if (!byEpg.TryGetValue(channel.EpgKey, out var variants))
                {
                    byEpg[channel.EpgKey] = variants = [];
                }

                variants.Add(channel);
            }

            var width = CanvasWidth;
            var hideEmpty = HideWithoutEpgCheck.IsChecked == true;
            var rows = byEpg.Values
                .Where(variants =>
                {
                    var key = variants[0].EpgKey;
                    return foldedSearch.Length > 0
                        ? matchedKeys.Contains(key)
                        : !hideEmpty || byKey.ContainsKey(key);
                })
                .Select(variants =>
                {
                    var group = new GuideGroup(variants)
                    {
                        LogosVisible = _services.GeneralSettings.GetBool("channel_logos"),
                    };
                    return new GuideRow
                    {
                        Group = group,
                        CanvasWidth = width,
                        Cells = BuildCells(group, byKey.GetValueOrDefault(group.EpgKey), foldedSearch)
                    };
                })
                .ToList();

            _cells.Clear();
            foreach (var row in rows)
            {
                _cells.AddRange(row.Cells);
            }

            ChannelList.ItemsSource = rows;
            RowList.ItemsSource = rows;
            TimeContent.Width = width;
            Ruler.Width = width;
            DrawRuler();
            UpdateNowLine();
            if (!_followApplied && _dayOffset == 0 && _services.GeneralSettings.GetBool("guide_follow_live"))
            {
                _followApplied = true;
                _ = Dispatcher.BeginInvoke(() =>
                {
                    var now = DateTimeOffset.Now;
                    ComputeWindow();
                    TimeScroll.ScrollToHorizontalOffset(Math.Max(0, X(now) - TimeScroll.ViewportWidth / 2));
                    UpdateNowLine();
                });
            }
            RestoreSelection();
            _ = Dispatcher.BeginInvoke(new Action(UpdatePageScrollBar));

            var updated = _lastUpdated is null
                ? T.Get("Guide.NeverUpdated")
                : T.Get("Guide.UpdatedAt", _lastUpdated.Value.ToLocalTime());
            StatusText.Text = rows.Count == 0
                ? T.Get("Guide.NoGuideRows", updated)
                : T.Get("Guide.Programmes", _cells.Count(c => c.Programme is not null),
                    T.Get("Guide.AllChannels"), _windowStart.ToLocalTime().DateTime, updated);
            CountText.Text = T.Get("Guide.ChannelsShown", rows.Count);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer day/category/search selection.
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load guide", ex);
            StatusText.Text = T.Get("Guide.LoadFailed", ex.Message);
        }
    }

    private double CanvasWidth => Math.Max(
        240, Math.Ceiling((_windowEnd - _windowStart).TotalMinutes * _minuteWidth));

    private double X(DateTimeOffset instant) =>
        (instant - _windowStart).TotalMinutes * _minuteWidth;

    private void ComputeWindow()
    {
        var day = DateTime.Today.AddDays(_dayOffset);
        if (_dayOffset == 0)
        {
            var recent = DateTime.Now.AddHours(-1);
            var start = new DateTime(recent.Year, recent.Month, recent.Day, recent.Hour,
                recent.Minute < 30 ? 0 : 30, 0, DateTimeKind.Local);
            _windowStart = new DateTimeOffset(start);
        }
        else
        {
            _windowStart = new DateTimeOffset(day);
        }

        _windowEnd = new DateTimeOffset(day.AddDays(1));
    }

    private IReadOnlyList<GuideCell> BuildCells(
        GuideGroup group,
        IReadOnlyList<Programme>? programmes,
        string foldedSearch)
    {
        var cells = new List<GuideCell>();
        var now = DateTimeOffset.Now;
        var cursor = _windowStart;

        foreach (var programme in (programmes ?? []).OrderBy(p => p.StartUtc))
        {
            var start = programme.StartUtc < _windowStart ? _windowStart : programme.StartUtc;
            var end = programme.EndUtc > _windowEnd ? _windowEnd : programme.EndUtc;
            if (end <= cursor)
            {
                continue;
            }

            if (start > cursor)
            {
                cells.Add(Gap(group, cursor, start));
            }

            var from = start > cursor ? start : cursor;
            cells.Add(new GuideCell
            {
                Group = group,
                X = X(from),
                Width = Math.Max(8, X(end) - X(from)),
                Programme = programme,
                IsNow = programme.StartUtc <= now && now < programme.EndUtc,
                IsPast = programme.EndUtc <= now,
                IsMatch = foldedSearch.Length > 0 &&
                    TextSearch.MatchesFolded(foldedSearch, programme.Title, programme.Description)
            });
            cursor = end;
        }

        if (cursor < _windowEnd)
        {
            cells.Add(Gap(group, cursor, _windowEnd));
        }

        return cells;
    }

    private GuideCell Gap(GuideGroup group, DateTimeOffset from, DateTimeOffset to) => new()
    {
        Group = group,
        X = X(from),
        Width = Math.Max(8, X(to) - X(from))
    };

    private void DrawRuler()
    {
        Ruler.Children.Clear();
        for (var instant = Ceil(_windowStart, Tick); instant < _windowEnd; instant += Tick)
        {
            var label = new TextBlock
            {
                Text = instant.ToLocalTime().ToString("HH:mm"),
                FontSize = 11,
                Foreground = FindResource("DimTextBrush") as Brush
            };
            Canvas.SetLeft(label, X(instant));
            Canvas.SetTop(label, 6);
            Ruler.Children.Add(label);
        }

        var now = DateTimeOffset.Now;
        if (now < _windowStart || now >= _windowEnd)
        {
            return;
        }

        var chip = new Border
        {
            Background = FindResource("AccentBrush") as Brush,
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(5, 1, 5, 1)
        };
        chip.Child = new TextBlock
        {
            Text = now.ToLocalTime().ToString("HH:mm"),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = FindResource("AppBackgroundBrush") as Brush
        };
        Canvas.SetLeft(chip, Math.Max(0, X(now) - 16));
        Canvas.SetTop(chip, 2);
        Panel.SetZIndex(chip, 3);
        Ruler.Children.Add(chip);
    }

    private static DateTimeOffset Ceil(DateTimeOffset instant, TimeSpan step)
    {
        var remainder = instant.TimeOfDay.Ticks % step.Ticks;
        return remainder == 0 ? instant : instant.AddTicks(step.Ticks - remainder);
    }

    private void UpdateNowLine()
    {
        var now = DateTimeOffset.Now;
        if (now < _windowStart || now >= _windowEnd)
        {
            NowLine.Visibility = Visibility.Collapsed;
            return;
        }

        NowLine.Visibility = Visibility.Visible;
        NowLine.Margin = new Thickness(Math.Max(0, X(now) - 1), 0, 0, 0);
    }

    private void RestoreSelection()
    {
        if (_selected?.Programme is not null)
        {
            var match = _cells.FirstOrDefault(cell =>
                cell.Programme is not null &&
                cell.Group.EpgKey == _selected.Group.EpgKey &&
                cell.Programme.StartUtc == _selected.Programme.StartUtc);
            if (match is not null)
            {
                _selected = match;
                match.IsSelected = true;
                ShowDetails(match);
                return;
            }
        }

        if (_selected is not null)
        {
            _selected.IsSelected = false;
            _selected = null;
        }

        GuideTopBlock.Visibility = Visibility.Collapsed;
    }

    private void ShowDetails(GuideCell cell)
    {
        var programme = cell.Programme;
        if (programme is null)
        {
            return;
        }

        // Mobile top block (GuideTopBlock): thumb logo + channel line, eyebrow, title,
        // details, description, Watch/Catchup actions (existing Windows actions mapped
        // onto the Mobile layout; no reminder/record features are invented here).
        TopTitle.Text = programme.Title;
        TopEyebrow.Text = ProgrammeEyebrow(programme);
        TopDetails.Text = cell.Group.DisplayName;
        TopDetails.Visibility = string.IsNullOrWhiteSpace(TopDetails.Text) ? Visibility.Collapsed : Visibility.Visible;
        TopDescription.Text = programme.Description ?? string.Empty;
        TopDescription.Visibility = string.IsNullOrWhiteSpace(TopDescription.Text) ? Visibility.Collapsed : Visibility.Visible;
        TopChannelLine.Text = string.IsNullOrEmpty(cell.Group.NumberText)
            ? cell.Group.DisplayName
            : $"{cell.Group.NumberText} · {cell.Group.DisplayName}";
        ChannelLogo.SetRequest(TopLogoImage, cell.Group.Logo);
        CatchupButton.IsEnabled = _services.GeneralSettings.GetBool("guide_catchup") &&
            !string.IsNullOrWhiteSpace(programme.CatchupUrl);
        GuideTopBlock.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Mobile programmeEyebrow (GuideScreen.kt:832-844): "Live now · range · length",
    /// "Starts in N min · range · length", or just the range once it has aired. Windows
    /// has localized strings only for some parts, so the lead words are localized where
    /// a Guide string exists and the range/duration follow the Mobile shape.
    /// </summary>
    private static string ProgrammeEyebrow(Programme programme)
    {
        var now = DateTimeOffset.Now;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        string Format(DateTimeOffset instant) =>
            instant.ToLocalTime().ToString("h:mm tt", culture);
        var range = $"{Format(programme.StartUtc)} – {Format(programme.EndUtc)}";
        var lengthMinutes = (int)((programme.EndUtc - programme.StartUtc).TotalMinutes);
        var length = lengthMinutes > 0 ? $"{lengthMinutes} min" : null;
        var lead = programme.StartUtc > now
            ? $"Starts in {(int)Math.Ceiling((programme.StartUtc - now).TotalMinutes)} min"
            : programme.EndUtc > now ? "Live now" : null;
        return string.Join(" · ", new[] { lead, range, length }.Where(part => !string.IsNullOrEmpty(part)));
    }

    private void UpdateUpdatedText() => UpdatedText.Text = _lastUpdated is null
        ? T.Get("Guide.NeverUpdated")
        : T.Get("Guide.UpdatedAt", _lastUpdated.Value.ToLocalTime());

    private void UpdateDayButtons()
    {
        var normal = (Style)FindResource("GuideToolButton");
        var active = (Style)FindResource("GuideToolButtonActive");
        YesterdayButton.Style = _dayOffset == -1 ? active : normal;
        TodayButton.Style = _dayOffset == 0 ? active : normal;
        TomorrowButton.Style = _dayOffset == 1 ? active : normal;
    }

    private void SetDay(int offset)
    {
        _dayOffset = Math.Clamp(offset, -7, 14);
        _suppressDayChange = true;
        DayPicker.SelectedDate = DateTime.Today.AddDays(_dayOffset);
        _suppressDayChange = false;
        UpdateDayButtons();
        _ = LoadAsync();
    }

    private void OnYesterday(object sender, RoutedEventArgs e) => SetDay(-1);

    private void OnToday(object sender, RoutedEventArgs e) => SetDay(0);

    private void OnTomorrow(object sender, RoutedEventArgs e) => SetDay(1);

    private void OnDayChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressDayChange || DayPicker.SelectedDate is not { } date)
        {
            return;
        }

        _dayOffset = Math.Clamp((date.Date - DateTime.Today).Days, -7, 14);
        UpdateDayButtons();
        _ = LoadAsync();
    }

    private void OnNow(object sender, RoutedEventArgs e)
    {
        SetDay(0);
        _ = Dispatcher.BeginInvoke(() =>
        {
            var now = DateTimeOffset.Now;
            ComputeWindow();
            TimeScroll.ScrollToHorizontalOffset(Math.Max(0, X(now) - TimeScroll.ViewportWidth / 2));
            UpdateNowLine();
        });
    }

    private void OnCategoryChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_suppressCategoryChange && _loadedOnce)
        {
            _ = LoadAsync();
        }
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!_loadedOnce)
        {
            return;
        }

        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void OnSearchTimerTick(object? sender, EventArgs e)
    {
        _searchTimer.Stop();
        _ = LoadAsync();
    }

    private async void OnHideWithoutEpgChanged(object sender, RoutedEventArgs e)
    {
        if (!_loadedOnce)
        {
            return;
        }

        try
        {
            await _services.SaveUiPreferencesAsync(
                _services.UiPreferences with
                {
                    HideGuideChannelsWithoutEpg = HideWithoutEpgCheck.IsChecked == true
                });
            await LoadAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save guide preference", ex);
            StatusText.Text = T.Get("Guide.LoadFailed", ex.Message);
        }
    }

    private void OnCellClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (((Border)sender).DataContext is not GuideCell cell || cell.Programme is null)
        {
            return;
        }

        if (_selected is not null)
        {
            _selected.IsSelected = false;
        }

        _selected = cell;
        cell.IsSelected = true;
        ShowDetails(cell);
    }

    private void OnCloseDetails(object sender, RoutedEventArgs e)
    {
        if (_selected is not null)
        {
            _selected.IsSelected = false;
            _selected = null;
        }

        GuideTopBlock.Visibility = Visibility.Collapsed;
    }

    private void OnWatchChannel(object sender, RoutedEventArgs e)
    {
        if (_selected is { Programme: not null } cell)
        {
            WatchGroup(cell.Group);
        }
    }

    private void OnChannelRowClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is GuideRow row)
        {
            WatchGroup(row.Group);
        }
    }

    private void WatchGroup(GuideGroup group)
    {
        var channel = group.Variants.Count == 1
            ? group.Representative
            : ChooseChannel(group);
        if (channel is null)
        {
            return;
        }

        ChannelRequested?.Invoke(this, new Channel(
            channel.Id, channel.Name, channel.CategoryId,
            channel.StreamUrl, channel.LogoUrl, channel.IsRadio));
    }

    private GuideChannel? ChooseChannel(GuideGroup group)
    {
        var dialog = new ChannelChoiceWindow(group.Variants)
        {
            Owner = Window.GetWindow(this)
        };
        return dialog.ShowDialog() == true ? dialog.SelectedChannel : null;
    }

    private void OnWatchCatchup(object sender, RoutedEventArgs e)
    {
        if (_selected?.Programme is not { } programme)
        {
            return;
        }

        if (!_services.GeneralSettings.GetBool("guide_catchup"))
        {
            StatusText.Text = T.Get("Guide.CatchupDisabled");
            return;
        }

        if (string.IsNullOrWhiteSpace(programme.CatchupUrl))
        {
            StatusText.Text = T.Get("Guide.NoCatchup");
            return;
        }

        CatchupRequested?.Invoke(this, (
            programme.CatchupUrl!,
            $"{programme.Title} · {_selected.TimeRange}"));
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_refreshCts is not null)
        {
            StatusText.Text = T.Get("Common.Cancelling");
            _refreshCts.Cancel();
            return;
        }

        var settings = await _services.EpgSettingsStore.LoadAsync();
        if (string.IsNullOrWhiteSpace(settings.PortalUrl))
        {
            StatusText.Text = T.Get("Guide.PortalAddressRequired");
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.Mac))
        {
            StatusText.Text = T.Get("Guide.PortalMacRequired");
            return;
        }

        var portal = settings.PortalUrl.Trim().TrimEnd('/');
        var sources = await _services.Sources.ListAsync(CancellationToken.None);
        var source = sources.FirstOrDefault(candidate =>
            string.Equals(candidate.Kind, "stalker", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(candidate.Url?.Trim().TrimEnd('/'), portal, StringComparison.OrdinalIgnoreCase));
        if (source is null)
        {
            StatusText.Text = T.Get("Guide.NoMatchingSource");
            return;
        }

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        RefreshLabel.Text = T.Get("Common.Cancel");
        var progress = new Progress<EpgFetchProgress>(value =>
            StatusText.Text = T.Get("Guide.Refreshing", value.Completed, value.Total));
        try
        {
            ComputeWindow();
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(source.Id, _windowStart, _windowEnd, progress, cts.Token),
                cts.Token);
            _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
            UpdateUpdatedText();
            await LoadAsync();
            StatusText.Text = T.Get("Guide.Refreshed", result.Programmes, result.Channels);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = T.Get("Guide.RefreshCancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to refresh EPG", ex);
            StatusText.Text = T.Get("Guide.RefreshFailed", ex.Message);
        }
        finally
        {
            _refreshCts = null;
            RefreshLabel.Text = T.Get("Guide.RefreshShort");
        }
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_loadedOnce || TimeScroll.ViewportWidth <= 0)
        {
            return;
        }

        _ = Dispatcher.BeginInvoke(new Action(UpdatePageScrollBar));
        // Mobile parity (GuideGrid.kt:115,501): SPAN_MINUTES=120 — the grid area shows
        // exactly 120 minutes at the default density, so minuteWidth = area/120. The
        // guide_size setting (LayoutTransform on Root) still scales the whole surface.
        var width = Math.Clamp(TimeScroll.ViewportWidth / 120.0, 2.0, 20.0);
        if (Math.Abs(width - _minuteWidth) < 0.15)
        {
            return;
        }

        _minuteWidth = width;
        _ = LoadAsync();
    }

    private void WireScrollSync()
    {
        if (_scrollHooked)
        {
            return;
        }

        ChannelList.ApplyTemplate();
        RowList.ApplyTemplate();
        _channelScroller = FindScrollViewer(ChannelList);
        _rowScroller = FindScrollViewer(RowList);
        if (_channelScroller is null || _rowScroller is null)
        {
            return;
        }

        _channelScroller.ScrollChanged += OnChannelScrolled;
        _rowScroller.ScrollChanged += OnRowScrolled;
        _pageScrollBar = PageVerticalScrollBar;
        _pageScrollBar.ValueChanged += OnPageScrollBarValueChanged;
        UpdatePageScrollBar();
        _scrollHooked = true;
    }

    private void OnChannelScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_syncing || _rowScroller is null || e.VerticalChange == 0)
        {
            return;
        }

        _syncing = true;
        _rowScroller.ScrollToVerticalOffset(e.VerticalOffset);
        _syncing = false;
        UpdatePageScrollBar();
    }

    private void OnRowScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (_syncing || _channelScroller is null || e.VerticalChange == 0)
        {
            return;
        }

        _syncing = true;
        _channelScroller.ScrollToVerticalOffset(e.VerticalOffset);
        _syncing = false;
        UpdatePageScrollBar();
    }

    private void UpdatePageScrollBar()
    {
        if (_pageScrollBar is null || _rowScroller is null)
        {
            return;
        }

        var scrollable = _rowScroller.ScrollableHeight;
        _pageScrollBar.Visibility = scrollable > 0 ? Visibility.Visible : Visibility.Collapsed;
        _syncing = true;
        _pageScrollBar.Maximum = scrollable;
        _pageScrollBar.ViewportSize = _rowScroller.ViewportHeight;
        _pageScrollBar.Value = _rowScroller.VerticalOffset;
        _syncing = false;
    }

    private void OnPageScrollBarValueChanged(
        object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_syncing || _pageScrollBar is null)
        {
            return;
        }

        _syncing = true;
        _channelScroller?.ScrollToVerticalOffset(e.NewValue);
        _rowScroller?.ScrollToVerticalOffset(e.NewValue);
        _syncing = false;
        _wheelTimer.Stop();
        _wheelTarget = e.NewValue;
        _wheelHorizontal = false;
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var horizontal = (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.None
            && TimeScroll.ScrollableWidth > 0;
        if (!horizontal && (_rowScroller is null || _rowScroller.ScrollableHeight <= 0))
        {
            return;
        }

        e.Handled = true;
        if (_wheelHorizontal != horizontal || !_wheelTimer.IsEnabled)
        {
            _wheelTimer.Stop();
        }

        if (horizontal)
        {
            var baseOffset = _wheelTimer.IsEnabled
                ? _horizontalWheelTarget
                : TimeScroll.HorizontalOffset;
            _horizontalWheelTarget = Math.Clamp(
                baseOffset + (e.Delta / 120.0) * WheelHorizontalStep,
                0,
                TimeScroll.ScrollableWidth);
        }
        else
        {
            // Each notch advances exactly one channel row, even during an animation.
            var baseOffset = _wheelTimer.IsEnabled ? _wheelTarget : _rowScroller!.VerticalOffset;
            var row = Math.Round(baseOffset / GuideRowHeight, MidpointRounding.AwayFromZero)
                - Math.Sign(e.Delta);
            _wheelTarget = Math.Clamp(
                row * GuideRowHeight,
                0,
                _rowScroller!.ScrollableHeight);
        }

        _wheelHorizontal = horizontal;
        _wheelTimer.Start();
    }

    private void OnWheelTick(object? sender, EventArgs e)
    {
        if (_wheelHorizontal)
        {
            // The ruler width may change while filtering, so re-clamp the target.
            _horizontalWheelTarget = Math.Clamp(
                _horizontalWheelTarget, 0, TimeScroll.ScrollableWidth);
            var currentX = TimeScroll.HorizontalOffset;
            var nextX = currentX + ((_horizontalWheelTarget - currentX) * 0.28);
            if (Math.Abs(_horizontalWheelTarget - nextX) < 0.4)
            {
                nextX = _horizontalWheelTarget;
                _wheelTimer.Stop();
            }

            TimeScroll.ScrollToHorizontalOffset(nextX);
            return;
        }

        if (_rowScroller is null)
        {
            _wheelTimer.Stop();
            return;
        }

        // A filter may shrink the list mid-animation, so re-clamp the target.
        _wheelTarget = Math.Clamp(_wheelTarget, 0, _rowScroller.ScrollableHeight);
        var current = _rowScroller.VerticalOffset;
        var next = current + ((_wheelTarget - current) * 0.28);
        if (Math.Abs(_wheelTarget - next) < 0.4)
        {
            next = _wheelTarget;
            _wheelTimer.Stop();
        }

        _rowScroller.ScrollToVerticalOffset(next);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        if (root is ScrollViewer viewer)
        {
            return viewer;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var found = FindScrollViewer(VisualTreeHelper.GetChild(root, i));
            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => _ = Dispatcher.BeginInvoke(() =>
    {
        RefreshLabel.Text = T.Get(_refreshCts is null ? "Guide.RefreshShort" : "Common.Cancel");
        YesterdayButton.Content = T.Get("Guide.Yesterday");
        TodayButton.Content = T.Get("Guide.Today");
        TomorrowButton.Content = T.Get("Guide.Tomorrow");
        NowButton.Content = T.Get("Guide.Now");
        CloseDetailsButton.Content = T.Get("Guide.Close");
        WatchButton.Content = T.Get("Guide.WatchChannel");
        CatchupButton.Content = T.Get("Guide.WatchFromStart");
        if (_categories.Count > 0)
        {
            _categories[0] = _categories[0] with { Name = T.Get("Guide.AllCategories") };
            var selected = CategoryCombo.SelectedItem as CategoryChoice;
            CategoryCombo.ItemsSource = _categories.ToList();
            _suppressCategoryChange = true;
            CategoryCombo.SelectedItem = selected is null
                ? _categories[0]
                : _categories.FirstOrDefault(c => c.Id == selected.Id) ?? _categories[0];
            _suppressCategoryChange = false;
        }

        UpdateUpdatedText();
        if (IsLoaded)
        {
            _ = LoadAsync();
        }
    });

    private void OnGeneralSettingsChanged(object? sender, GeneralSettings settings)
    {
        var stamp = GuideSettingsStamp();
        if (stamp == _guideSettingsStamp)
        {
            return;
        }

        _guideSettingsStamp = stamp;
        ApplyGuideSize();
        ApplyGuideDensity();
        ApplyGuideLogos();
        if (IsLoaded)
        {
            _ = LoadAsync();
        }
    }

    private string GuideSettingsStamp() => string.Join("|",
        _services.GeneralSettings.GetInt("guide_size"),
        _services.GeneralSettings.GetInt("guide_density"),
        _services.GeneralSettings.GetBool("channel_logos"),
        _services.GeneralSettings.GetBool("guide_follow_live"),
        _services.GeneralSettings.GetBool("guide_catchup"));

    private void ApplyGuideSize()
    {
        var scale = Math.Clamp(_services.GeneralSettings.GetInt("guide_size"), 80, 150) / 100d;
        if (Root.LayoutTransform is ScaleTransform transform)
        {
            transform.ScaleX = scale;
            transform.ScaleY = scale;
        }
        else
        {
            Root.LayoutTransform = new ScaleTransform(scale, scale);
        }
    }

    private void ApplyGuideDensity()
    {
        var density = Math.Clamp(_services.GeneralSettings.GetInt("guide_density"), 70, 140) / 100d;
        GuideRowHeight = Math.Round(54 * density, MidpointRounding.AwayFromZero);
        GuideCellHeight = Math.Max(28, GuideRowHeight - 4);
    }

    private void ApplyGuideLogos()
    {
        var visible = _services.GeneralSettings.GetBool("channel_logos");
        if (ChannelList.ItemsSource is IEnumerable<GuideRow> rows)
        {
            foreach (var row in rows)
            {
                row.Group.LogosVisible = visible;
            }
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _searchTimer.Stop();
        _wheelTimer.Stop();
        _refreshCts?.Cancel();
        _loadCts?.Cancel();
        T.LanguageChanged -= OnLanguageChanged;
        _services.GeneralSettingsChanged -= OnGeneralSettingsChanged;
        if (_channelScroller is not null)
        {
            _channelScroller.ScrollChanged -= OnChannelScrolled;
        }

        if (_rowScroller is not null)
        {
            _rowScroller.ScrollChanged -= OnRowScrolled;
        }

        if (_pageScrollBar is not null)
        {
            _pageScrollBar.ValueChanged -= OnPageScrollBarValueChanged;
            _pageScrollBar = null;
        }

        _scrollHooked = false;
    }
}
