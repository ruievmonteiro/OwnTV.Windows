using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Media;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using Orientation = System.Windows.Controls.Orientation;
using Path = System.Windows.Shapes.Path;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Application preferences hosted inside the single main window.</summary>
public partial class SettingsView : UserControl
{
    private readonly AppServices _services;
    private EpgSettings _settings = new(null, null);
    private OverlayPreferences _overlay = OverlayPreferences.Default;
    private UiPreferences _ui = UiPreferences.Default;
    private bool _loadedOnce;
    private string? _route;
    private readonly HashSet<string> _pins = new(StringComparer.Ordinal)
    {
        "live_preview", "preview_sound", "channel_numbers", "hdr", "autoplay", "updates",
    };
    private bool _dataReady;
    private SourceRow? _testRow;
    private SourceTestResult? _testResult;
    private ConnectionLimitInfo? _testLimit;
    private CancellationTokenSource? _testCts;
    private readonly HashSet<long> _syncingSources = new();
    private readonly Dictionary<long, CancellationTokenSource> _resyncCts = new();
    private readonly HashSet<long> _deletingSources = new();
    private PlaylistPreferences _playlistPreferences = PlaylistPreferences.Default;

    private static TranslationSource T => TranslationSource.Instance;

    private sealed record SourceRow(
        long Id,
        string Name,
        string Kind = "",
        DateTimeOffset UpdatedAtUtc = default,
        string? Url = null,
        string? ImportOrigin = null,
        SourceCounts? Counts = null,
        bool IsSyncing = false,
        bool IsDeleting = false,
        bool IsDefault = false,
        PlaylistRefresh? Refresh = null,
        ChannelNameCleanupSettings? Cleanup = null);

    private sealed record PlaylistRefreshChoice(SourceRow Row, PlaylistRefresh Refresh);

    private sealed record CleanNamesState(SourceRow Row, bool Enabled, string Words);

    private sealed record EpgSourceRow(
        long Id,
        string Name,
        CheckBox Enable,
        TextBox Hours,
        CheckBox Logos,
        Button? Sync,
        TextBlock State,
        int Channels = 0,
        int Programmes = 0,
        DateTimeOffset? LastSyncUtc = null,
        EpgSyncStatus Status = EpgSyncStatus.NotSynced,
        int RefreshHours = 6);

    private sealed record EpgRefreshChoice(EpgSourceRow Row, int Hours);

    public SettingsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        T.LanguageChanged += OnLanguageChanged;
        _services.EpgChanged += OnEpgChanged;
        ShowRoot();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        _services.EpgChanged -= OnEpgChanged;
    }

    private void OnEpgChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        if (IsLoaded)
        {
            _ = LoadEpgSourcesAsync();
            _ = LoadInfoAsync();
        }
    });

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        _ui = _services.UiPreferences;

        _settings = await _services.EpgSettingsStore.LoadAsync();
        PortalBox.Text = _settings.PortalUrl ?? string.Empty;
        MacBox.Text = _settings.Mac ?? string.Empty;
        TokenBox.Text = _settings.Token ?? string.Empty;
        ChannelMapBox.Text = _settings.ChannelMap;
        StreamTemplateBox.Text = _settings.StreamTemplate;
        RefreshHoursBox.Text = _settings.RefreshHours.ToString(CultureInfo.InvariantCulture);

        _overlay = await _services.OverlaySettingsStore.LoadAsync();
        ClockEnabledCheck.IsChecked = _overlay.ClockEnabled;
        ClockFontSizeBox.Text = _overlay.ClockFontSize.ToString(CultureInfo.InvariantCulture);

        var filters = await _services.SourceFilterStore.LoadAsync();
        CategoryRegexBox.Text = filters.CategoryRegex;
        ShowHiddenCategoriesCheck.IsChecked = filters.ShowHiddenCategories;

        await LoadSourcesAsync();
        await LoadInfoAsync();
    }

    public async Task RefreshAsync()
    {
        await LoadSourcesAsync();
        await LoadInfoAsync();
        _dataReady = true;
        await RefreshDynamicRowsAsync();
        RenderCurrentPage();
    }

    // ---------------------------------------------------------------- Stage settings navigation

    private static bool IsSwitchOn(string value) =>
        value.Contains("Ativado", StringComparison.OrdinalIgnoreCase) ||
        value.Contains("On", StringComparison.OrdinalIgnoreCase);

    private static string OnOff(bool on) => on
        ? T.Get("Settings.EpgSources.On")
        : T.Get("Settings.EpgSources.Off");

    private static IEnumerable<SettingRowInfo> AllRows() => SettingsCatalog.Groups
        .Where(group => group.Slug != "quick")
        .SelectMany(group => group.Sections)
        .SelectMany(section => section.Rows);

    private SettingRowInfo? FindRow(string key) => AllRows().FirstOrDefault(row => row.Key == key);

    private void SetValue(string key, string value)
    {
        var row = FindRow(key);
        if (row is not null)
        {
            row.Value = value;
        }
    }

    private async Task RefreshDynamicRowsAsync()
    {
        if (!_dataReady)
        {
            return;
        }

        var sources = await _services.Sources.ListAsync(CancellationToken.None);
        SetValue("playlists", sources.Count.ToString());
        SetValue("epg_sources", sources
            .Count(source => string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase)).ToString());
        _ui = _services.UiPreferences;
        _overlay = await _services.OverlaySettingsStore.LoadAsync();
        SetValue("ui_scale", _ui.ScalePercent + "%");
        SetValue("clock", OnOff(_overlay.ClockEnabled));
        SetValue("sync", OnOff(_services.Preferences.AutoSyncEnabled));
        SetValue("language", T.Get("Settings.App.Language" + (IsPt ? "Portuguese" : "English")));
    }

    private static bool IsPt => T.Culture.Name.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

    private void ShowRoot()
    {
        _route = null;
        RootPanel.Visibility = Visibility.Visible;
        GroupPanel.Visibility = Visibility.Collapsed;
        LeafPanel.Visibility = Visibility.Collapsed;
        PlaylistsPanel.Visibility = Visibility.Collapsed;
        EpgSourcesPanel.Visibility = Visibility.Collapsed;
        StalkerPanel.Visibility = Visibility.Collapsed;
        SourceFiltersPanel.Visibility = Visibility.Collapsed;
        ClockPanel.Visibility = Visibility.Collapsed;
        UpdatesPanel.Visibility = Visibility.Collapsed;
        AppInfoPanel.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        PageTitle.Text = T.Get("Settings.Title");
        PageHint.Text = T.Get("Settings.RootHint");
        Breadcrumb.Text = string.Empty;
        SearchBox.Text = string.Empty;
        GroupCards.Children.Clear();
        foreach (var group in SettingsCatalog.Groups)
        {
            GroupCards.Children.Add(CreateGroupCard(group));
        }
        ApplySearch();
    }

    private Border CreateGroupCard(SettingsGroupInfo group)
    {
        var card = new Border
        {
            Style = (Style)FindResource("SettingsCard"),
            Margin = new Thickness(5),
            Tag = group.Route,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        card.MouseLeftButtonUp += (_, _) => OpenRoute(group.Route);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new Path
        {
            Data = group.Icon,
            Width = 20,
            Height = 20,
            Stretch = Stretch.Uniform,
            Stroke = (Brush)FindResource("MutedTextBrush"),
            StrokeThickness = 1.8,
            Fill = Brushes.Transparent,
        };
        top.Children.Add(icon);
        var count = new TextBlock
        {
            Text = GroupCount(group).ToString(),
            Style = (Style)FindResource("SettingsCardCount"),
            Margin = new Thickness(0),
        };
        Grid.SetColumn(count, 2);
        top.Children.Add(count);
        grid.Children.Add(top);

        var title = new TextBlock
        {
            Text = group.Title,
            Style = (Style)FindResource("SettingsCardTitle"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        Grid.SetRow(title, 1);
        grid.Children.Add(title);

        var summary = new TextBlock
        {
            Text = group.Summary,
            Style = (Style)FindResource("SettingsCardSummary"),
            Margin = new Thickness(0, 3, 0, 0),
        };
        Grid.SetRow(summary, 2);
        grid.Children.Add(summary);

        card.Child = grid;
        return card;
    }

    private int GroupCount(SettingsGroupInfo group) => group.Slug == "quick"
        ? _pins.Count
        : group.Slug == "profile"
            ? group.Sections.Sum(section => section.Rows.Count(row => row.Key != "profile_add"))
            : group.Count;

    private void OpenRoute(string? route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return;
        }

        if (route.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = SettingsCatalog.FindGroup(route[6..]);
            if (group is null)
            {
                return;
            }
            _route = route;
            RootPanel.Visibility = Visibility.Collapsed;
            LeafPanel.Visibility = Visibility.Collapsed;
            PlaylistsPanel.Visibility = Visibility.Collapsed;
            EpgSourcesPanel.Visibility = Visibility.Collapsed;
            StalkerPanel.Visibility = Visibility.Collapsed;
            SourceFiltersPanel.Visibility = Visibility.Collapsed;
            ClockPanel.Visibility = Visibility.Collapsed;
            UpdatesPanel.Visibility = Visibility.Collapsed;
            AppInfoPanel.Visibility = Visibility.Collapsed;
            GroupPanel.Visibility = Visibility.Visible;
            BackButton.Visibility = Visibility.Visible;
            PageTitle.Text = group.Title;
            PageHint.Text = group.Summary;
            Breadcrumb.Text = T.Get("Nav.Settings") + " · " +
                T.Get("Settings.SettingCount", GroupCount(group));
            RenderGroup(group);
        }
        else if (route.StartsWith("leaf:", StringComparison.Ordinal))
        {
            var leaf = SettingsCatalog.FindLeaf(route[5..]);
            if (leaf is null)
            {
                return;
            }
            _route = route;
            RootPanel.Visibility = Visibility.Collapsed;
            GroupPanel.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Visible;
            PageTitle.Text = leaf.Title;
            PageHint.Text = leaf.GroupTitle;
            Breadcrumb.Text = T.Get("Nav.Settings") + " · " + leaf.GroupTitle;

            var dynamic = leaf.Slug is "playlists" or "epg-sources" or "stalker" or "source-filters"
                or "clock" or "updates" or "app-info";
            LeafPanel.Visibility = dynamic ? Visibility.Collapsed : Visibility.Visible;
            PlaylistsPanel.Visibility = leaf.Slug == "playlists" ? Visibility.Visible : Visibility.Collapsed;
            EpgSourcesPanel.Visibility = leaf.Slug == "epg-sources" ? Visibility.Visible : Visibility.Collapsed;
            StalkerPanel.Visibility = leaf.Slug == "stalker" ? Visibility.Visible : Visibility.Collapsed;
            SourceFiltersPanel.Visibility = leaf.Slug == "source-filters" ? Visibility.Visible : Visibility.Collapsed;
            ClockPanel.Visibility = leaf.Slug == "clock" ? Visibility.Visible : Visibility.Collapsed;
            UpdatesPanel.Visibility = leaf.Slug == "updates" ? Visibility.Visible : Visibility.Collapsed;
            AppInfoPanel.Visibility = leaf.Slug == "app-info" ? Visibility.Visible : Visibility.Collapsed;
            switch (leaf.Slug)
            {
                case "playlists":
                    _ = LoadPlaylistsAsync();
                    break;
                case "epg-sources":
                    _ = LoadEpgSourcesAsync();
                    break;
                case "source-filters":
                    _ = LoadSourceFiltersAsync();
                    break;
                case "clock":
                    _ = LoadClockAsync();
                    break;
                default:
                    if (!dynamic)
                    {
                        RenderLeaf(leaf);
                    }
                    break;
            }
        }
    }

    private void RenderCurrentPage()
    {
        if (_route?.StartsWith("group:", StringComparison.Ordinal) == true)
        {
            var group = SettingsCatalog.FindGroup(_route[6..]);
            if (group is not null)
            {
                RenderGroup(group);
                Breadcrumb.Text = T.Get("Nav.Settings") + " · " + T.Get("Settings.SettingCount", GroupCount(group));
            }
        }
        else if (_route?.StartsWith("leaf:", StringComparison.Ordinal) == true)
        {
            var leaf = SettingsCatalog.FindLeaf(_route[5..]);
            if (leaf is not null)
            {
                if (leaf.Slug == "playlists")
                {
                    _ = LoadPlaylistsAsync();
                }
                else if (leaf.Slug == "epg-sources")
                {
                    _ = LoadEpgSourcesAsync();
                }
                else if (leaf.Slug == "source-filters")
                {
                    _ = LoadSourceFiltersAsync();
                }
                else if (leaf.Slug == "clock")
                {
                    _ = LoadClockAsync();
                }
                else if (leaf.Slug is "stalker" or "updates" or "app-info")
                {
                    _ = LoadInfoAsync();
                }
                else
                {
                    RenderLeaf(leaf);
                }
            }
        }
    }

    private void RenderGroup(SettingsGroupInfo group)
    {
        GroupSections.Children.Clear();
        foreach (var section in GroupSectionsFor(group))
        {
            GroupSections.Children.Add(CreateSection(section));
        }
    }

    private void RenderLeaf(SettingsLeafInfo leaf)
    {
        LeafSections.Children.Clear();
        foreach (var section in leaf.Sections)
        {
            LeafSections.Children.Add(CreateSection(section));
        }
    }

    private IEnumerable<SettingSectionInfo> GroupSectionsFor(SettingsGroupInfo group)
    {
        if (group.Slug != "quick")
        {
            return group.Sections;
        }

        var rows = _pins.Select(FindRow).Where(row => row is not null).Cast<SettingRowInfo>().ToList();
        var section = new SettingSectionInfo();
        section.Rows.AddRange(rows);
        return [section];
    }

    private StackPanel CreateSection(SettingSectionInfo section)
    {
        var panel = new StackPanel();
        if (section.Title is not null)
        {
            panel.Children.Add(new TextBlock
            {
                Text = section.Title + "  ·  " + section.Rows.Count,
                Style = (Style)FindResource("SettingsSectionHead"),
            });
        }
        if (section.Note is not null)
        {
            panel.Children.Add(new TextBlock { Text = section.Note, Style = (Style)FindResource("SettingsNote") });
        }
        foreach (var row in section.Rows)
        {
            panel.Children.Add(CreateRow(row));
        }
        return panel;
    }

    private Border CreateRow(SettingRowInfo row)
    {
        var border = new Border { Style = (Style)FindResource("SettingsRow") };
        if (row.Inline && row.Kind is SettingValueKind.Choice or SettingValueKind.Opens)
        {
            border.Cursor = System.Windows.Input.Cursors.Hand;
            border.MouseLeftButtonUp += (_, _) => OpenInlineEditor(row);
        }
        else if (row.Target is not null)
        {
            border.Cursor = System.Windows.Input.Cursors.Hand;
            border.MouseLeftButtonUp += (_, _) => OpenRoute(row.Target);
        }
        else if (!row.Inline)
        {
            border.Opacity = 0.62;
        }
        border.MouseRightButtonUp += (_, _) => TogglePin(row);
        border.ToolTip = T.Get("Settings.PinHint");

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new Path
        {
            Data = row.Icon,
            Width = 17,
            Height = 17,
            Stretch = Stretch.Uniform,
            Stroke = (Brush)FindResource("MutedTextBrush"),
            StrokeThickness = 1.8,
            Fill = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
        };
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = row.Title, Style = (Style)FindResource("SettingsRowTitle") });
        if (row.Line is not null)
        {
            text.Children.Add(new TextBlock { Text = row.Line, Style = (Style)FindResource("SettingsRowLine") });
        }
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var value = CreateValueView(row);
        Grid.SetColumn(value, 2);
        grid.Children.Add(value);

        border.Child = grid;
        return border;
    }

    private UIElement CreateValueView(SettingRowInfo row)
    {
        switch (row.Kind)
        {
            case SettingValueKind.Switch:
            {
                var toggle = new CheckBox
                {
                    Content = row.Value,
                    IsChecked = IsSwitchOn(row.Value),
                    Style = (Style)FindResource("SettingsToggle"),
                    IsEnabled = row.Inline,
                };
                if (row.Inline)
                {
                    toggle.Tag = row;
                    toggle.Click += OnInlineToggle;
                }
                return toggle;
            }
            case SettingValueKind.Stepper:
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                if (row.Inline)
                {
                    panel.Children.Add(CreateStepButton(row, "−"));
                }
                else
                {
                    panel.Children.Add(new TextBlock { Text = "−", FontSize = 16, Foreground = (Brush)FindResource("MutedTextBrush"), Margin = new Thickness(0, 0, 8, 0) });
                }
                panel.Children.Add(new TextBlock { Text = row.Value, Style = (Style)FindResource("SettingsRowValue") });
                if (row.Inline)
                {
                    panel.Children.Add(CreateStepButton(row, "+"));
                }
                else
                {
                    panel.Children.Add(new TextBlock { Text = "+", FontSize = 16, Foreground = (Brush)FindResource("MutedTextBrush"), Margin = new Thickness(8, 0, 0, 0) });
                }
                return panel;
            }
            case SettingValueKind.Segmented:
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                for (var i = 0; i < row.Choices.Count; i++)
                {
                    var chip = new Border
                    {
                        Style = (Style)FindResource("SettingsChip"),
                        Background = i == 0 ? (Brush)FindResource("AccentSoftBrush") : (Brush)FindResource("SurfaceBrush"),
                    };
                    chip.Child = new TextBlock
                    {
                        Text = row.Choices[i],
                        FontSize = 11.5,
                        Foreground = i == 0 ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("MutedTextBrush"),
                    };
                    panel.Children.Add(chip);
                }
                return panel;
            }
            case SettingValueKind.Tag:
            {
                var tag = new Border
                {
                    Style = (Style)FindResource("SettingsChip"),
                    Background = (Brush)FindResource("AccentSoftBrush"),
                    BorderBrush = (Brush)FindResource("AccentBrush"),
                };
                tag.Child = new TextBlock { Text = row.Value, FontSize = 10.5, FontWeight = FontWeights.Bold, Foreground = (Brush)FindResource("AccentBrush") };
                return tag;
            }
            default:
            {
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                panel.Children.Add(new TextBlock { Text = row.Value, Style = (Style)FindResource("SettingsRowValue") });
                if (row.Kind is SettingValueKind.Choice or SettingValueKind.Opens)
                {
                    panel.Children.Add(new Path
                    {
                        Data = row.Kind == SettingValueKind.Choice ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight,
                        Width = 10,
                        Height = 10,
                        Margin = new Thickness(6, 0, 0, 0),
                        Stretch = Stretch.Uniform,
                        Stroke = (Brush)FindResource("MutedTextBrush"),
                        StrokeThickness = 2,
                        Fill = Brushes.Transparent,
                    });
                }
                return panel;
            }
        }
    }

    private Button CreateStepButton(SettingRowInfo row, string symbol)
    {
        var button = new Button
        {
            Content = symbol,
            Tag = row,
            Width = 26,
            Height = 26,
            Margin = symbol == "+" ? new Thickness(6, 0, 0, 0) : new Thickness(0, 0, 6, 0),
            FontSize = 16,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (Brush)FindResource("AccentBrush"),
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        button.Click += OnUiScaleStep;
        return button;
    }

    private void OpenInlineEditor(SettingRowInfo row)
    {
        if (row.Key == "language")
        {
            OpenChoiceSheet(row);
        }
    }

    private async void OnInlineToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: SettingRowInfo row } toggle)
        {
            return;
        }

        var enabled = toggle.IsChecked == true;
        row.Value = OnOff(enabled);
        try
        {
            if (row.Key == "clock")
            {
                var overlay = _overlay with { ClockEnabled = enabled };
                await _services.SaveOverlaySettingsAsync(overlay);
                _overlay = overlay;
                ClockEnabledCheck.IsChecked = enabled;
            }
            else if (row.Key == "sync")
            {
                if (!await _services.SetAutoSyncAsync(enabled))
                {
                    enabled = !enabled;
                    toggle.IsChecked = enabled;
                    row.Value = OnOff(enabled);
                    SetStatus(T.Get("Settings.Status.SaveFailed"));
                    return;
                }
            }

            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadInfoAsync();
            RenderCurrentPage();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            toggle.IsChecked = !enabled;
            row.Value = OnOff(!enabled);
            SetStatus(ex.Message);
        }
    }

    private async void OnUiScaleStep(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SettingRowInfo row })
        {
            return;
        }

        var delta = (sender as Button)?.Content?.ToString() == "+" ? 10 : -10;
        var next = Math.Clamp(_ui.ScalePercent + delta, 80, 150);
        if (next == _ui.ScalePercent)
        {
            return;
        }

        try
        {
            var ui = _ui with { ScalePercent = next };
            await _services.SaveUiPreferencesAsync(ui);
            _ui = ui;
            row.Value = next.ToString(CultureInfo.InvariantCulture) + "%";
            SetStatus(T.Get("Settings.Status.Saved"));
            RenderCurrentPage();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void TogglePin(SettingRowInfo row)
    {
        if (!_pins.Add(row.Key))
        {
            _pins.Remove(row.Key);
        }
        if (_route?.StartsWith("group:quick", StringComparison.Ordinal) == true)
        {
            RenderGroup(SettingsCatalog.Groups.First(group => group.Slug == "quick"));
        }
        ApplySearch();
    }

    /// <summary>Opens the Stalker portal form, also used by the main window's import menu.</summary>
    public void OpenStalkerPortal() => OpenRoute("leaf:stalker");

    private void OnBack(object sender, RoutedEventArgs e) => ShowRoot();

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplySearch();

    private void ApplySearch()
    {
        var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var searching = words.Length > 0;
        GroupCards.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        SearchResultsPanel.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchCount.Text = searching ? string.Empty : string.Empty;
        SearchResultsPanel.Children.Clear();
        if (!searching)
        {
            return;
        }

        var hits = new List<(string Title, string Path, string Value, string Route)>();
        foreach (var group in SettingsCatalog.Groups.Where(group => group.Slug != "quick"))
        {
            foreach (var section in group.Sections)
            {
                foreach (var row in section.Rows.Where(row => words.All(word => row.Title.Contains(word, StringComparison.OrdinalIgnoreCase))))
                {
                    hits.Add((row.Title, group.Title, row.Value, row.Target ?? group.Route));
                }
            }
        }
        // The Stalker form is opened from the main import menu; keep it out of settings search.
        foreach (var leaf in SettingsCatalog.Leaves.Where(leaf => leaf.Slug != "stalker"))
        {
            foreach (var row in leaf.Sections.SelectMany(section => section.Rows)
                .Where(row => words.All(word => row.Title.Contains(word, StringComparison.OrdinalIgnoreCase))))
            {
                hits.Add((row.Title, leaf.GroupTitle + " · " + leaf.Title, "", leaf.Route));
            }
        }

        SearchCount.Text = T.Get("Settings.Matches", hits.Count);
        if (hits.Count == 0)
        {
            SearchResultsPanel.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.NoResults", SearchBox.Text.Trim()),
                Style = (Style)FindResource("SettingsNote"),
            });
            return;
        }

        foreach (var hit in hits)
        {
            var panel = new StackPanel();
            panel.Children.Add(new TextBlock { Text = hit.Title, Style = (Style)FindResource("SettingsRowTitle") });
            panel.Children.Add(new TextBlock { Text = hit.Path, Style = (Style)FindResource("SettingsRowLine") });
            if (hit.Value.Length > 0)
            {
                panel.Children.Add(new TextBlock { Text = hit.Value, Style = (Style)FindResource("SettingsRowValue") });
            }
            var border = new Border
            {
                Style = (Style)FindResource("SettingsRow"),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = panel,
            };
            border.MouseLeftButtonUp += (_, _) => OpenRoute(hit.Route);
            SearchResultsPanel.Children.Add(border);
        }
    }

    private void OpenChoiceSheet(SettingRowInfo row)
    {
        SheetEyebrow.Text = T.Get("Settings.ChooseOption");
        SheetTitle.Text = row.Title;
        SheetText.Text = row.Line ?? string.Empty;
        SheetChoices.Children.Clear();
        foreach (var choice in row.Choices)
        {
            var button = new Button
            {
                Content = choice,
                Tag = row,
                Height = 34,
                Margin = new Thickness(0, 0, 0, 6),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Style = (Style)FindResource("BrandButton"),
            };
            button.Click += OnChoiceSelected;
            SheetChoices.Children.Add(button);
        }
        SheetOverlay.Visibility = Visibility.Visible;
    }

    private async void OnChoiceSelected(object sender, RoutedEventArgs e)
    {
        var button = (Button)sender;
        var value = button.Content?.ToString();
        if (button.Tag is SettingRowInfo row && value is not null)
        {
            row.Value = value;
            if (row.Key == "language")
            {
                var culture = value.Contains("Português", StringComparison.OrdinalIgnoreCase) ||
                              value.Contains("Portuguese", StringComparison.OrdinalIgnoreCase)
                    ? AppLanguages.Portuguese
                    : AppLanguages.English;
                try
                {
                    await _services.SaveLanguageAsync(culture);
                    SettingsCatalog.Reload();
                    SetValue("language", value);
                    SetStatus(T.Get("Settings.Status.Saved"));
                }
                catch (Exception ex)
                {
                    AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
                    SetStatus(ex.Message);
                }
            }
        }
        SheetOverlay.Visibility = Visibility.Collapsed;
        RenderCurrentPage();
        ApplySearch();
    }

    private void OnDismissSheet(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
        _services.CancelMeasurement();
        SheetOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task LoadInfoAsync()
    {
        var counts = await _services.Stats.GetCountsAsync(CancellationToken.None);
        var last = await _services.EpgStore.LastUpdatedAsync();
        var preferences = _services.Preferences;

        VersionText.Text = _services.CurrentVersion;
        DataModeText.Text = AppPaths.IsPortable
            ? T.Get("Settings.App.DataModePortable")
            : T.Get("Settings.App.DataModeInstalled");
        DataPathText.Text = AppPaths.DataRoot;
        LogosPathText.Text = AppPaths.LogosRoot;
        CatalogText.Text = T.Get("Settings.Status.Catalog", counts.Channels, counts.Categories, counts.Sources);
        EpgLastText.Text = last is null
            ? T.Get("Settings.Status.EpgNever")
            : T.Get("Settings.Status.EpgLast", last.Value.ToLocalTime());
        SyncText.Text = T.Get(
            "Settings.Status.Sync",
            preferences.AutoSyncEnabled ? T.Get("Settings.Status.SyncOn") : T.Get("Settings.Status.SyncOff"),
            preferences.Port,
            preferences.GapMs / 60_000);

        UpdateModeText.Text = UpdateDistribution.UpdatesEnabled
            ? T.Get("Settings.Status.UpdatesAvailable")
            : T.Get("Settings.Status.UpdatesDisabled");
        UpdateVersionText.Text = _services.CurrentVersion;
        var checkedAt = _services.UpdateSettings.LastCheckUtcMs;
        UpdateLastText.Text = checkedAt > 0
            ? T.Get("Settings.Status.LastCheck", DateTimeOffset.FromUnixTimeMilliseconds(checkedAt).ToLocalTime())
            : T.Get("Settings.Status.NeverChecked");
    }

    private bool TryGetSettings(out EpgSettings settings)
    {
        settings = _settings;
        if (!int.TryParse(RefreshHoursBox.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var hours) ||
            hours is < 1 or > 720)
        {
            SetStatus(T.Get("Settings.Status.RefreshHoursInvalid"));
            return false;
        }

        settings = _settings with
        {
            PortalUrl = PortalBox.Text.Trim(),
            Token = TokenBox.Text.Trim(),
            Mac = MacBox.Text.Trim(),
            ChannelMap = ChannelMapBox.Text.Trim(),
            StreamTemplate = StreamTemplateBox.Text.Trim(),
            RefreshHours = hours
        };
        return true;
    }

    private bool TryGetOverlayPreferences(out OverlayPreferences preferences)
    {
        if (!int.TryParse(ClockFontSizeBox.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var size) ||
            size is < OverlayPreferences.MinClockFontSize or > OverlayPreferences.MaxClockFontSize)
        {
            SetStatus(T.Get(
                "Settings.Status.ClockSizeInvalid",
                OverlayPreferences.MinClockFontSize,
                OverlayPreferences.MaxClockFontSize));
            preferences = _overlay;
            return false;
        }

        preferences = _overlay with
        {
            ClockEnabled = ClockEnabledCheck.IsChecked == true,
            ClockFontSize = size
        };
        return true;
    }

    private bool TryGetSourceFilters(out string regex, out bool showHidden)
    {
        regex = CategoryRegexBox.Text.Trim();
        showHidden = ShowHiddenCategoriesCheck.IsChecked == true;
        if (!CategoryNameFilter.IsValid(regex))
        {
            SetStatus(T.Get("Settings.Sources.InvalidRegex"));
            return false;
        }

        return true;
    }

    private void SetStatus(string text) => FooterStatus.Text = text;

    private async Task LoadSourcesAsync()
    {
        await LoadEpgSourcesAsync();
        await LoadPlaylistsAsync();
    }

    private async Task LoadPlaylistsAsync()
    {
        var sources = await _services.Sources.ListAsync(CancellationToken.None);
        var counts = (await _services.Stats.GetSourceCountsAsync(CancellationToken.None))
            .ToDictionary(count => count.SourceId);
        _playlistPreferences = await _services.PlaylistPreferencesStore.LoadAsync(CancellationToken.None);
        if (_route == "leaf:playlists")
        {
            Breadcrumb.Text = T.Get("Nav.Settings") + " · " + T.Get("Settings.Playlists.Count", sources.Count);
        }
        PlaylistRows.Children.Clear();
        if (sources.Count == 0)
        {
            PlaylistRows.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.Sources.NoSources"),
                Style = (Style)FindResource("SettingsNote"),
            });
            return;
        }

        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var row = new SourceRow(
                source.Id,
                source.Name,
                source.Kind,
                source.UpdatedAtUtc,
                source.Url,
                source.ImportOrigin,
                counts.TryGetValue(source.Id, out var sourceCounts) ? sourceCounts : null,
                _syncingSources.Contains(source.Id),
                _deletingSources.Contains(source.Id),
                _playlistPreferences.DefaultSourceId == source.Id,
                _playlistPreferences.RefreshFor(source.Id),
                await _services.PlaylistPreferencesStore.GetNameCleanupAsync(source.Id, CancellationToken.None));
            var border = new Border
            {
                Style = (Style)FindResource("SettingsRow"),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = row,
            };
            border.MouseLeftButtonUp += (_, _) => OpenPlaylistSheet(row);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var mark = new Border
            {
                Style = (Style)FindResource("SettingsChip"),
                Background = (Brush)FindResource("AccentSoftBrush"),
                BorderBrush = (Brush)FindResource("AccentBrush"),
                Width = 30,
                Height = 30,
                VerticalAlignment = VerticalAlignment.Center,
            };
            mark.Child = new TextBlock
            {
                Text = (i + 1).ToString(CultureInfo.InvariantCulture),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 12,
                FontWeight = FontWeights.Bold,
                Foreground = (Brush)FindResource("AccentBrush"),
            };
            grid.Children.Add(mark);

            var text = new StackPanel
            {
                Margin = new Thickness(12, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Children.Add(new TextBlock { Text = source.Name, Style = (Style)FindResource("SettingsRowTitle") });
            text.Children.Add(new TextBlock
            {
                Text = PlaylistTypeLabel(source.Kind) + PlaylistCountsLabel(row.Counts),
                Style = (Style)FindResource("SettingsRowLine"),
                TextTrimming = TextTrimming.None,
                TextWrapping = TextWrapping.Wrap,
            });
            text.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.Playlists.Synced", source.UpdatedAtUtc.ToLocalTime()),
                Style = (Style)FindResource("SettingsRowLine"),
                TextTrimming = TextTrimming.None,
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);

            var status = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            status.Children.Add(new TextBlock
            {
                Text = PlaylistStatusLabel(row),
                Style = (Style)FindResource("SettingsRowValue"),
            });
            status.Children.Add(new Path
            {
                Data = OwnTVIcons.ChevronRight,
                Width = 10,
                Height = 10,
                Margin = new Thickness(6, 0, 0, 0),
                Stretch = Stretch.Uniform,
                Stroke = (Brush)FindResource("MutedTextBrush"),
                StrokeThickness = 2,
                Fill = Brushes.Transparent,
            });
            Grid.SetColumn(status, 2);
            grid.Children.Add(status);

            border.Child = grid;
            PlaylistRows.Children.Add(border);
        }
    }

    private static string PlaylistTypeLabel(string kind) => kind.ToLowerInvariant() switch
    {
        "m3u" => T.Get("Settings.Playlists.Type.M3u"),
        "stalker" => T.Get("Settings.Playlists.Type.Stalker"),
        "xtream" => T.Get("Settings.Playlists.Type.Xtream"),
        _ => kind,
    };

    private static string PlaylistCountsLabel(SourceCounts? counts)
    {
        if (counts is null)
        {
            return string.Empty;
        }

        var parts = new List<string>();
        if (counts.Channels > 0)
        {
            parts.Add(T.Get("Settings.Playlists.Counts.Channels", counts.Channels));
        }

        if (counts.Movies > 0)
        {
            parts.Add(T.Get("Settings.Playlists.Counts.Movies", counts.Movies));
        }

        if (counts.Series > 0)
        {
            parts.Add(T.Get("Settings.Playlists.Counts.Series", counts.Series));
        }

        return parts.Count == 0 ? string.Empty : "  ·  " + string.Join("  ·  ", parts);
    }

    private static string PlaylistStatusLabel(SourceRow row)
    {
        if (row.IsDeleting)
        {
            return T.Get("Settings.Playlists.Deleting", row.Name);
        }

        if (row.IsSyncing)
        {
            return T.Get("Settings.Playlists.Syncing");
        }

        return row.IsDefault
            ? T.Get("Settings.Playlists.DefaultStatus")
            : T.Get("Settings.Playlists.Ok");
    }

    private static string PlaylistRefreshLabel(PlaylistRefresh refresh) => refresh.Mode switch
    {
        PlaylistRefreshMode.Startup => T.Get("Settings.Playlists.Refresh.Startup"),
        PlaylistRefreshMode.Hours6 => T.Get("Settings.Playlists.Refresh.Hours6"),
        PlaylistRefreshMode.Hours12 => T.Get("Settings.Playlists.Refresh.Hours12"),
        PlaylistRefreshMode.Manual => T.Get("Settings.Playlists.Refresh.DaysValue", refresh.ManualDays),
        _ => T.Get("Settings.Playlists.Refresh.Off"),
    };

    private void OnAddPlaylist(object sender, RoutedEventArgs e)
    {
        SheetEyebrow.Text = T.Get("Settings.Playlists.MenuEyebrow");
        SheetTitle.Text = T.Get("Settings.AddSource.Title");
        SheetText.Text = T.Get("Settings.AddSource.Description");
        SheetChoices.Children.Clear();

        AddPlaylistSheetItem(T.Get("Settings.AddSource.Remote"), "remote", null,
            T.Get("Settings.AddSource.RemoteHint"), OwnTVIcons.Person);
        AddPlaylistSheetItem(T.Get("Settings.AddSource.TypeHere"), "type", OnAddSourceTypeHere,
            T.Get("Settings.AddSource.TypeHint"), OwnTVIcons.Edit);
        AddPlaylistSheetItem(T.Get("Settings.AddSource.Import"), "import", null,
            T.Get("Settings.AddSource.ImportHint"), OwnTVIcons.Folder);
        AddPlaylistSheetItem(T.Get("Settings.AddSource.Existing"), "existing", null,
            T.Get("Settings.AddSource.ExistingHint"), OwnTVIcons.Layers);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private void OnAddSourceTypeHere(object sender, RoutedEventArgs e)
    {
        var kind = "xtream";
        var nameBox = new TextBox();
        var serverBox = new TextBox();
        var usernameBox = new TextBox();
        var passwordBox = new PasswordBox();
        var m3uBox = new TextBox();
        var portalBox = new TextBox();
        var macBox = new TextBox();

        void Select(string value)
        {
            kind = value;
            Render();
        }

        void Render()
        {
            SheetEyebrow.Text = T.Get("Settings.Playlists.MenuEyebrow");
            SheetTitle.Text = T.Get("Settings.Playlists.Add.Title");
            SheetText.Text = T.Get("Settings.Playlists.Add.Description");
            SheetChoices.Children.Clear();

            var kinds = new StackPanel { Orientation = Orientation.Horizontal };
            kinds.Children.Add(AddSourceKindButton(
                "Settings.Playlists.Type.Xtream", "xtream", kind, Select));
            kinds.Children.Add(AddSourceKindButton(
                "Settings.Playlists.Type.M3u", "m3u", kind, Select));
            kinds.Children.Add(AddSourceKindButton(
                "Settings.Playlists.Type.Stalker", "stalker", kind, Select));
            SheetChoices.Children.Add(kinds);

            SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Name"));
            SheetChoices.Children.Add(nameBox);

            if (kind == "xtream")
            {
                SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Server"));
                SheetChoices.Children.Add(serverBox);
                SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Username"));
                SheetChoices.Children.Add(usernameBox);
                SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Password"));
                SheetChoices.Children.Add(passwordBox);
            }
            else if (kind == "m3u")
            {
                SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Url"));
                SheetChoices.Children.Add(m3uBox);
                var pick = new Button
                {
                    Content = T.Get("Settings.Playlists.Add.PickFile"),
                    HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                    Margin = new Thickness(0, 8, 0, 0),
                };
                pick.Click += (_, _) =>
                {
                    var dialog = new OpenFileDialog
                    {
                        Filter = "M3U playlists (*.m3u;*.m3u8)|*.m3u;*.m3u8|All files (*.*)|*.*",
                        Title = T.Get("Settings.Playlists.Add.PickFile"),
                        CheckFileExists = true,
                    };
                    if (dialog.ShowDialog(Window.GetWindow(this)) == true)
                    {
                        m3uBox.Text = dialog.FileName;
                        if (string.IsNullOrWhiteSpace(nameBox.Text))
                        {
                            nameBox.Text = System.IO.Path.GetFileNameWithoutExtension(dialog.FileName);
                        }
                    }
                };
                SheetChoices.Children.Add(pick);
            }
            else
            {
                SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Portal"));
                SheetChoices.Children.Add(portalBox);
                SheetChoices.Children.Add(EditFieldLabel("Settings.Playlists.Add.Mac"));
                SheetChoices.Children.Add(macBox);
            }

            var start = new Button
            {
                Content = T.Get("Settings.Playlists.Add.Start"),
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
                Style = (Style)FindResource("BrandButton"),
                Margin = new Thickness(0, 12, 0, 0),
            };
            start.Click += (_, _) => _ = AddPlaylistAsync(
                kind,
                nameBox.Text,
                kind switch
                {
                    "xtream" => serverBox.Text,
                    "m3u" => m3uBox.Text,
                    _ => portalBox.Text,
                },
                kind == "stalker" ? macBox.Text : string.Empty);
            SheetChoices.Children.Add(start);
        }

        Render();
        SheetOverlay.Visibility = Visibility.Visible;
    }

    private Button AddSourceKindButton(
        string labelKey,
        string value,
        string selected,
        Action<string> onSelect)
    {
        var button = new Button
        {
            Content = T.Get(labelKey),
            Tag = value,
            Width = 168,
            Height = 30,
            Margin = new Thickness(0, 0, 8, 0),
            FontWeight = value == selected ? FontWeights.SemiBold : FontWeights.Normal,
            Style = (Style)FindResource(value == selected ? "BrandButton" : "SheetCloseButton"),
        };
        button.Click += (_, _) => onSelect(value);
        return button;
    }

    private async Task AddPlaylistAsync(string kind, string name, string origin, string mac)
    {
        var sourceName = string.IsNullOrWhiteSpace(name)
            ? T.Get(kind switch
            {
                "xtream" => "Settings.Playlists.Add.DefaultXtream",
                "m3u" => "Settings.Playlists.Add.DefaultM3u",
                _ => "Settings.Playlists.Add.DefaultStalker",
            })
            : name.Trim();
        origin = origin.Trim();
        SheetOverlay.Visibility = Visibility.Collapsed;
        IsEnabled = false;
        try
        {
            if (kind == "xtream")
            {
                SetStatus(T.Get("Settings.Playlists.Add.XtreamUnavailable"));
                return;
            }

            if (kind == "m3u")
            {
                if (string.IsNullOrWhiteSpace(origin))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.OriginRequired"));
                    return;
                }

                SetStatus(T.Get("Settings.Playlists.Add.Importing", sourceName));
                var result = await Task.Run(
                    () => _services.ImportPlaylistAsync(sourceName, origin, ct: CancellationToken.None));
                SetStatus(T.Get(
                    "Settings.Playlists.Add.Imported",
                    result.Channels.Channels,
                    result.Channels.Categories,
                    result.Vod.Titles,
                    result.Vod.Episodes));
            }
            else
            {
                if (!IsValidPortalUrl(origin))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.PortalRequired"));
                    return;
                }

                if (!IsValidMac(mac))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.MacInvalid"));
                    return;
                }

                var settings = (await _services.EpgSettingsStore.LoadAsync()) with
                {
                    PortalUrl = origin,
                    Mac = mac.Trim(),
                };
                await _services.SaveEpgSettingsAsync(settings);
                _settings = settings;
                SetStatus(T.Get("Settings.Playlists.Add.Importing", sourceName));
                var result = await Task.Run(
                    () => _services.ImportStalkerLibraryAsync(sourceName, ct: CancellationToken.None));
                SetStatus(T.Get(
                    "Settings.Playlists.Add.Imported",
                    result.Channels.Channels,
                    result.Channels.Categories,
                    result.Vod.Titles,
                    result.Vod.Episodes));
            }

            await LoadPlaylistsAsync();
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Playlists.Add.Failed"), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnOpenSourceInfoSheet(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        _testRow = row;
        _testResult = null;
        _testLimit = await _services.GetConnectionLimitAsync(row.Id);
        RenderSourceTestSheet(T.Get("Settings.SourceTest.Testing"));
        var cts = new CancellationTokenSource();
        _testCts = cts;
        try
        {
            var result = await _services.TestSourceAsync(row.Id, cts.Token);
            if (!IsCurrentTest(row) || cts.IsCancellationRequested)
            {
                return;
            }

            _testResult = result;
            RenderSourceTestSheet();
        }
        catch (OperationCanceledException)
        {
            // The sheet was dismissed or the user skipped the test.
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.SourceTest.Failed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnRetestSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        var answer = MessageBox.Show(
            Window.GetWindow(this),
            T.Get("Settings.SourceTest.RetestWarning"),
            T.Get("Settings.SourceTest.RetestTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _testResult = null;
        _testCts?.Cancel();
        var cts = new CancellationTokenSource();
        _testCts = cts;
        RenderSourceTestSheet(T.Get("Settings.SourceTest.Testing"));
        try
        {
            var progress = new Progress<ProbeProgress>(value =>
            {
                if (IsCurrentTest(row) && !cts.IsCancellationRequested)
                {
                    RenderSourceTestSheet(
                        T.Get("Settings.SourceTest.Measuring", value.Stream, value.MaxStreams));
                }
            });
            _testLimit = await _services.MeasureSourceAsync(row.Id, progress, cts.Token);
            if (!IsCurrentTest(row) || cts.IsCancellationRequested)
            {
                return;
            }

            _testResult = await _services.TestSourceAsync(row.Id, cts.Token);
            if (!IsCurrentTest(row) || cts.IsCancellationRequested)
            {
                return;
            }

            RenderSourceTestSheet();
        }
        catch (OperationCanceledException)
        {
            if (IsCurrentTest(row))
            {
                RenderSourceTestSheet(T.Get("Settings.SourceTest.Cancelled"));
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.SourceTest.Failed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnToggleIgnoreConnectionLimit(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row } || _testLimit is null)
        {
            return;
        }

        try
        {
            _testLimit = await _services.SetIgnoreConnectionLimitAsync(row.Id, !_testLimit.Ignore);
            RenderSourceTestSheet();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.SourceTest.Failed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void OnSkipSourceTest(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
        _services.CancelMeasurement();
        SheetOverlay.Visibility = Visibility.Collapsed;
    }

    private bool IsCurrentTest(SourceRow row) =>
        ReferenceEquals(_testRow, row) && SheetOverlay.Visibility == Visibility.Visible;

    private void RenderSourceTestSheet(string? note = null)
    {
        if (_testRow is null)
        {
            return;
        }

        SheetEyebrow.Text = T.Get("Settings.Playlists.MenuEyebrow");
        SheetTitle.Text = _testRow.Name;
        SheetText.Text = note ?? SourceTestHeadline(_testResult);
        SheetChoices.Children.Clear();
        foreach (var line in SourceTestLines(_testResult, _testLimit))
        {
            SheetChoices.Children.Add(new TextBlock
            {
                Text = line,
                Style = (Style)FindResource("SettingsNote"),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 6),
            });
        }

        if (_testResult is null)
        {
            AddPlaylistSheetItem(T.Get("Settings.SourceTest.Skip"), _testRow,
                OnSkipSourceTest, icon: OwnTVIcons.Close);
            return;
        }

        AddPlaylistSheetItem(T.Get("Settings.SourceTest.Retest"), _testRow,
            OnRetestSource, icon: OwnTVIcons.Refresh);
        if (_testLimit is not null)
        {
            AddPlaylistSheetItem(
                T.Get("Settings.SourceTest.IgnoreLimit"),
                _testRow,
                OnToggleIgnoreConnectionLimit,
                T.Get(_testLimit.Ignore ? "Settings.SourceTest.On" : "Settings.SourceTest.Off"),
                OwnTVIcons.Layers);
        }

        AddPlaylistSheetItem(T.Get("Settings.SourceTest.Done"), _testRow,
            OnDismissSheet, icon: OwnTVIcons.Check);
    }

    private static string SourceTestHeadline(SourceTestResult? result) => result switch
    {
        null => T.Get("Settings.SourceTest.Testing"),
        SourceTestResult.Ok => T.Get("Settings.SourceTest.Ok"),
        SourceTestResult.AuthFailed => T.Get("Settings.SourceTest.AuthFailed"),
        SourceTestResult.Expired => T.Get("Settings.SourceTest.Expired"),
        SourceTestResult.Unreachable => T.Get("Settings.SourceTest.Unreachable"),
        SourceTestResult.Unsupported => T.Get("Settings.SourceTest.Unsupported"),
        _ => T.Get("Settings.SourceTest.Unreachable"),
    };

    private static IReadOnlyList<string> SourceTestLines(
        SourceTestResult? result,
        ConnectionLimitInfo? limit)
    {
        if (result is null)
        {
            return [];
        }

        if (result is not SourceTestResult.Ok ok)
        {
            return
            [
                result switch
                {
                    SourceTestResult.AuthFailed => T.Get("Settings.SourceTest.AuthFailedDetail"),
                    SourceTestResult.Unreachable => T.Get("Settings.SourceTest.UnreachableDetail"),
                    _ => string.Empty,
                }
            ];
        }

        var lines = new List<string>();
        if (!string.IsNullOrWhiteSpace(ok.Status))
        {
            lines.Add(T.Get("Settings.SourceTest.Status", ok.Status));
        }

        if (ok.Trial)
        {
            lines.Add(T.Get("Settings.SourceTest.Trial"));
        }

        if (!string.IsNullOrWhiteSpace(ok.ExpiryText))
        {
            lines.Add(T.Get("Settings.SourceTest.ExpiryText", ok.ExpiryText));
        }
        else if (ok.ExpiryMs is not null)
        {
            lines.Add(T.Get("Settings.SourceTest.ExpiryDate",
                DateTimeOffset.FromUnixTimeMilliseconds(ok.ExpiryMs.Value).ToLocalTime()));
        }
        else
        {
            lines.Add(T.Get("Settings.SourceTest.NoExpiry"));
        }

        if (ok.ActiveConnections >= 0 && ok.MaxConnections > 0)
        {
            lines.Add(T.Get("Settings.SourceTest.ConnectionsUsed", ok.ActiveConnections, ok.MaxConnections));
        }
        else if (ok.MaxConnections > 0)
        {
            lines.Add(T.Get("Settings.SourceTest.ConnectionsMax", ok.MaxConnections));
        }
        else if (limit?.IsKnown == true)
        {
            lines.Add(T.Get("Settings.SourceTest.ConnectionsStored", limit.Streams));
        }
        else
        {
            lines.Add(T.Get("Settings.SourceTest.ConnectionsUnknown"));
        }

        return lines;
    }

    private void OpenPlaylistSheet(SourceRow row)
    {
        SheetEyebrow.Text = T.Get("Settings.Playlists.MenuEyebrow");
        SheetTitle.Text = row.Name;
        var counts = PlaylistCountsLabel(row.Counts);
        SheetText.Text = PlaylistTypeLabel(row.Kind) +
                         (counts.Length == 0
                             ? "  ·  " + T.Get("Settings.Playlists.Synced", row.UpdatedAtUtc.ToLocalTime())
                             : counts);
        SheetChoices.Children.Clear();

        if (row.IsSyncing)
        {
            SheetText.Text = T.Get("Settings.Sources.Resyncing", row.Name);
            AddPlaylistSheetItem(T.Get("Common.Cancel"), row, OnCancelResync, icon: OwnTVIcons.Close);
            SheetOverlay.Visibility = Visibility.Visible;
            return;
        }

        AddPlaylistSheetItem(T.Get("Settings.Playlists.ResyncNow"), row, OnResyncSource,
            icon: OwnTVIcons.Refresh);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.ResyncRemove"), row,
            OnResyncSourceRemoveMissing, icon: OwnTVIcons.RefreshRemove);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.Edit"), row,
            OnOpenEditPlaylistSheet, icon: OwnTVIcons.Edit);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.CleanNames"), row,
            OnOpenCleanNamesSheet, icon: OwnTVIcons.Clean);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.Info"), row, OnOpenSourceInfoSheet,
            icon: OwnTVIcons.Info);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.AutoRefresh"), row,
            OnOpenPlaylistRefreshSheet, PlaylistRefreshLabel(row.Refresh ?? PlaylistRefresh.Off),
            OwnTVIcons.Clock);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.Default"), row,
            OnTogglePlaylistDefault,
            T.Get(row.IsDefault ? "Settings.Playlists.Default.On" : "Settings.Playlists.Default.Off"),
            OwnTVIcons.Star);
        AddPlaylistSheetItem(T.Get("Settings.Playlists.Delete"), row, OnDeleteSource,
            icon: OwnTVIcons.Delete);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private void AddPlaylistSheetItem(
        string label,
        object tag,
        RoutedEventHandler? handler,
        string? value = null,
        Geometry? icon = null)
    {
        // 36px row + 4px gutter holding a hairline divider: 8 rows fit the 520px sheet
        // without a scrollbar, while the flat background keeps the list light.
        var container = new Grid();
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(36) });
        container.RowDefinitions.Add(new RowDefinition { Height = new GridLength(4) });

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (icon is not null)
        {
            var glyph = new Path
            {
                Data = icon,
                Style = (Style)FindResource("SheetActionIcon"),
                Stroke = handler is null
                    ? (Brush)FindResource("DimTextBrush")
                    : (Brush)FindResource("AccentBrush"),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            };
            content.Children.Add(glyph);
        }

        var text = new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("SheetActionText"),
            Foreground = handler is null
                ? (Brush)FindResource("MutedTextBrush")
                : (Brush)FindResource("TextBrush"),
            FontWeight = handler is null ? FontWeights.Normal : FontWeights.SemiBold,
        };
        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        if (value is not null)
        {
            var valueText = new TextBlock
            {
                Text = value,
                Style = (Style)FindResource("SheetActionValue"),
            };
            Grid.SetColumn(valueText, 2);
            content.Children.Add(valueText);
        }

        if (handler is not null)
        {
            var chevron = new Path
            {
                Data = OwnTVIcons.ChevronRight,
                Style = (Style)FindResource("SheetActionIcon"),
                Width = 12,
                Height = 12,
                Margin = new Thickness(8, 0, 0, 0),
                Stroke = (Brush)FindResource("AccentBrush"),
            };
            Grid.SetColumn(chevron, 3);
            content.Children.Add(chevron);
        }

        var button = new Button
        {
            Content = content,
            Tag = tag,
            Height = 36,
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            IsEnabled = handler is not null,
            Style = (Style)FindResource("SheetActionButton"),
        };
        if (handler is not null)
        {
            button.Click += handler;
        }

        Grid.SetRow(button, 0);
        container.Children.Add(button);

        var divider = new Border
        {
            Height = 1,
            Margin = new Thickness(12, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Background = (Brush)FindResource("SheetDividerBrush"),
        };
        Grid.SetRow(divider, 1);
        container.Children.Add(divider);

        SheetChoices.Children.Add(container);
    }

    private void OnOpenPlaylistRefreshSheet(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        var current = row.Refresh ?? PlaylistRefresh.Off;
        SheetEyebrow.Text = row.Name;
        SheetTitle.Text = T.Get("Settings.Playlists.AutoRefresh");
        SheetText.Text = T.Get("Settings.Playlists.Refresh.Hint");
        SheetChoices.Children.Clear();

        AddPlaylistRefreshChoice(row, T.Get("Settings.Playlists.Refresh.Off"), PlaylistRefresh.Off);
        AddPlaylistRefreshChoice(row, T.Get("Settings.Playlists.Refresh.Startup"),
            new PlaylistRefresh(PlaylistRefreshMode.Startup));
        AddPlaylistRefreshChoice(row, T.Get("Settings.Playlists.Refresh.Hours6"),
            new PlaylistRefresh(PlaylistRefreshMode.Hours6));
        AddPlaylistRefreshChoice(row, T.Get("Settings.Playlists.Refresh.Hours12"),
            new PlaylistRefresh(PlaylistRefreshMode.Hours12));

        var panel = new StackPanel { Margin = new Thickness(14, 6, 14, 12) };
        panel.Children.Add(new TextBlock
        {
            Text = T.Get("Settings.Playlists.Refresh.DaysHint"),
            Style = (Style)FindResource("SettingsNote"),
            TextWrapping = TextWrapping.Wrap,
        });
        var days = new TextBox
        {
            Text = current.ManualDays.ToString(CultureInfo.InvariantCulture),
            Width = 90,
            Margin = new Thickness(0, 6, 0, 6),
        };
        panel.Children.Add(days);
        var saveDays = new Button
        {
            Content = T.Get("Settings.Playlists.Refresh.SaveDays"),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
        };
        saveDays.Click += (_, _) => _ = SavePlaylistRefreshAsync(row,
            new PlaylistRefresh(PlaylistRefreshMode.Manual,
                int.TryParse(days.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : PlaylistRefresh.DefaultManualDays));
        panel.Children.Add(saveDays);
        SheetChoices.Children.Add(panel);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private void AddPlaylistRefreshChoice(SourceRow row, string label, PlaylistRefresh refresh)
    {
        var button = new Button
        {
            Content = label,
            Tag = new PlaylistRefreshChoice(row, refresh),
            Height = 34,
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
        };
        button.Click += OnPlaylistRefreshSelected;
        SheetChoices.Children.Add(button);
    }

    private async void OnPlaylistRefreshSelected(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PlaylistRefreshChoice choice })
        {
            return;
        }

        await SavePlaylistRefreshAsync(choice.Row, choice.Refresh);
    }

    private async Task SavePlaylistRefreshAsync(SourceRow row, PlaylistRefresh refresh)
    {
        try
        {
            await _services.PlaylistPreferencesStore.SetRefreshAsync(row.Id, refresh);
            await LoadSourcesAsync();
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void OnOpenEditPlaylistSheet(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        var isStalker = string.Equals(row.Kind, "stalker", StringComparison.OrdinalIgnoreCase);
        SheetEyebrow.Text = T.Get("Settings.Playlists.MenuEyebrow");
        SheetTitle.Text = T.Get("Settings.Playlists.Edit.Title", row.Name);
        SheetText.Text = T.Get("Settings.Playlists.Edit.Description");
        SheetChoices.Children.Clear();

        var panel = new StackPanel { Margin = new Thickness(14, 6, 14, 12) };
        panel.Children.Add(EditFieldLabel("Settings.Playlists.Edit.Name"));
        var nameBox = new TextBox { Text = row.Name };
        panel.Children.Add(nameBox);
        panel.Children.Add(EditFieldLabel(
            isStalker ? "Settings.Playlists.Edit.Portal" : "Settings.Playlists.Edit.Url"));
        var urlBox = new TextBox
        {
            Text = isStalker ? row.Url ?? string.Empty : row.ImportOrigin ?? row.Url ?? string.Empty,
        };
        panel.Children.Add(urlBox);

        TextBox? macBox = null;
        if (isStalker)
        {
            panel.Children.Add(EditFieldLabel("Settings.Playlists.Edit.Mac"));
            macBox = new TextBox { Text = _services.GetStalkerMac(row.Url) ?? string.Empty };
            panel.Children.Add(macBox);
        }

        var save = new Button
        {
            Content = T.Get("Common.Save"),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        var mac = macBox;
        save.Click += (_, _) => _ = SavePlaylistEditAsync(
            row, nameBox.Text, urlBox.Text, mac?.Text);
        panel.Children.Add(save);
        SheetChoices.Children.Add(panel);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private TextBlock EditFieldLabel(string key) => new()
    {
        Text = T.Get(key),
        Style = (Style)FindResource("SettingsNote"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 2),
    };

    private async Task SavePlaylistEditAsync(SourceRow row, string name, string url, string? mac)
    {
        SheetOverlay.Visibility = Visibility.Collapsed;
        var newName = string.IsNullOrWhiteSpace(name) ? row.Name : name.Trim();
        var typedUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        var isStalker = string.Equals(row.Kind, "stalker", StringComparison.OrdinalIgnoreCase);
        var newUrl = isStalker || row.Url is not null ? typedUrl : row.Url;
        var origin = typedUrl ?? row.ImportOrigin;
        try
        {
            var needsResync = await _services.UpdatePlaylistSourceAsync(
                row.Id, newName, newUrl, origin, mac, CancellationToken.None);
            if (needsResync)
            {
                await RunResyncAsync(row with { Name = newName, Url = newUrl, ImportOrigin = origin });
                return;
            }

            await LoadSourcesAsync();
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void OnOpenCleanNamesSheet(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        var current = row.Cleanup ?? ChannelNameCleanupSettings.Default;
        OpenCleanNamesSheet(row, current.Enabled, current.Strip ?? string.Empty);
    }

    private void OpenCleanNamesSheet(SourceRow row, bool enabled, string words)
    {
        SheetEyebrow.Text = T.Get("Settings.Playlists.MenuEyebrow");
        SheetTitle.Text = T.Get("Settings.Playlists.CleanNames.Title", row.Name);
        SheetText.Text = T.Get("Settings.Playlists.CleanNames.Description");
        SheetChoices.Children.Clear();

        AddPlaylistSheetItem(
            T.Get("Settings.Playlists.CleanNames"),
            new CleanNamesState(row, enabled, words),
            OnToggleCleanNames,
            T.Get(enabled
                ? "Settings.Playlists.CleanNames.On"
                : "Settings.Playlists.CleanNames.Off"),
            OwnTVIcons.Clean);

        var panel = new StackPanel { Margin = new Thickness(14, 6, 14, 12) };
        panel.Children.Add(new TextBlock
        {
            Text = T.Get("Settings.Playlists.CleanNames.Example"),
            Style = (Style)FindResource("SettingsNote"),
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock
        {
            Text = T.Get("Settings.Playlists.CleanNames.Custom"),
            Style = (Style)FindResource("SettingsNote"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
        });
        var wordsBox = new TextBox
        {
            Text = words,
            Margin = new Thickness(0, 6, 0, 6),
        };
        panel.Children.Add(wordsBox);
        var save = new Button
        {
            Content = T.Get("Common.Save"),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
        };
        save.Click += (_, _) => _ = SaveCleanNamesAsync(row, enabled, wordsBox.Text);
        panel.Children.Add(save);
        SheetChoices.Children.Add(panel);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private void OnToggleCleanNames(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: CleanNamesState state })
        {
            return;
        }

        OpenCleanNamesSheet(state.Row, !state.Enabled, state.Words);
    }

    private async Task SaveCleanNamesAsync(SourceRow row, bool enabled, string words)
    {
        var current = row.Cleanup ?? ChannelNameCleanupSettings.Default;
        var strip = string.IsNullOrWhiteSpace(words) ? null : words.Trim();
        if (enabled == current.Enabled && string.Equals(strip, current.Strip, StringComparison.Ordinal))
        {
            SheetOverlay.Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            await _services.PlaylistPreferencesStore.SetNameCleanupAsync(
                row.Id,
                new ChannelNameCleanupSettings(enabled, strip));

            if (enabled || current.Enabled)
            {
                // The visible names only change on the next import, as in the mobile app.
                SheetOverlay.Visibility = Visibility.Collapsed;
                await RunResyncAsync(row);
                return;
            }

            await LoadSourcesAsync();
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnTogglePlaylistDefault(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        try
        {
            await _services.PlaylistPreferencesStore
                .SetDefaultSourceAsync(row.IsDefault ? -1 : row.Id);
            await LoadSourcesAsync();
            SetStatus(T.Get("Settings.Status.Saved"));
            OpenPlaylistSheet(row with { IsDefault = !row.IsDefault });
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadEpgSourcesAsync()
    {
        var sources = await _services.Sources.ListAsync(CancellationToken.None);
        var epgSources = sources
            .Where(source => string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (_route == "leaf:epg-sources")
        {
            Breadcrumb.Text = T.Get("Nav.Settings") + " · " + T.Get("Settings.EpgSources.Count", epgSources.Count);
        }
        RenderEpgFeedRows(epgSources);
    }

    private static string DescribeEpgState(Source source)
    {
        var status = source.EpgStatus switch
        {
            EpgSyncStatus.Connecting => T.Get("Settings.Sources.Epg.Connecting"),
            EpgSyncStatus.Synced => T.Get("Settings.Sources.Epg.Synced"),
            EpgSyncStatus.Failed => T.Get("Settings.Sources.Epg.Failed"),
            _ => T.Get("Settings.Sources.Epg.NotSynced")
        };
        var last = source.EpgLastSyncUtc is { } timestamp
            ? T.Get("Settings.Sources.Epg.LastSync", timestamp.ToLocalTime())
            : T.Get("Settings.Sources.Epg.Never");
        return $"{status} · {last} · {T.Get("Settings.Sources.Epg.Channels", source.EpgChannels)} · " +
               T.Get("Settings.Sources.Epg.Programmes", source.EpgProgrammes);
    }

    private void RenderEpgFeedRows(IReadOnlyList<Source> sources)
    {
        EpgFeedRows.Children.Clear();
        if (sources.Count == 0)
        {
            EpgFeedRows.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.EpgSources.Empty"),
                Style = (Style)FindResource("SettingsNote"),
            });
            return;
        }

        for (var i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var state = new TextBlock
            {
                Style = (Style)FindResource("SettingsRowValue"),
                VerticalAlignment = VerticalAlignment.Center,
                Text = EpgStatusLabel(source),
            };
            var row = new EpgSourceRow(
                source.Id,
                source.Name,
                new CheckBox { IsChecked = source.EpgEnabled },
                new TextBox { Text = source.EpgRefreshHours.ToString(CultureInfo.InvariantCulture) },
                new CheckBox { IsChecked = source.EpgUseLogos },
                null,
                state,
                source.EpgChannels,
                source.EpgProgrammes,
                source.EpgLastSyncUtc,
                source.EpgStatus,
                source.EpgRefreshHours);

            var border = new Border
            {
                Style = (Style)FindResource("SettingsRow"),
                Margin = new Thickness(0, 0, 0, 6),
                Cursor = System.Windows.Input.Cursors.Hand,
                Tag = row,
            };
            border.MouseLeftButtonUp += (_, _) => OpenEpgSourceSheet(row, i, sources.Count);

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(new Path
            {
                Data = OwnTVIcons.Guide,
                Width = 18,
                Height = 18,
                Stretch = Stretch.Uniform,
                Stroke = (Brush)FindResource("MutedTextBrush"),
                StrokeThickness = 1.8,
                Fill = Brushes.Transparent,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var text = new StackPanel
            {
                Margin = new Thickness(12, 0, 12, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Children.Add(new TextBlock { Text = source.Name, Style = (Style)FindResource("SettingsRowTitle") });
            var counts = source.EpgChannels > 0 || source.EpgProgrammes > 0
                ? T.Get("Settings.EpgSources.Counts", source.EpgChannels, source.EpgProgrammes)
                : DescribeEpgState(source);
            var last = source.EpgLastSyncUtc is { } timestamp
                ? T.Get("Settings.Sources.Epg.LastSync", timestamp.ToLocalTime())
                : T.Get("Settings.Sources.Epg.Never");
            text.Children.Add(new TextBlock
            {
                Text = counts,
                Style = (Style)FindResource("SettingsRowLine"),
                TextTrimming = TextTrimming.None,
                TextWrapping = TextWrapping.Wrap,
            });
            text.Children.Add(new TextBlock
            {
                Text = last + "  ·  " + EpgRefreshLabel(source.EpgRefreshHours, source.EpgEnabled),
                Style = (Style)FindResource("SettingsRowLine"),
                TextTrimming = TextTrimming.None,
                TextWrapping = TextWrapping.Wrap,
            });
            Grid.SetColumn(text, 1);
            grid.Children.Add(text);
            Grid.SetColumn(state, 2);
            grid.Children.Add(state);

            border.Child = grid;
            EpgFeedRows.Children.Add(border);
        }
    }

    private static string EpgStatusLabel(Source source) => source.EpgStatus switch
    {
        EpgSyncStatus.Connecting => T.Get("Settings.EpgSources.Status.Syncing"),
        EpgSyncStatus.Failed => T.Get("Settings.EpgSources.Status.Error"),
        EpgSyncStatus.Synced => T.Get("Settings.Playlists.Ok"),
        _ => T.Get("Settings.EpgSources.Status.NotSynced"),
    };

    private static string EpgRefreshLabel(int hours, bool enabled) => enabled
        ? T.Get("Settings.EpgSources.RefreshValue", hours)
        : T.Get("Settings.EpgSources.RefreshOff");

    private void OpenEpgSourceSheet(EpgSourceRow row, int index, int total)
    {
        SheetEyebrow.Text = T.Get("Settings.EpgSources.MenuEyebrow");
        SheetTitle.Text = row.Name;
        SheetText.Text = total > 1
            ? T.Get("Settings.EpgSources.Priority", index + 1, total)
            : T.Get("Settings.EpgSources.Counts", row.Channels, row.Programmes);
        SheetChoices.Children.Clear();

        if (row.Status == EpgSyncStatus.Connecting)
        {
            AddPlaylistSheetItem(T.Get("Common.Cancel"), row, null);
        }
        else
        {
            AddPlaylistSheetItem(T.Get("Settings.EpgSources.SyncNow"), row, OnSyncEpgSource);
        }
        AddPlaylistSheetItem(T.Get("Settings.EpgSources.Edit"), row, null);
        if (total > 1)
        {
            AddPlaylistSheetItem(T.Get("Settings.EpgSources.MoveUp"), row, null);
            AddPlaylistSheetItem(T.Get("Settings.EpgSources.MoveDown"), row, null);
        }
        AddPlaylistSheetItem(T.Get("Settings.EpgSources.UseLogos"), row, OnToggleEpgLogos,
            row.Logos.IsChecked == true ? T.Get("Settings.EpgSources.On") : T.Get("Settings.EpgSources.Off"));
        AddPlaylistSheetItem(T.Get("Settings.EpgSources.AutoRefresh"), row, OnOpenEpgRefreshSheet,
            EpgRefreshLabel(row.RefreshHours, row.Enable.IsChecked == true));
        AddPlaylistSheetItem(T.Get("Settings.EpgSources.Delete"), row, null);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private async void OnToggleEpgLogos(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EpgSourceRow row })
        {
            return;
        }

        var source = await _services.Sources.GetAsync(row.Id, CancellationToken.None);
        if (source is null)
        {
            return;
        }

        var logos = !source.EpgUseLogos;
        SheetOverlay.Visibility = Visibility.Collapsed;
        try
        {
            await _services.Sources.SaveEpgConfigAsync(
                row.Id, source.EpgEnabled, source.EpgRefreshHours, logos, CancellationToken.None);
            await LoadEpgSourcesAsync();
            SetStatus(T.Get("Settings.EpgSources.LogosSaved",
                logos ? T.Get("Settings.EpgSources.On") : T.Get("Settings.EpgSources.Off")));
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save EPG logo preference", ex);
            SetStatus(ex.Message);
        }
    }

    private void OnOpenEpgRefreshSheet(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EpgSourceRow row })
        {
            return;
        }

        SheetEyebrow.Text = row.Name;
        SheetTitle.Text = T.Get("Settings.EpgSources.AutoRefresh");
        SheetText.Text = T.Get("Settings.EpgSources.AutoRefreshHint");
        SheetChoices.Children.Clear();

        AddEpgRefreshChoice(row, T.Get("Settings.EpgSources.RefreshOff"), 0);
        foreach (var hours in new[] { 1, 3, 6, 12, 24, 48 })
        {
            AddEpgRefreshChoice(row, T.Get("Settings.EpgSources.RefreshValue", hours), hours);
        }
        AddPlaylistSheetItem(T.Get("Settings.EpgSources.ManualDays"), row, null);

        SheetOverlay.Visibility = Visibility.Visible;
    }

    private void AddEpgRefreshChoice(EpgSourceRow row, string label, int hours)
    {
        var button = new Button
        {
            Content = label,
            Tag = new EpgRefreshChoice(row, hours),
            Height = 34,
            Margin = new Thickness(0, 0, 0, 6),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
        };
        button.Click += OnEpgRefreshSelected;
        SheetChoices.Children.Add(button);
    }

    private async void OnEpgRefreshSelected(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EpgRefreshChoice choice })
        {
            return;
        }

        var source = await _services.Sources.GetAsync(choice.Row.Id, CancellationToken.None);
        if (source is null)
        {
            return;
        }

        var enabled = choice.Hours > 0;
        var hours = enabled ? choice.Hours : source.EpgRefreshHours;
        SheetOverlay.Visibility = Visibility.Collapsed;
        try
        {
            await _services.Sources.SaveEpgConfigAsync(
                choice.Row.Id, enabled, hours, source.EpgUseLogos, CancellationToken.None);
            await LoadEpgSourcesAsync();
            SetStatus(T.Get("Settings.EpgSources.RefreshSaved", EpgRefreshLabel(hours, enabled)));
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save EPG refresh preference", ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadSourceFiltersAsync()
    {
        var filters = await _services.SourceFilterStore.LoadAsync();
        CategoryRegexBox.Text = filters.CategoryRegex;
        ShowHiddenCategoriesCheck.IsChecked = filters.ShowHiddenCategories;
        RegexResultText.Text = string.Empty;
    }

    private async Task LoadClockAsync()
    {
        _overlay = await _services.OverlaySettingsStore.LoadAsync();
        ClockEnabledCheck.IsChecked = _overlay.ClockEnabled;
        ClockFontSizeBox.Text = _overlay.ClockFontSize.ToString(CultureInfo.InvariantCulture);
    }

    private void OnOpenSourceFilters(object sender, RoutedEventArgs e) =>
        OpenRoute("leaf:source-filters");

    private void OnTestCategoryRegex(object sender, RoutedEventArgs e)
    {
        var pattern = CategoryRegexBox.Text.Trim();
        var regex = CategoryNameFilter.Compile(pattern);
        if (!CategoryNameFilter.IsValid(pattern))
        {
            RegexResultText.Text = T.Get("Settings.Sources.InvalidRegex");
            return;
        }

        var categories = _services.Categories
            .ListAllAsync(null, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        var live = regex is null
            ? T.Get("Settings.Sources.Visible", categories.Count)
            : T.Get("Settings.Sources.Matches", categories.Count(category => CategoryNameFilter.IsMatch(category.Name, regex)));
        var vod = _services.VodQuery
            .CountMatchingCategoriesAsync(pattern, CancellationToken.None)
            .GetAwaiter()
            .GetResult();
        RegexResultText.Text = string.Concat(
            live,
            " · ",
            T.Get("Settings.Sources.MatchesVod", vod.Categories, vod.Titles));
    }

    private async void OnResyncSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        SheetOverlay.Visibility = Visibility.Collapsed;
        var answer = MessageBox.Show(
            Window.GetWindow(this),
            T.Get("Settings.Sources.ResyncConfirm", row.Name),
            T.Get("Settings.Sources.ResyncTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunResyncAsync(row);
    }

    private async void OnResyncSourceRemoveMissing(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        SheetOverlay.Visibility = Visibility.Collapsed;
        var answer = MessageBox.Show(
            Window.GetWindow(this),
            T.Get("Settings.Playlists.ResyncRemoveConfirm", row.Name),
            T.Get("Settings.Playlists.ResyncRemoveTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunResyncAsync(row, removeMissing: true);
    }

    private void OnCancelResync(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row } ||
            !_resyncCts.TryGetValue(row.Id, out var cts))
        {
            return;
        }

        SetStatus(T.Get("Settings.Sources.ResyncCancelling", row.Name));
        cts.Cancel();
        SheetOverlay.Visibility = Visibility.Collapsed;
    }

    private async Task RunResyncAsync(SourceRow row, bool removeMissing = false)
    {
        if (_resyncCts.ContainsKey(row.Id))
        {
            return;
        }

        var cts = new CancellationTokenSource();
        _resyncCts[row.Id] = cts;
        SetStatus(T.Get("Settings.Sources.Resyncing", row.Name));
        _syncingSources.Add(row.Id);
        await LoadSourcesAsync();
        _services.ReportProgress(T.Get("Progress.Resync"), row.Name);
        try
        {
            var result = await Task.Run(() =>
                _services.ResyncSourceAsync(row.Id, cts.Token, removeMissing));
            var status = T.Get(
                "Settings.Sources.ResyncDone",
                result.Channels.Channels,
                result.Channels.Categories,
                result.Vod.Titles,
                result.Vod.Episodes);
            if (result.Vod.Warnings.Count > 0)
            {
                status += " · " + T.Get(
                    "Settings.Sources.ResyncWarnings", string.Join("; ", result.Vod.Warnings));
            }

            SetStatus(status);
            await LoadSourcesAsync();
            await LoadInfoAsync();
        }
        catch (OperationCanceledException)
        {
            SetStatus(T.Get("Settings.Sources.ResyncCancelled", row.Name));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Sources.ResyncFailed"), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            _resyncCts.Remove(row.Id);
            _syncingSources.Remove(row.Id);
            cts.Dispose();
            await LoadSourcesAsync();
            _services.ClearProgress();
        }
    }

    private async void OnDeleteSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        SheetOverlay.Visibility = Visibility.Collapsed;
        var answer = MessageBox.Show(
            Window.GetWindow(this),
            T.Get("Settings.Playlists.DeleteConfirm", row.Name),
            T.Get("Settings.Playlists.DeleteTitle"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        SetStatus(T.Get("Settings.Playlists.Deleting", row.Name));
        _deletingSources.Add(row.Id);
        await LoadSourcesAsync();
        try
        {
            await _services.DeleteSourceAsync(row.Id);
            SetStatus(T.Get("Settings.Playlists.Deleted", row.Name));
            await LoadSourcesAsync();
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Playlists.DeleteFailed"), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            _deletingSources.Remove(row.Id);
            await LoadSourcesAsync();
        }
    }

    private async void OnSaveStalkerSettings(object sender, RoutedEventArgs e)
    {
        if (!TryGetSettings(out var settings))
        {
            return;
        }

        try
        {
            await _services.SaveEpgSettingsAsync(settings);
            _settings = settings;
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnSaveSourceFilters(object sender, RoutedEventArgs e)
    {
        if (!TryGetSourceFilters(out var regex, out var showHidden))
        {
            return;
        }

        try
        {
            await _services.SaveSourceFiltersAsync(regex, showHidden);
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnSaveClock(object sender, RoutedEventArgs e)
    {
        if (!TryGetOverlayPreferences(out var overlay))
        {
            return;
        }

        try
        {
            await _services.SaveOverlaySettingsAsync(overlay);
            _overlay = overlay;
            ClockEnabledCheck.IsChecked = overlay.ClockEnabled;
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private static bool IsValidPortalUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
        !string.IsNullOrWhiteSpace(uri.Host);

    private static bool IsValidMac(string value)
    {
        var parts = value.Split(':');
        return parts.Length == 6 && parts.All(part =>
            part.Length == 2 && part.All(Uri.IsHexDigit));
    }

    private async void OnStartStalkerImport(object sender, RoutedEventArgs e)
    {
        StalkerMacError.Visibility = Visibility.Collapsed;
        var portal = PortalBox.Text.Trim();
        var mac = MacBox.Text.Trim();
        if (!IsValidPortalUrl(portal))
        {
            SetStatus(T.Get("Stalker.AddressRequired"));
            return;
        }

        if (!IsValidMac(mac))
        {
            StalkerMacError.Visibility = Visibility.Visible;
            SetStatus(T.Get("Stalker.MacRequired"));
            return;
        }

        if (!TryGetSettings(out var settings))
        {
            return;
        }

        var provider = string.IsNullOrWhiteSpace(SourceNameBox.Text)
            ? portal
            : SourceNameBox.Text.Trim();

        IsEnabled = false;
        try
        {
            await _services.SaveEpgSettingsAsync(settings);
            SetStatus(T.Get("Main.ImportingStalker"));
            var result = await Task.Run(
                () => _services.ImportStalkerLibraryAsync(provider, ct: CancellationToken.None));
            _settings = settings;
            SetStatus(T.Get(
                "Main.StalkerLibraryResult",
                result.Channels.Channels,
                result.Channels.Categories,
                result.Vod.Titles,
                result.Vod.Episodes));
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Main.StalkerImportFailed", ex.Message), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private async void OnSyncEpgSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EpgSourceRow row })
        {
            return;
        }

        SheetOverlay.Visibility = Visibility.Collapsed;
        if (!int.TryParse(row.Hours.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var hours) ||
            hours is < 1 or > 720)
        {
            SetStatus(T.Get("Settings.Sources.Epg.InvalidHours"));
            return;
        }

        if (row.Sync is not null)
        {
            row.Sync.IsEnabled = false;
        }
        SetStatus(T.Get("Settings.Sources.Epg.Syncing", row.Name));
        try
        {
            await _services.Sources.SaveEpgConfigAsync(
                row.Id,
                row.Enable.IsChecked == true,
                hours,
                row.Logos.IsChecked == true,
                CancellationToken.None);
            var source = await _services.Sources.GetAsync(row.Id, CancellationToken.None);
            if (source is not null)
            {
                row.State.Text = DescribeEpgState(source with { EpgStatus = EpgSyncStatus.Connecting });
            }

            var progress = new Progress<EpgFetchProgress>(value =>
                SetStatus(T.Get("Settings.Epg.Refreshing", value.Completed, value.Total)));
            var now = DateTimeOffset.UtcNow;
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(row.Id, now, null, progress, CancellationToken.None),
                CancellationToken.None);
            await LoadEpgSourcesAsync();
            await LoadInfoAsync();
            SetStatus(T.Get("Settings.Sources.Epg.SyncedNow", result.Programmes, result.Channels));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Sources.Epg.SyncFailed", row.Name, ex.Message), ex);
            await LoadEpgSourcesAsync();
            SetStatus(T.Get("Settings.Sources.Epg.SyncFailed", row.Name, ex.Message));
        }
        finally
        {
            if (row.Sync is not null)
            {
                row.Sync.IsEnabled = true;
            }
        }
    }

    private async void OnLanguageChanged(object? sender, EventArgs e)
    {
        if (!IsLoaded)
        {
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            SettingsCatalog.Reload();
            var route = _route;
            if (route is null)
            {
                ShowRoot();
            }
            else
            {
                OpenRoute(route);
            }
        });
        await LoadInfoAsync();
        await LoadSourcesAsync();
        await RefreshDynamicRowsAsync();
        RenderCurrentPage();
        ApplySearch();
    }

    private void OnOpenReleases(object sender, RoutedEventArgs e) =>
        AppServices.OpenFile(UpdateDistribution.ReleasesPageUrl);
}
