using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Media;
using System.Windows.Media.Animation;
using OwnTV.Core.Domain;
using OwnTV.Core.F2;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Core.Reminder;
using OwnTV.Core.Sports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Theming;
using Brush = System.Windows.Media.Brush;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Orientation = System.Windows.Controls.Orientation;
using Panel = System.Windows.Controls.Panel;
using Path = System.Windows.Shapes.Path;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Application preferences hosted inside the single main window.</summary>
public partial class SettingsView : UserControl
{
    private readonly AppServices _services;

    /// <summary>Raised when the `< More` breadcrumb is used to return to the More menu.</summary>
    public event EventHandler? BackToMoreRequested;

    private EpgSettings _settings = new(null, null);
    private OverlayPreferences _overlay = OverlayPreferences.Default;
    private UiPreferences _ui = UiPreferences.Default;
    private GeneralSettings _general = new();

    // Android page-title rule (MobileShell.kt): the rail arrives at 600dp window width and
    // the header title is 34sp with the rail, 28sp without it. The Windows shell shows its
    // rail at every width (its only compact signal is rail height, NavigationRail), so the
    // canonical 600dp boundary is applied here to this view's own width; Settings type is
    // 1:1 with Android sp, hence 600 DIP / 34 DIP / 28 DIP.
    private const double TabletTitleMinWidthDip = 600;
    private const double CompactTitleFontSizeDip = 28;
    private const double TabletTitleFontSizeDip = 34;

    private bool _loadedOnce;
    private Window? _hostWindow;
    private string? _route;
    private readonly HashSet<string> _pins = new(StringComparer.Ordinal)
    {
        "live_preview", "preview_sound", "channel_numbers", "hdr", "autoplay", "updates",
    };

    private sealed record StepRange(int Min, int Max, int Step);

    private static readonly HashSet<string> GeneralSwitchKeys = new(StringComparer.Ordinal)
    {
        "ambient_glow", "animations", "autoplay", "resume", "pause_seek",
        "gestures", "hdr", "passthrough", "volume_boost", "channel_numbers", "channel_logos",
        "guide_follow_live", "guide_catchup", "watch_history",
        "wifi_only", "home_trending",
        "home_hero_preview", "home_live_row", "home_movies_row", "home_series_row",
        "browse_last_category", "browse_guide_follow", "browse_last_item", "menu_quick_actions",
        "menu_details", "subtitle_normalize", "persist_choices",
        "feature.f2", "feature.f3", "feature.f4a", "feature.f5", "feature.f6", "feature.f7",
    };

    private static readonly HashSet<string> LiveSlugs = new(StringComparer.Ordinal)
    {
        "live-preview", "category-order", "guide-density", "keep-watching", "clear-history",
        "recordings", "schedule", "storage", "preroll", "tune-timeout", "catchup-sources",
    };

    private static readonly HashSet<string> AppSlugs = new(StringComparer.Ordinal)
    {
        "language", "updates", "sports", "sports-leagues", "sports-teams", "sports-alerts",
        "proxy", "dns", "app-lock", "app-diagnostics",
    };

    private static readonly HashSet<string> ProfileSlugs = new(StringComparer.Ordinal)
    {
        "profiles", "profile-lock", "parental",
    };

    private static readonly Dictionary<string, StepRange> GeneralStepRanges = new(StringComparer.Ordinal)
    {
        ["popup_size"] = new(80, 150, 10),
        ["guide_size"] = new(80, 150, 10),
        ["highlight_thickness"] = new(1, 6, 1),
        ["glass_darken"] = new(0, 100, 5),
        ["glass_blur"] = new(0, 24, 2),
        ["glass_opacity"] = new(20, 100, 5),
        ["font_size"] = new(10, 20, 1),
        ["popup_font_size"] = new(10, 20, 1),
        ["seek_step"] = new(5, 60, 5),
        ["volume_step"] = new(1, 20, 1),
        ["zoom"] = new(50, 200, 10),
        ["brightness"] = new(0, 100, 5),
        ["subtitle_size"] = new(50, 250, 10),
        ["subtitle_position"] = new(0, 150, 5),
        ["subtitle_background"] = new(-1, 100, 10),
        ["download_connections"] = new(1, 8, 1),
        ["download_provider_cap"] = new(1, 8, 1),
    };

    private static readonly HashSet<string> GeneralStepKeys = new(GeneralStepRanges.Keys, StringComparer.Ordinal);

    private static readonly Dictionary<string, string[]> GeneralChoiceCanonicals = new(StringComparer.Ordinal)
    {
        ["theme"] = ["system", "dark", "light"],
        ["accent"] = ["teal", "blue", "violet", "green", "amber"],
        ["live_opens_in"] = ["list", "guide"],
        ["vod_view"] = ["list", "grid"],
        ["highlight_color"] = ["teal", "blue", "violet", "green", "amber"],
        ["glass_background"] = ["plain", "picture"],
        ["glass_look"] = ["sharp", "soft"],
        ["ui_font"] = ["system", "jakarta", "segoe"],
        ["popup_font"] = ["system", "jakarta", "segoe"],
        ["home_trending_style"] = ["banner", "strip"],
        ["metadata_source"] = ["off", "provider", "tmdb"],
        ["aspect"] = ["fit", "fill", "stretch", "original", "16:9", "4:3"],
        ["fps"] = ["0", "24", "30", "50", "60"],
        ["latency_profile"] = ["low", "medium", "high"],
        ["audio_track"] = ["auto", "off", "por", "eng"],
        ["subtitle_track"] = ["auto", "off", "por", "eng"],
        ["subtitle_font"] = ["sans-serif", "serif", "monospace"],
        ["subtitle_color"] = ["", "#FFFFFF", "#FFFF00", "#00FFFF", "#00FF00"],
        ["subtitle_anchor"] = SubtitleStyle.Anchors.ToArray(),
        ["reminder_lead"] = ["0", "1", "5"],
    };

    private static readonly HashSet<string> GeneralChoiceKeys = new(GeneralChoiceCanonicals.Keys, StringComparer.Ordinal);

    private bool _dataReady;
    private SourceRow? _testRow;
    private SourceTestResult? _testResult;
    private ConnectionLimitInfo? _testLimit;
    private CancellationTokenSource? _testCts;
    private CancellationTokenSource? _importCts;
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
        SizeChanged += OnSizeChanged;
        T.LanguageChanged += OnLanguageChanged;
        _services.EpgChanged += OnEpgChanged;
        ShowRoot();
    }

    private void OnSizeChanged(object sender, SizeChangedEventArgs e) =>
        UpdateResponsiveLayout(ActualWidth);

    // Esc follows the same priorities as the mouse back button (sheet 100 > section 50 >
    // menu 10) via BackNavigation; inside a text field Esc is left to the field itself.
    // Subscribed on the host window (see OnLoaded) rather than on this view so it also fires
    // when focus currently sits on the window itself after a re-render (e.g. saving a
    // stepper rebuilds the page and drops focus); TryHandleBack only resolves visible,
    // enabled back buttons of this view, so other screens are unaffected.
    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Escape
            && System.Windows.Input.Keyboard.FocusedElement is not TextBoxBase
            && BackNavigation.TryHandleBack(this))
        {
            e.Handled = true;
        }
    }

    /// <summary>
    /// Applies the width-dependent page-title size for the given host width in DIPs,
    /// following the same forwarding pattern as <see cref="HomeView.UpdateResponsiveLayout"/>:
    /// tablet layout (width at or above <see cref="TabletTitleMinWidthDip"/>) gets the 34 DIP
    /// title, compact layouts keep the current 28 DIP. Only this view's own PageTitle changes.
    /// </summary>
    internal void UpdateResponsiveLayout(double availableWidthDip)
    {
        if (availableWidthDip <= 0)
        {
            return;
        }

        PageTitle.FontSize = availableWidthDip >= TabletTitleMinWidthDip
            ? TabletTitleFontSizeDip
            : CompactTitleFontSizeDip;
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_hostWindow is not null)
        {
            _hostWindow.PreviewKeyDown -= OnPreviewKeyDown;
            _hostWindow = null;
        }
        SizeChanged -= OnSizeChanged;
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
        var hostWindow = Window.GetWindow(this);
        if (hostWindow is not null && !ReferenceEquals(_hostWindow, hostWindow))
        {
            _hostWindow = hostWindow;
            _hostWindow.PreviewKeyDown += OnPreviewKeyDown;
        }

        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        _ui = _services.UiPreferences;
        _general = _services.GeneralSettings;
        ApplyPopupScale();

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
        .SelectMany(section => section.Rows)
        .Concat(SettingsCatalog.Leaves
            .Where(leaf => leaf.Slug != "stalker")
            .SelectMany(leaf => leaf.Sections)
            .SelectMany(section => section.Rows));

    private SettingRowInfo? FindRow(string key) => AllRows().FirstOrDefault(row => row.Key == key);

    private IEnumerable<SettingRowInfo> VisibleRows(IEnumerable<SettingRowInfo> rows) => rows
        .Where(row => FeatureVisibility.Row(row.Key, _services.GeneralSettings));

    private IEnumerable<SettingSectionInfo> VisibleSections(IEnumerable<SettingSectionInfo> sections)
    {
        foreach (var section in sections)
        {
            var rows = VisibleRows(section.Rows).ToArray();
            if (rows.Length == 0)
            {
                continue;
            }

            var visible = new SettingSectionInfo { Title = section.Title, Note = section.Note };
            visible.Rows.AddRange(rows);
            yield return visible;
        }
    }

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
        SetValue("playlists", T.Get("Settings.Playlists.Count", sources.Count));
        var epgSources = sources.Count(source =>
            string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase));
        var epgFeeds = await _services.ListEpgFeedsAsync(CancellationToken.None);
        SetValue("epg_sources", T.Get("Settings.EpgSources.Count", epgSources + epgFeeds.Count));
        SetValue("recordings", (await _services.RecordingScheduleStore.ListAsync()).Count.ToString());
        _ui = _services.UiPreferences;
        _general = _services.GeneralSettings;
        _overlay = await _services.OverlaySettingsStore.LoadAsync();
        SetValue("ui_scale", _ui.ScalePercent + "%");
        SetValue("clock", OnOff(_overlay.ClockEnabled));
        SetValue("clock_size", _overlay.ClockFontSize.ToString(CultureInfo.InvariantCulture));
        SetValue("language", AppLanguages.DisplayName(_services.Language.Culture));
        SetValue("settings_lock", OnOff(_general.GetBool("settings_lock")));
        SetValue("profile_lock", OnOff(_general.GetBool("profile_lock")));
        SetValue("measured_stats", OnOff(_general.GetBool("measured_stats")));
        SetValue("logging", OnOff(_general.GetBool("logging")));
        var profiles = await _services.Profiles.ListAsync();
        var currentProfile = await _services.Profiles.CurrentAsync();
        SetValue("profile_add", profiles.Count.ToString());
        SetValue("profile_one", currentProfile?.Name ?? string.Empty);
        SetValue("profile_parental", profiles.Count(profile => profile.IsKids).ToString());
        SetValue("updates", _services.UpdateSettings.AutoCheckEnabled
            ? T.Get("Settings.AppUpdates.Auto")
            : T.Get("Settings.AppUpdates.Manual"));
        SetValue("tmdbKey", (await _services.VodLibraryStore.GetSettingAsync("tmdbKey")) ?? string.Empty);
        SetValue("metadata_source", GeneralChoiceLabel("metadata_source", _general.Get("metadata_source")));
        SetValue("metadata_language", _general.Get("metadata_language"));
        SetValue("subtitle_language", _general.Get("subtitle_language"));
        var latencyLabels = new[]
        {
            T.Get("Settings.Player.Latency.Low"),
            T.Get("Settings.Player.Latency.Medium"),
            T.Get("Settings.Player.Latency.High"),
        };
        var latencyIndex = CanonicalIndex("latency_profile", _general.Get("latency_profile"));
        SetValue("latency", latencyLabels[Math.Clamp(latencyIndex, 0, latencyLabels.Length - 1)]);
        SetValue("external_player", OnOff(!string.IsNullOrWhiteSpace(_general.Get("external_player_path"))));
        SetValue("subtitle_appearance", _general.Get("subtitle_size") + "%");

        foreach (var key in GeneralSwitchKeys)
        {
            SetValue(key, OnOff(_general.GetBool(key)));
        }
        foreach (var key in GeneralStepKeys)
        {
            SetValue(key, FormatStep(key, _general.GetInt(key)));
        }
        foreach (var key in GeneralChoiceKeys)
        {
            SetValue(key, GeneralChoiceLabel(key, _general.Get(key)));
        }
        var picture = _general.Get("glass_picture");
        SetValue("glass_picture", string.IsNullOrWhiteSpace(picture)
            ? L("Nenhuma", "None")
            : System.IO.Path.GetFileName(picture));
        ApplyPopupScale();
    }

    private static string FormatStep(string key, int value)
    {
        var text = value.ToString(CultureInfo.InvariantCulture);
        if (key == "seek_step")
        {
            return text + " s";
        }
        return key is "popup_size" or "guide_size" or "glass_darken" or "glass_opacity"
            or "zoom" or "brightness" or "subtitle_size" or "subtitle_background"
            ? text + "%"
            : text;
    }

    private void ApplyPopupScale()
    {
        var scale = Math.Clamp(_general.GetInt("popup_size"), 80, 150) / 100d;
        SheetBorder.Width = 480 * scale;
        SheetBorder.Height = 520 * scale;
    }

    private static int CanonicalIndex(string key, string canonical) =>
        GeneralChoiceCanonicals.TryGetValue(key, out var canonicals)
            ? Array.IndexOf(canonicals, canonical)
            : -1;

    private string GeneralChoiceLabel(string key, string canonical)
    {
        var choices = FindRow(key)?.Choices;
        var index = CanonicalIndex(key, canonical);
        return index >= 0 && choices is not null && index < choices.Count ? choices[index] : canonical;
    }

    private static string GeneralChoiceValue(SettingRowInfo row, string label)
    {
        if (!GeneralChoiceCanonicals.TryGetValue(row.Key, out var canonicals) || canonicals.Length == 0)
        {
            return label;
        }
        for (var i = 0; i < row.Choices.Count; i++)
        {
            if (string.Equals(row.Choices[i], label, StringComparison.OrdinalIgnoreCase))
            {
                return canonicals[Math.Min(i, canonicals.Length - 1)];
            }
        }
        return canonicals[0];
    }

    private static bool IsPt => T.Culture.Name.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

    private static string L(string pt, string en) => IsPt ? pt : en;

    private void ShowRoot()
    {
        _route = null;
        RootPanel.Visibility = Visibility.Visible;
        GroupPanel.Visibility = Visibility.Collapsed;
        LeafPanel.Visibility = Visibility.Collapsed;
        PlaylistsPanel.Visibility = Visibility.Collapsed;
        AddSourcePanel.Visibility = Visibility.Collapsed;
        EpgSourcesPanel.Visibility = Visibility.Collapsed;
        StalkerPanel.Visibility = Visibility.Collapsed;
        SourceFiltersPanel.Visibility = Visibility.Collapsed;
        ClockPanel.Visibility = Visibility.Collapsed;
        UpdatesPanel.Visibility = Visibility.Collapsed;
        AppInfoPanel.Visibility = Visibility.Collapsed;
        ContentPanel.Visibility = Visibility.Collapsed;
        PlayerPanel.Visibility = Visibility.Collapsed;
        LivePanel.Visibility = Visibility.Collapsed;
        AppPanel.Visibility = Visibility.Collapsed;
        ProfilePanel.Visibility = Visibility.Collapsed;
        BackButton.Visibility = Visibility.Collapsed;
        MoreBackButton.Visibility = Visibility.Visible;
        SettingsBackButton.Visibility = Visibility.Collapsed;
        StreamingTopButton.Visibility = Visibility.Collapsed;
        MoreBackText.Text = T.Get("Nav.More");
        SettingsBackText.Text = T.Get("Nav.Settings");
        PageTitle.Text = T.Get("Settings.Title");
        PageHint.Text = T.Get("Settings.RootHint");
        PageHint.Visibility = Visibility.Visible;
        Breadcrumb.Text = string.Empty;
        SearchBox.Text = string.Empty;
        RefreshGroupCards();
    }

    private void RefreshGroupCards()
    {
        GroupCards.Children.Clear();
        foreach (var group in SettingsCatalog.Groups.Where(group =>
                     FeatureVisibility.Group(group.Slug, _services.GeneralSettings)))
        {
            GroupCards.Children.Add(CreateGroupCard(group));
        }

        ApplySearch();
    }

    private Button CreateGroupCard(SettingsGroupInfo group)
    {
        // SVG `grupo-*` cards; preserve dynamic group icon/content. A real Button gives the
        // card native Tab/Enter/Space semantics; the style template keeps the Border geometry.
        var card = new Button
        {
            Style = (Style)FindResource("SettingsCardButton"),
            Margin = new Thickness(4),
            Tag = group.Route,
            Cursor = System.Windows.Input.Cursors.Hand,
        };
        System.Windows.Automation.AutomationProperties.SetName(card, group.Title);
        card.Click += (_, _) => OpenRoute(group.Route);

        var grid = new Grid();
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var top = new Grid { Height = 18 };
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Group icons must match SVG `<use width=16 height=16>`; no transform can scale them up.
        // Android GroupCard glyph is 18dp, used 1:1 here like the card's 13.5pt title type.
        var icon = new Path
        {
            Data = group.Icon,
            Width = 18,
            Height = 18,
            Stretch = Stretch.Uniform,
            Stroke = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xA7, 0xB3, 0xAE)),
            StrokeThickness = 1.8,
            Fill = Brushes.Transparent,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
            Margin = new Thickness(0),
            ClipToBounds = true,
        };
        top.Children.Add(icon);
        var count = new TextBlock
        {
            Text = GroupCount(group).ToString(),
            Style = (Style)FindResource("SettingsCardCount"),
            Margin = new Thickness(0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            VerticalAlignment = System.Windows.VerticalAlignment.Center,
        };
        Grid.SetColumn(count, 2);
        top.Children.Add(count);
        grid.Children.Add(top);

        var title = new TextBlock
        {
            Text = group.Title,
            Style = (Style)FindResource("SettingsCardTitle"),
            Margin = new Thickness(0, 12, 0, 0),
        };
        Grid.SetRow(title, 1);
        grid.Children.Add(title);

        var summary = new TextBlock
        {
            Text = group.Summary,
            Style = (Style)FindResource("SettingsCardSummary"),
            Margin = new Thickness(0, 2, 0, 0),
        };
        Grid.SetRow(summary, 2);
        grid.Children.Add(summary);

        card.Content = grid;
        return card;
    }

    private int GroupCount(SettingsGroupInfo group) => group.Slug == "quick"
        ? VisibleRows(_pins.Select(FindRow).Where(row => row is not null).Cast<SettingRowInfo>()).Count()
        : VisibleSections(group.Sections).Sum(section =>
            section.Rows.Count(row => row.Key != "profile_add"));

    private void OpenRoute(string? route)
    {
        if (string.IsNullOrEmpty(route))
        {
            return;
        }

        if (route.StartsWith("group:", StringComparison.Ordinal))
        {
            var group = SettingsCatalog.FindGroup(route[6..]);
            if (group is null || !FeatureVisibility.Group(group.Slug, _services.GeneralSettings))
            {
                return;
            }
            _route = route;
            RootPanel.Visibility = Visibility.Collapsed;
            LeafPanel.Visibility = Visibility.Collapsed;
            PlaylistsPanel.Visibility = Visibility.Collapsed;
            AddSourcePanel.Visibility = Visibility.Collapsed;
            EpgSourcesPanel.Visibility = Visibility.Collapsed;
            StalkerPanel.Visibility = Visibility.Collapsed;
            SourceFiltersPanel.Visibility = Visibility.Collapsed;
            ClockPanel.Visibility = Visibility.Collapsed;
            UpdatesPanel.Visibility = Visibility.Collapsed;
            AppInfoPanel.Visibility = Visibility.Collapsed;
            ContentPanel.Visibility = Visibility.Collapsed;
            PlayerPanel.Visibility = Visibility.Collapsed;
            LivePanel.Visibility = Visibility.Collapsed;
            AppPanel.Visibility = Visibility.Collapsed;
            ProfilePanel.Visibility = Visibility.Collapsed;
            GroupPanel.Visibility = Visibility.Visible;
            BackButton.Visibility = Visibility.Collapsed;
            MoreBackButton.Visibility = Visibility.Collapsed;
            SettingsBackButton.Visibility = Visibility.Visible;
            StreamingTopButton.Visibility = Visibility.Visible;
            PageTitle.Text = group.Title;
            PageHint.Text = group.Summary;
            PageHint.Visibility = Visibility.Collapsed;
            SettingsBackText.Text = T.Get("Nav.Settings") + " · " + T.Get("Settings.SettingCount", GroupCount(group));
            Breadcrumb.Text = string.Empty;
            RenderGroup(group);
        }
        else if (route.StartsWith("leaf:", StringComparison.Ordinal))
        {
            var leaf = SettingsCatalog.FindLeaf(route[5..]);
            if (leaf is null || !FeatureVisibility.Leaf(leaf.Slug, _services.GeneralSettings))
            {
                return;
            }
            _route = route;
            RootPanel.Visibility = Visibility.Collapsed;
            GroupPanel.Visibility = Visibility.Collapsed;
            if (leaf.Slug == "playlists")
            {
                BackButton.Visibility = Visibility.Collapsed;
                MoreBackButton.Visibility = Visibility.Collapsed;
                SettingsBackButton.Visibility = Visibility.Visible;
                StreamingTopButton.Visibility = Visibility.Collapsed;
                SettingsBackText.Text = T.Get("Nav.Settings") + " · " + leaf.GroupTitle;
                PageHint.Visibility = Visibility.Collapsed;
                Breadcrumb.Text = string.Empty;
            }
            else
            {
                BackButton.Visibility = Visibility.Visible;
                MoreBackButton.Visibility = Visibility.Visible;
                SettingsBackButton.Visibility = Visibility.Collapsed;
                MoreBackText.Text = T.Get("Nav.More");
                PageHint.Text = leaf.GroupTitle;
                PageHint.Visibility = Visibility.Visible;
                Breadcrumb.Text = T.Get("Nav.Settings") + " · " + leaf.GroupTitle;
            }
            PageTitle.Text = leaf.Title;

            var dynamic = leaf.Slug is "playlists" or "epg-sources" or "stalker" or "source-filters"
                or "clock" or "updates" or "app-info" or "customize" or "metadata"
                or "open-subtitles" or "delete-subtitles" or "latency" or "playback" or "external-player"
                or "subtitle-appearance" || LiveSlugs.Contains(leaf.Slug)
                || AppSlugs.Contains(leaf.Slug) || ProfileSlugs.Contains(leaf.Slug);
            LeafPanel.Visibility = dynamic ? Visibility.Collapsed : Visibility.Visible;
            PlaylistsPanel.Visibility = leaf.Slug == "playlists" ? Visibility.Visible : Visibility.Collapsed;
            AddSourcePanel.Visibility = Visibility.Collapsed;
            EpgSourcesPanel.Visibility = leaf.Slug == "epg-sources" ? Visibility.Visible : Visibility.Collapsed;
            StalkerPanel.Visibility = leaf.Slug == "stalker" ? Visibility.Visible : Visibility.Collapsed;
            SourceFiltersPanel.Visibility = leaf.Slug == "source-filters" ? Visibility.Visible : Visibility.Collapsed;
            ClockPanel.Visibility = leaf.Slug == "clock" ? Visibility.Visible : Visibility.Collapsed;
            UpdatesPanel.Visibility = leaf.Slug == "updates" ? Visibility.Visible : Visibility.Collapsed;
            AppInfoPanel.Visibility = leaf.Slug == "app-info" ? Visibility.Visible : Visibility.Collapsed;
            ContentPanel.Visibility = leaf.Slug is "customize" or "metadata" or "open-subtitles" or "delete-subtitles"
                ? Visibility.Visible
                : Visibility.Collapsed;
            PlayerPanel.Visibility = leaf.Slug is "latency" or "external-player" or "subtitle-appearance"
                ? Visibility.Visible
                : Visibility.Collapsed;
            LivePanel.Visibility = LiveSlugs.Contains(leaf.Slug)
                ? Visibility.Visible
                : Visibility.Collapsed;
            AppPanel.Visibility = AppSlugs.Contains(leaf.Slug) && leaf.Slug != "updates"
                ? Visibility.Visible
                : Visibility.Collapsed;
            ProfilePanel.Visibility = ProfileSlugs.Contains(leaf.Slug)
                ? Visibility.Visible
                : Visibility.Collapsed;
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
                case "customize":
                case "metadata":
                case "open-subtitles":
                case "delete-subtitles":
                    _ = LoadContentAsync(leaf.Slug);
                    break;
                case "latency":
                case "external-player":
                case "subtitle-appearance":
                    _ = LoadPlayerAsync(leaf.Slug);
                    break;
                case "language":
                case "sports":
                case "sports-leagues":
                case "sports-teams":
                case "sports-alerts":
                case "proxy":
                case "dns":
                case "app-lock":
                case "app-diagnostics":
                    _ = LoadAppAsync(leaf.Slug);
                    break;
                case "profiles":
                case "profile-lock":
                case "parental":
                    _ = LoadProfilesAsync(leaf.Slug);
                    break;
                default:
                    if (LiveSlugs.Contains(leaf.Slug))
                    {
                        _ = LoadLiveAsync(leaf.Slug);
                    }
                    else if (!dynamic)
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
            if (group is not null &&
                FeatureVisibility.Group(group.Slug, _services.GeneralSettings))
            {
                RenderGroup(group);
                SettingsBackText.Text = T.Get("Nav.Settings") + " · " + T.Get("Settings.SettingCount", GroupCount(group));
                Breadcrumb.Text = string.Empty;
                StreamingTopButton.Visibility = Visibility.Visible;
            }
        }
        else if (_route?.StartsWith("leaf:", StringComparison.Ordinal) == true)
        {
            var leaf = SettingsCatalog.FindLeaf(_route[5..]);
            if (leaf is not null &&
                FeatureVisibility.Leaf(leaf.Slug, _services.GeneralSettings))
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
                else if (leaf.Slug is "customize" or "metadata" or "open-subtitles" or "delete-subtitles")
                {
                    _ = LoadContentAsync(leaf.Slug);
                }
                else if (leaf.Slug is "latency" or "external-player" or "subtitle-appearance")
                {
                    _ = LoadPlayerAsync(leaf.Slug);
                }
                else if (LiveSlugs.Contains(leaf.Slug))
                {
                    _ = LoadLiveAsync(leaf.Slug);
                }
                else if (AppSlugs.Contains(leaf.Slug) && leaf.Slug != "updates")
                {
                    _ = LoadAppAsync(leaf.Slug);
                }
                else if (ProfileSlugs.Contains(leaf.Slug))
                {
                    _ = LoadProfilesAsync(leaf.Slug);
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
        foreach (var section in VisibleSections(GroupSectionsFor(group)))
        {
            GroupSections.Children.Add(CreateSection(section));
        }
    }

    private void RenderLeaf(SettingsLeafInfo leaf)
    {
        LeafSections.Children.Clear();
        foreach (var section in VisibleSections(leaf.Sections))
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

    // Android StageSectionHead count colour: palette.dim at 70% over the page (#05080A).
    private static readonly Brush SectionCountBrush =
        new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x4E, 0x58, 0x55));

    private StackPanel CreateSection(SettingSectionInfo section)
    {
        var panel = new StackPanel();
        if (section.Title is not null)
        {
            // Android (.shd): label, then the count dimmer beside it (6 dp gap).
            var head = new StackPanel { Orientation = Orientation.Horizontal };
            head.Children.Add(new TextBlock
            {
                Text = section.Title.ToUpperInvariant(),
                Style = (Style)FindResource("SettingsSectionHead"),
                Margin = new Thickness(
                    StageMetrics.SectionHeadSideDp,
                    StageMetrics.SectionHeadTopDp,
                    0,
                    StageMetrics.SectionHeadBottomDp),
            });
            head.Children.Add(new TextBlock
            {
                Text = section.Rows.Count.ToString(CultureInfo.InvariantCulture),
                Style = (Style)FindResource("SettingsSectionHead"),
                Foreground = SectionCountBrush,
                Margin = new Thickness(
                    StageMetrics.SectionHeadGapDp,
                    StageMetrics.SectionHeadTopDp,
                    StageMetrics.SectionHeadSideDp,
                    StageMetrics.SectionHeadBottomDp),
            });
            panel.Children.Add(head);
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

    private UIElement CreateRow(SettingRowInfo row)
    {
        Action? activate = null;
        if (row.Inline && row.Kind is SettingValueKind.Choice or SettingValueKind.Opens or SettingValueKind.Action)
        {
            activate = () => OpenInlineEditor(row);
        }
        else if (row.Target is not null)
        {
            var target = row.Target;
            activate = () => OpenRoute(target);
        }

        // Interactive rows are real Buttons (native Tab/Enter/Space); display-only rows stay
        // Borders so disabled/non-inline rows never enter the tab order.
        FrameworkElement element;
        Button? button = null;
        if (activate is not null)
        {
            var activateAction = activate;
            button = new Button
            {
                Style = (Style)FindResource("SettingsRowButton"),
                Cursor = System.Windows.Input.Cursors.Hand,
            };
            button.Click += (_, _) => activateAction();
            element = button;
        }
        else
        {
            var border = new Border { Style = (Style)FindResource("SettingsRow") };
            if (!row.Inline)
            {
                border.Opacity = 0.62;
            }
            element = border;
        }
        System.Windows.Automation.AutomationProperties.SetName(element, row.Title);
        element.MouseRightButtonUp += (_, _) => TogglePin(row);
        element.ToolTip = T.Get("Settings.PinHint");
        System.Windows.Controls.ToolTipService.SetIsEnabled(element, false);
        if (_route == "group:sources" && row.Key == "epg_time_offset")
        {
            var tint = new SolidColorBrush(System.Windows.Media.Color.FromArgb(11, 255, 255, 255));
            if (element is Border tintBorder) { tintBorder.Background = tint; }
            else if (element is Button tintButton) { tintButton.Background = tint; }
        }

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 0) };
        // Android StageSettingRow: 34dp icon plate + 12dp gap before the title column.
        // Settings type is 1:1 with Android sp, so the dp numbers are used directly as DIP.
        grid.ColumnDefinitions.Add(new ColumnDefinition
        {
            Width = new GridLength(StageMetrics.SettingIconPlateDp + StageMetrics.SettingRowGapDp),
        });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var plate = new Border
        {
            Width = StageMetrics.SettingIconPlateDp,
            Height = StageMetrics.SettingIconPlateDp,
            CornerRadius = new CornerRadius(StageMetrics.SettingIconPlateRadiusDp),
            // palette.controlFill: ink (white) at 6%.
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new Path
            {
                Data = row.Icon,
                Width = StageMetrics.SettingIconGlyphDp,
                Height = StageMetrics.SettingIconGlyphDp,
                Stretch = Stretch.Uniform,
                Stroke = (Brush)FindResource("MutedTextBrush"),
                StrokeThickness = 1.8,
                Fill = Brushes.Transparent,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        grid.Children.Add(plate);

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

        if (button is not null)
        {
            button.Content = grid;
        }
        else
        {
            ((Border)element).Child = grid;
        }
        return element;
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
                System.Windows.Automation.AutomationProperties.SetName(toggle, row.Title);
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
                    panel.Children.Add(new TextBlock { Text = "−", FontSize = 15, Foreground = (Brush)FindResource("MutedTextBrush"), Margin = new Thickness(0, 0, StageMetrics.StepperGapDp, 0) });
                }
                panel.Children.Add(new TextBlock { Text = row.Value, Style = (Style)FindResource("SettingsStepperValue") });
                if (row.Inline)
                {
                    panel.Children.Add(CreateStepButton(row, "+"));
                }
                else
                {
                    panel.Children.Add(new TextBlock { Text = "+", FontSize = 15, Foreground = (Brush)FindResource("MutedTextBrush"), Margin = new Thickness(StageMetrics.StepperGapDp, 0, 0, 0) });
                }
                return panel;
            }
            case SettingValueKind.Segmented:
            {
                // Android StageSegmented: ink track (controlFill) holding 28dp chips; the chosen
                // chip is ink 14% with text-colour type, the rest muted.
                var panel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                var selected = -1;
                for (var i = 0; i < row.Choices.Count; i++)
                {
                    if (string.Equals(row.Choices[i], row.Value, StringComparison.Ordinal))
                    {
                        selected = i;
                        break;
                    }
                }
                var chipGap = StageMetrics.SegmentedGapDp;
                for (var i = 0; i < row.Choices.Count; i++)
                {
                    var active = i == selected;
                    var horizontalPad = 10d;
                    var chip = new Button
                    {
                        Style = (Style)FindResource("SettingsChipButton"),
                        Height = StageMetrics.SegmentedChipHeightDp,
                        Padding = new Thickness(horizontalPad, 0, horizontalPad, 0),
                        Margin = i == 0 ? new Thickness(0) : new Thickness(chipGap, 0, 0, 0),
                        BorderThickness = new Thickness(0),
                        Background = active
                            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))
                            : Brushes.Transparent,
                    };
                    if (row.Inline && GeneralChoiceKeys.Contains(row.Key))
                    {
                        chip.Cursor = System.Windows.Input.Cursors.Hand;
                        chip.Tag = (row, row.Choices[i]);
                        chip.Click += OnGeneralSegmentSelected;
                    }
                    else
                    {
                        // Display-only chips are not tab stops.
                        chip.IsTabStop = false;
                    }
                    System.Windows.Automation.AutomationProperties.SetName(chip, row.Choices[i]);
                    chip.Content = new TextBlock
                    {
                        Text = row.Choices[i],
                        FontSize = 12,
                        FontWeight = FontWeights.Bold,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = active ? (Brush)FindResource("TextBrush") : (Brush)FindResource("MutedTextBrush"),
                    };
                    panel.Children.Add(chip);
                }
                return new Border
                {
                    Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x0F, 0xFF, 0xFF, 0xFF)),
                    CornerRadius = new CornerRadius(StageMetrics.SegmentedTrackRadiusDp),
                    Padding = new Thickness(StageMetrics.SegmentedPaddingDp),
                    VerticalAlignment = VerticalAlignment.Center,
                    Child = panel,
                };
            }
            case SettingValueKind.Text:
            {
                var box = new TextBox
                {
                    Width = 220,
                    Text = row.Value,
                    Tag = row,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                void Save() => _ = SaveTextSettingAsync(row, box.Text);
                box.LostFocus += (_, _) => Save();
                box.KeyDown += (_, keyEvent) =>
                {
                    if (keyEvent.Key == System.Windows.Input.Key.Enter)
                    {
                        Save();
                        keyEvent.Handled = true;
                    }
                };
                return box;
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
                // Android parity on the Appearance group only: colour dots precede the value,
                // the label text and the row action below stay exactly as they were.
                if (_route == "group:appearance" && row.Key == "accent")
                {
                    panel.Children.Add(CreateAccentSwatches());
                }
                else if (_route == "group:appearance" && row.Key == "focus_highlight")
                {
                    panel.Children.Add(new System.Windows.Shapes.Ellipse
                    {
                        Width = 7,
                        Height = 7,
                        Margin = new Thickness(0, 0, 5, 0),
                        VerticalAlignment = VerticalAlignment.Center,
                        Fill = new SolidColorBrush(HighlightDotColor()),
                        IsHitTestVisible = false,
                    });
                }
                panel.Children.Add(new TextBlock { Text = row.Value, Style = (Style)FindResource("SettingsRowValue") });
                if (row.Kind is SettingValueKind.Choice or SettingValueKind.Opens)
                {
                    panel.Children.Add(new Path
                    {
                        Data = row.Kind == SettingValueKind.Choice ||
                               (_route == "group:sources" && row.Key is not "playlists" and not "epg_sources")
                            ? OwnTVIcons.ChevronDown
                            : OwnTVIcons.ChevronRight,
                        Width = StageMetrics.RowValueChevronDp,
                        Height = StageMetrics.RowValueChevronDp,
                        Margin = new Thickness(StageMetrics.RowValueGapDp, 0, 0, 0),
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

    // Android AccentSwatches (SettingsGroupRows.kt): the five preset colours as 14dp dots
    // spaced 4dp, the colour in force ringed in white (ring path diameter 18dp = radius 9dp,
    // 2dp stroke). Windows renders a fixed 20dp cell per swatch so the ring never shifts the
    // layout. Colours come from UiThemeService's real preset dictionary, keyed by the same
    // canonical names the choice sheet saves ("orange" is its legacy alias for "amber").
    // Non-interactive: the row itself keeps its click/keyboard activation and opens the sheet.
    private StackPanel CreateAccentSwatches()
    {
        var canonicals = GeneralChoiceCanonicals.GetValueOrDefault("accent")
            ?? ["teal", "blue", "violet", "green", "amber"];
        var current = _general.Get("accent");
        if (string.Equals(current, "orange", StringComparison.OrdinalIgnoreCase))
        {
            current = "amber";
        }

        var selected = Array.IndexOf(canonicals, current);
        if (selected < 0)
        {
            selected = 0;
        }

        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
            IsHitTestVisible = false,
        };
        for (var i = 0; i < canonicals.Length; i++)
        {
            if (!UiThemeService.TryGetAccentColor(canonicals[i], out var color))
            {
                continue;
            }

            var cell = new Grid
            {
                Width = 20,
                Height = 20,
                Margin = i == 0 ? new Thickness(0) : new Thickness(4, 0, 0, 0),
            };
            cell.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 14,
                Height = 14,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(color),
            });
            if (i == selected)
            {
                cell.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Width = 18,
                    Height = 18,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Fill = Brushes.Transparent,
                    Stroke = Brushes.White,
                    StrokeThickness = 2,
                });
            }

            panel.Children.Add(cell);
        }

        return panel;
    }

    // Android focus_highlight dot: the ring colour in force. Mirrors the fallback chain in
    // UiThemeService.ApplyFocus (highlight_color, else the accent colour); teal is the
    // dictionary default and always present.
    private System.Windows.Media.Color HighlightDotColor()
    {
        if (UiThemeService.TryGetAccentColor(_general.Get("highlight_color"), out var color))
        {
            return color;
        }

        if (UiThemeService.TryGetAccentColor(_general.Get("accent"), out color))
        {
            return color;
        }

        _ = UiThemeService.TryGetAccentColor("teal", out color);
        return color;
    }

    private Button CreateStepButton(SettingRowInfo row, string symbol)
    {
        var gap = StageMetrics.StepperGapDp;
        var button = new Button
        {
            Style = (Style)FindResource("SettingsStepKey"),
            Content = symbol,
            Tag = row,
            Margin = symbol == "+" ? new Thickness(gap, 0, 0, 0) : new Thickness(0, 0, gap, 0),
        };
        System.Windows.Automation.AutomationProperties.SetName(button,
            T.Get(symbol == "+" ? "Settings.StepperIncrease" : "Settings.StepperDecrease"));
        button.Click += OnSettingStep;
        return button;
    }

    private async void OpenInlineEditor(SettingRowInfo row)
    {
        if (row.Key == "tmdb_resync")
        {
            await ForceTmdbResyncAsync();
            return;
        }
        if (row.Key == "language" || (row.Inline && GeneralChoiceKeys.Contains(row.Key)))
        {
            OpenChoiceSheet(row);
            return;
        }
        if (row.Key != "glass_picture")
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = row.Title,
            Filter = L("Imagens|*.png;*.jpg;*.jpeg;*.webp|Todos os ficheiros|*.*",
                "Images|*.png;*.jpg;*.jpeg;*.webp|All files|*.*"),
        };
        if (dialog.ShowDialog() != true)
        {
            return;
        }

        try
        {
            await _services.SaveGeneralSettingAsync("glass_picture", dialog.FileName);
            _general = _services.GeneralSettings;
            row.Value = System.IO.Path.GetFileName(dialog.FileName);
            SetStatus(T.Get("Settings.Status.Saved"));
            RenderCurrentPage();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    /// <summary>Persists a free-text inline setting (currently the TMDB key) without re-rendering.</summary>
    private async Task SaveTextSettingAsync(SettingRowInfo row, string value)
    {
        if (row.Key != "tmdbKey")
        {
            return;
        }

        var trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (string.Equals(row.Value, trimmed ?? string.Empty, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _services.VodLibraryStore.SetSettingAsync("tmdbKey", trimmed);
            row.Value = trimmed ?? string.Empty;
            _services.QueueTrendingRefresh();
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    /// <summary>Forces a TMDB Trending rebuild from Settings → TMDB API and reports the outcome.</summary>
    private async Task ForceTmdbResyncAsync()
    {
        SetStatus(T.Get("Settings.Status.TmdbSyncing"));
        try
        {
            var changed = await _services.ForceTrendingRefreshAsync();
            SetStatus(changed > 0
                ? T.Get("Settings.Status.TmdbSynced")
                : T.Get("Settings.Status.TmdbSyncFailed"));
        }
        catch (Exception ex)
        {
            AppLogger.Log("TMDB resync failed", ex);
            SetStatus(ex.Message);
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
            else if (GeneralSwitchKeys.Contains(row.Key))
            {
                await _services.SaveGeneralSettingAsync(row.Key, enabled);
                _general = _services.GeneralSettings;
            }

            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadInfoAsync();
            if (row.Key.StartsWith("feature.", StringComparison.Ordinal))
            {
                RefreshGroupCards();
            }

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

    private async void OnSettingStep(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SettingRowInfo row })
        {
            return;
        }

        var forward = (sender as Button)?.Content?.ToString() == "+";
        var general = GeneralStepRanges.TryGetValue(row.Key, out var range);
        var current = general ? _general.GetInt(row.Key) : _ui.ScalePercent;
        range ??= new StepRange(80, 150, 10);
        var delta = forward ? range.Step : -range.Step;
        var next = Math.Clamp(current + delta, range.Min, range.Max);
        if (next == current)
        {
            return;
        }

        try
        {
            if (general)
            {
                await _services.SaveGeneralSettingAsync(row.Key, next);
                _general = _services.GeneralSettings;
                if (row.Key == "popup_size")
                {
                    ApplyPopupScale();
                }
            }
            else
            {
                var ui = _ui with { ScalePercent = next };
                await _services.SaveUiPreferencesAsync(ui);
                _ui = ui;
            }
            row.Value = general ? FormatStep(row.Key, next) : next.ToString(CultureInfo.InvariantCulture) + "%";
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
    public void OpenSports() => OpenRoute("leaf:sports");

    public void OpenStalkerPortal() => OpenRoute("leaf:stalker");

    /// <summary>Opens the local profile manager from the shell avatar.</summary>
    public void OpenProfiles() => OpenRoute("leaf:profiles");

    /// <summary>Opens the TMDB API key page, also used by the Home trending empty state.</summary>
    public void OpenTmdbApi() => OpenRoute("leaf:tmdb-api");

    private void OnBack(object sender, RoutedEventArgs e)
    {
        if (AddSourcePanel.Visibility == Visibility.Visible)
        {
            OnAddSourceBack(sender, e);
            return;
        }

        ShowRoot();
    }

    private void OnAddSourceBack(object sender, RoutedEventArgs e)
    {
        AddSourcePanel.Visibility = Visibility.Collapsed;
        SheetOverlay.Visibility = Visibility.Collapsed;
        OpenRoute("leaf:playlists");
        SettingsBackText.Text = T.Get("Nav.Settings") + " · " + T.Get("Settings.Playlists.MenuEyebrow");
        PageTitle.Text = T.Get("Settings.Playlists.MenuEyebrow");
    }

    private void OnBackToMore(object sender, RoutedEventArgs e) => BackToMoreRequested?.Invoke(this, EventArgs.Empty);

    /// <summary>Keep the top-right avatar identical to the left-rail profile avatar.</summary>
    public void SetProfileInitial(string? initial)
    {
        ProfileTopButton.ApplyTemplate();
        var template = ProfileTopButton.Template;
        if (template?.FindName("ProfileTopInitial", ProfileTopButton) is not TextBlock text ||
            template.FindName("ProfileTopFallback", ProfileTopButton) is not Path fallback)
        {
            return;
        }

        if (string.IsNullOrEmpty(initial))
        {
            text.Text = string.Empty;
            text.Visibility = Visibility.Collapsed;
            fallback.Visibility = Visibility.Visible;
        }
        else
        {
            text.Text = initial;
            text.Visibility = Visibility.Visible;
            fallback.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTopSearch(object sender, RoutedEventArgs e) => SearchBox.Focus();

    private void OnTopProfile(object sender, RoutedEventArgs e) => OpenProfiles();

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplySearch();

    private void ApplySearch()
    {
        var words = SearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var searching = words.Length > 0;
        SearchPlaceholder.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        GroupCards.Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
        SearchResultsPanel.Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
        SearchCount.Text = searching ? string.Empty : string.Empty;
        SearchResultsPanel.Children.Clear();
        if (!searching)
        {
            return;
        }

        var hits = new List<(string Title, string Path, string Value, string Route)>();
        foreach (var group in SettingsCatalog.Groups.Where(group => group.Slug != "quick" &&
                     FeatureVisibility.Group(group.Slug, _services.GeneralSettings)))
        {
            foreach (var section in group.Sections)
            {
                foreach (var row in VisibleRows(section.Rows).Where(row => words.All(word => row.Title.Contains(word, StringComparison.OrdinalIgnoreCase))))
                {
                    hits.Add((row.Title, group.Title, row.Value, row.Target ?? group.Route));
                }
            }
        }
        // The Stalker form is opened from the main import menu; keep it out of settings search.
        foreach (var leaf in SettingsCatalog.Leaves.Where(leaf => leaf.Slug != "stalker" &&
                     FeatureVisibility.Leaf(leaf.Slug, _services.GeneralSettings)))
        {
            foreach (var row in VisibleRows(leaf.Sections.SelectMany(section => section.Rows))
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
            var border = new Button
            {
                Style = (Style)FindResource("SettingsRowButton"),
                Cursor = System.Windows.Input.Cursors.Hand,
                Content = panel,
            };
            border.Click += (_, _) => OpenRoute(hit.Route);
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
        ShowSheet();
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
                var culture = AppLanguages.Languages.FirstOrDefault(language =>
                    string.Equals(language.Endonym, value, StringComparison.OrdinalIgnoreCase))?.Culture
                    ?? AppLanguages.Normalize(value);
                try
                {
                    await _services.SaveLanguageAsync(culture);
                    SettingsCatalog.Reload();
                    await RefreshDynamicRowsAsync();
                    SetValue("language", value);
                    SetStatus(T.Get("Settings.Status.Saved"));
                }
                catch (Exception ex)
                {
                    AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
                    SetStatus(ex.Message);
                }
            }
            else if (GeneralChoiceKeys.Contains(row.Key))
            {
                await SaveGeneralChoiceAsync(row, value);
            }
        }
        HideSheet();
        RenderCurrentPage();
        ApplySearch();
    }

    private async void OnGeneralSegmentSelected(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ValueTuple<SettingRowInfo, string> tag })
        {
            return;
        }
        await SaveGeneralChoiceAsync(tag.Item1, tag.Item2);

        // The sheet flow re-renders the page after saving; the segmented flow did not, so
        // the active chip stayed stale until the page was rebuilt. Update the sibling
        // chips in place (focus and storage untouched); only when the save landed.
        if (!string.Equals(_general.Get(tag.Item1.Key), GeneralChoiceValue(tag.Item1, tag.Item2),
                StringComparison.OrdinalIgnoreCase)
            || sender is not Button { Parent: Panel panel })
        {
            return;
        }

        foreach (var sibling in panel.Children.OfType<Button>())
        {
            if (sibling.Tag is not ValueTuple<SettingRowInfo, string> siblingTag
                || !ReferenceEquals(siblingTag.Item1, tag.Item1))
            {
                continue;
            }

            var active = string.Equals(siblingTag.Item2, tag.Item2, StringComparison.Ordinal);
            sibling.Background = active
                ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF))
                : Brushes.Transparent;
            if (sibling.Content is TextBlock text)
            {
                text.Foreground = active
                    ? (Brush)FindResource("TextBrush")
                    : (Brush)FindResource("MutedTextBrush");
            }
        }
    }

    private async Task SaveGeneralChoiceAsync(SettingRowInfo row, string label)
    {
        var canonical = GeneralChoiceValue(row, label);
        try
        {
            await _services.SaveGeneralSettingAsync(row.Key, canonical);
            _general = _services.GeneralSettings;
            row.Value = GeneralChoiceLabel(row.Key, canonical);
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void ShowSheet()
    {
        SheetOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        SheetOverlay.Visibility = Visibility.Visible;
        if (!_general.GetBool("animations"))
        {
            SheetOverlay.Opacity = 1;
            return;
        }
        SheetOverlay.Opacity = 0;
        SheetOverlay.BeginAnimation(
            UIElement.OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(140)));
    }

    private void HideSheet()
    {
        SheetOverlay.BeginAnimation(UIElement.OpacityProperty, null);
        SheetOverlay.Visibility = Visibility.Collapsed;
    }

    private void OnDismissSheet(object sender, RoutedEventArgs e)
    {
        _testCts?.Cancel();
        _services.CancelMeasurement();
        HideSheet();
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

    private void SetStatus(string text)
    {
        FooterStatus.Text = text;
        PlaylistStatusText.Text = text;
        PlaylistSyncPanel.Visibility = string.IsNullOrWhiteSpace(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    private IProgress<PlaylistImportProgress> StartImport(out CancellationToken token)
    {
        _importCts?.Dispose();
        _importCts = new CancellationTokenSource();
        token = _importCts.Token;
        ImportCancelButton.Visibility = Visibility.Visible;
        return new Progress<PlaylistImportProgress>(value =>
        {
            if (_importCts is not null)
            {
                SetStatus(T.Get("Settings.Status.ImportProgress", value.LinesRead, value.EntriesParsed));
            }
        });
    }

    private void FinishImport()
    {
        ImportCancelButton.Visibility = Visibility.Collapsed;
        _importCts?.Dispose();
        _importCts = null;
    }

    private void OnCancelImport(object sender, RoutedEventArgs e)
    {
        _importCts?.Cancel();
        SetStatus(T.Get("Settings.Status.Cancelling"));
    }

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
            var groupTitle = SettingsCatalog.FindLeaf("playlists")?.GroupTitle ??
                             SettingsCatalog.FindGroup("sources")?.Title;
            SettingsBackButton.Visibility = Visibility.Visible;
            SettingsBackText.Text = T.Get("Nav.Settings") + " · " +
                (string.IsNullOrWhiteSpace(groupTitle) ? string.Empty : groupTitle) + " · " +
                T.Get("Settings.Playlists.SourceCount", sources.Count);
            Breadcrumb.Text = string.Empty;
            PageHint.Visibility = Visibility.Collapsed;
            PlaylistSyncPanel.Visibility = _syncingSources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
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

            var protocol = new Border
            {
                Width = 44,
                Height = 18,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 1, 4, 1),
                Background = PlaylistProtocolBrush(source.Url),
                BorderThickness = new Thickness(0),
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            };
            protocol.Child = new TextBlock
            {
                Text = PlaylistProtocolLabel(source.Url),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                FontSize = 10,
                FontWeight = FontWeights.Bold,
                Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x1A, 0x1A, 0x1A)),
                TextTrimming = TextTrimming.None,
            };
            grid.Children.Add(protocol);

            var text = new StackPanel
            {
                Margin = new Thickness(10, 0, 12, 0),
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
                Text = T.Get("Settings.Playlists.Synced", FormatSynced(source.UpdatedAtUtc.ToLocalTime().LocalDateTime)),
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
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = row.IsSyncing || row.IsDeleting
                    ? (Brush)FindResource("AccentBrush")
                    : (Brush)FindResource("TextBrush"),
                VerticalAlignment = VerticalAlignment.Center,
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
        "stalker" => T.Get("Settings.Playlists.Type.Stalker") + " (MAC)",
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
            parts.Add(T.Get("Settings.Playlists.Counts.Channels", FormatCount(counts.Channels)));
        }

        if (counts.Movies > 0)
        {
            parts.Add(T.Get("Settings.Playlists.Counts.Movies", FormatCount(counts.Movies)));
        }

        if (counts.Series > 0)
        {
            parts.Add(T.Get("Settings.Playlists.Counts.Series", FormatCount(counts.Series)));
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

    private static string FormatCount(long value)
    {
        if (value >= 1_000_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#}M", value / 1_000_000m);
        }

        if (value >= 1_000)
        {
            return string.Format(CultureInfo.InvariantCulture, "{0:0.#}K", value / 1_000m);
        }

        return value.ToString(CultureInfo.InvariantCulture);
    }

    private static string FormatSynced(DateTime localTime)
    {
        var culture = CultureInfo.CurrentCulture;
        var time = localTime.ToString("h:mm tt", CultureInfo.InvariantCulture);
        var date = localTime.Date;
        var today = DateTime.Today;
        if (date == today)
        {
            return "today " + time;
        }

        if (date == today.AddDays(-1))
        {
            return "yesterday " + time;
        }

        return localTime.ToString("MMM d, h:mm tt", culture);
    }

    private static string PlaylistProtocolLabel(string? url)
    {
        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            ? "HTTPS"
            : "HTTP";
    }

    private static Brush PlaylistProtocolBrush(string? url)
    {
        return PlaylistProtocolLabel(url) == "HTTPS"
            ? new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x81, 0xC7, 0x84))
            : new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xFF, 0xD5, 0x4F));
    }

    private static string PlaylistRefreshLabel(PlaylistRefresh refresh) => refresh.Mode switch
    {
        PlaylistRefreshMode.Startup => T.Get("Settings.Playlists.Refresh.Startup"),
        PlaylistRefreshMode.Hours6 => T.Get("Settings.Playlists.Refresh.Hours6"),
        PlaylistRefreshMode.Hours12 => T.Get("Settings.Playlists.Refresh.Hours12"),
        PlaylistRefreshMode.Manual => T.Get("Settings.Playlists.Refresh.DaysValue", refresh.ManualDays),
        _ => T.Get("Settings.Playlists.Refresh.Off"),
    };

    private void OnAddPlaylist(object sender, RoutedEventArgs e) => OnAddSourceTypeHere(sender, e);

    private void OnAddSourceTypeHere(object sender, RoutedEventArgs e)
    {
        var kind = "stalker";
        var nameBox = new TextBox();
        var serverBox = new TextBox();
        var usernameBox = new TextBox();
        var passwordBox = new PasswordBox();
        var m3uBox = new TextBox();
        var portalBox = new TextBox();
        var macBox = new TextBox();
        var serialNumberBox = new TextBox();
        var deviceIdBox = new TextBox();
        var deviceId2Box = new TextBox();
        var signatureBox = new TextBox();
        var userAgentBox = new TextBox();
        var refererBox = new TextBox();
        var epgUrlBox = new TextBox();
        var catchupPreferHlsCheck = new CheckBox
        {
            Content = T.Get("Settings.Live.CatchupSources.PreferHls"),
            IsChecked = false,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var makeDefaultCheck = new CheckBox
        {
            Content = T.Get("Settings.Playlists.Default"),
            IsChecked = false,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var preferHlsCheck = new CheckBox
        {
            Content = T.Get("Settings.Playlists.Add.PreferHls"),
            IsChecked = false,
            Margin = new Thickness(0, 8, 0, 0),
        };
        TextBox? manualDaysBox = null;
        var deviceModelPresetBox = new ComboBox { Height = 30, Width = 110, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        deviceModelPresetBox.Style = (Style)FindResource("AddSourceValueCombo");
        deviceModelPresetBox.Items.Add(new ComboBoxItem { Content = "Default", Tag = string.Empty });
        deviceModelPresetBox.Items.Add(new ComboBoxItem { Content = "MAG250", Tag = "Mozilla/5.0 (QtEmbedded; U; Linux; C) AppleWebKit/533.3 (KHTML, like Gecko) MAG250 stbapp ver: 2 rev: 250 Safari/533.3" });
        deviceModelPresetBox.Items.Add(new ComboBoxItem { Content = "MAG254", Tag = "Mozilla/5.0 (QtEmbedded; U; Linux; C) AppleWebKit/533.3 (KHTML, like Gecko) MAG254 stbapp ver: 2 rev: 250 Safari/533.3" });
        deviceModelPresetBox.Items.Add(new ComboBoxItem { Content = "MAG270", Tag = "Mozilla/5.0 (QtEmbedded; U; Linux; C) AppleWebKit/533.3 (KHTML, like Gecko) MAG270 stbapp ver: 2 rev: 250 Safari/533.3" });
        deviceModelPresetBox.Items.Add(new ComboBoxItem { Content = "MAG420", Tag = "Mozilla/5.0 (QtEmbedded; U; Linux; C) AppleWebKit/601.1 (KHTML, like Gecko) MAG420 stbapp ver: 4 rev: 2721 Safari/601.1" });
        deviceModelPresetBox.SelectedIndex = 0;
        deviceModelPresetBox.SelectionChanged += (_, _) =>
        {
            if (deviceModelPresetBox.SelectedItem is ComboBoxItem { Tag: string preset })
            {
                userAgentBox.Text = preset;
            }
        };
        ComboBox? autoRefreshChoice = null;
        ComboBox? syncLiveChoice = null;
        ComboBox? syncMoviesChoice = null;
        ComboBox? syncSeriesChoice = null;

        void Select(string value)
        {
            kind = value;
            Render();
        }

        void DetachFromParent(FrameworkElement element)
        {
            if (element.Parent is Panel panel)
            {
                panel.Children.Remove(element);
            }
            else if (element.Parent is Decorator decorator && ReferenceEquals(decorator.Child, element))
            {
                decorator.Child = null;
            }
        }

        void AddAutoRefreshRow()
        {
            var row = new Grid { Margin = new Thickness(0, 12, 0, 0), MinHeight = 44 };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(AddSourceIconPlate(OwnTVIcons.Refresh));
            var label = new TextBlock
            {
                Text = "Auto refresh",
                Style = (Style)FindResource("SettingsRowTitle"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(11.891, 0, 0, 0),
            };
            Grid.SetColumn(label, 1);
            row.Children.Add(label);
            var value = new ComboBox { Width = 110, Height = 30, VerticalAlignment = VerticalAlignment.Center };
            value.Style = (Style)FindResource("AddSourceValueCombo");
            value.Items.Add("Off");
            value.Items.Add("Startup");
            value.Items.Add("Every 6 hours");
            value.Items.Add("Every 12 hours");
            value.Items.Add("Manual");
            value.SelectedItem = "Off";
            Grid.SetColumn(value, 2);
            row.Children.Add(value);
            autoRefreshChoice = value;

            var manualDays = new StackPanel { Visibility = Visibility.Collapsed };
            manualDays.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.Playlists.Refresh.DaysHint"),
                Style = (Style)FindResource("SettingsRowLine"),
            });
            manualDaysBox = new TextBox
            {
                Text = PlaylistRefresh.DefaultManualDays.ToString(CultureInfo.InvariantCulture),
                Width = 80,
                Margin = new Thickness(0, 2, 0, 0),
            };
            manualDays.Children.Add(manualDaysBox);
            value.SelectionChanged += (_, _) =>
            {
                manualDays.Visibility = value.SelectedItem?.ToString() == "Manual"
                    ? Visibility.Visible
                    : Visibility.Collapsed;
            };

            AddSourceChoices.Children.Add(row);
            AddSourceChoices.Children.Add(manualDays);
        }

        PlaylistRefresh ReadAutoRefresh()
        {
            var refresh = ReadPlaylistRefresh(autoRefreshChoice);
            if (refresh.Mode == PlaylistRefreshMode.Manual &&
                int.TryParse(manualDaysBox?.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var days) &&
                days >= PlaylistRefresh.MinManualDays && days <= PlaylistRefresh.MaxManualDays)
            {
                refresh = refresh with { ManualDays = days };
            }

            return refresh;
        }

        void Render()
        {
            // Add Source is a normal menu-settings page like Sources & guide; SheetOverlay stays disabled.
            PlaylistsPanel.Visibility = Visibility.Collapsed;
            AddSourcePanel.Visibility = Visibility.Visible;
            SheetOverlay.Visibility = Visibility.Collapsed;
            PageTitle.Text = T.Get("Settings.Playlists.Add");
            PageHint.Text = string.Empty;
            PageHint.Visibility = Visibility.Collapsed;
            SettingsBackButton.Visibility = Visibility.Visible;
            SettingsBackText.Text = T.Get("Settings.Playlists.MenuEyebrow");
            MoreBackButton.Visibility = Visibility.Collapsed;
            BackButton.Visibility = Visibility.Collapsed;
            Breadcrumb.Text = string.Empty;

            // AddSourceField nests the shared input controls; clearing only the top-level children is not enough.
            AddSourceChoices.Children.Clear();
            DetachFromParent(nameBox);
            DetachFromParent(serverBox);
            DetachFromParent(usernameBox);
            DetachFromParent(passwordBox);
            DetachFromParent(m3uBox);
            DetachFromParent(portalBox);
            DetachFromParent(macBox);
            DetachFromParent(serialNumberBox);
            DetachFromParent(deviceIdBox);
            DetachFromParent(deviceId2Box);
            DetachFromParent(signatureBox);
            DetachFromParent(deviceModelPresetBox);
            DetachFromParent(userAgentBox);
            DetachFromParent(refererBox);
            DetachFromParent(epgUrlBox);

            var kinds = new StackPanel { Orientation = Orientation.Horizontal };
            kinds.Children.Add(AddSourceKindButton(
                "Settings.Playlists.Type.Xtream", "xtream", kind, Select));
            kinds.Children.Add(AddSourceKindButton(
                "Settings.Playlists.Type.M3u", "m3u", kind, Select));
            kinds.Children.Add(AddSourceKindButton(
                "Settings.Playlists.Type.Stalker", "stalker", kind, Select));
            AddSourceChoices.Children.Add(kinds);

            AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Name", OwnTVIcons.Edit, nameBox));

            if (kind == "xtream")
            {
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Server", OwnTVIcons.Folder, serverBox));
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Username", OwnTVIcons.Person, usernameBox));
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Password", OwnTVIcons.Lock, passwordBox));
                AddSourceChoices.Children.Add(preferHlsCheck);

                AddSourceChoices.Children.Add(AddSourceSectionHeader("OPTIONAL"));
                AddSourceChoices.Children.Add(AddSourceField("User-Agent (optional)", OwnTVIcons.Edit, userAgentBox));
                AddSourceChoices.Children.Add(AddSourceField("Referer (optional)", OwnTVIcons.Edit, refererBox));
                AddAutoRefreshRow();
                AddSourceChoices.Children.Add(catchupPreferHlsCheck);
                AddSourceChoices.Children.Add(AddSourceSectionHeader("WHAT TO SYNC"));
                AddSourceChoices.Children.Add(new TextBlock
                {
                    Text = "Now imports first. Later syncs in background. Off is never fetched or shown.",
                    Style = (Style)FindResource("SettingsRowLine"),
                    TextWrapping = TextWrapping.Wrap,
                });
                AddSourceChoices.Children.Add(AddSourceSyncRow("Live TV", "Channels and categories", "Now", OwnTVIcons.LiveTv, out var liveChoice));
                AddSourceChoices.Children.Add(AddSourceSyncRow("Movies", "VOD movie catalog", "Now", OwnTVIcons.Movies, out var moviesChoice));
                AddSourceChoices.Children.Add(AddSourceSyncRow("Series", "TV series catalog", "Now", OwnTVIcons.Series, out var seriesChoice));
                syncLiveChoice = liveChoice;
                syncMoviesChoice = moviesChoice;
                syncSeriesChoice = seriesChoice;
            }
            else if (kind == "m3u")
            {
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Url", OwnTVIcons.Folder, m3uBox));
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
                AddSourceChoices.Children.Add(pick);

                AddSourceChoices.Children.Add(AddSourceSectionHeader("OPTIONAL"));
                AddSourceChoices.Children.Add(AddSourceField("User-Agent (optional)", OwnTVIcons.Edit, userAgentBox));
                AddSourceChoices.Children.Add(AddSourceField("Referer (optional)", OwnTVIcons.Edit, refererBox));
                AddSourceChoices.Children.Add(AddSourceField("EPG URL (optional)", OwnTVIcons.Guide, epgUrlBox));
                AddAutoRefreshRow();
                AddSourceChoices.Children.Add(catchupPreferHlsCheck);
                AddSourceChoices.Children.Add(makeDefaultCheck);
            }
            else if (kind == "stalker")
            {
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Portal", OwnTVIcons.Folder, portalBox));
                AddSourceChoices.Children.Add(AddSourceField("MAC address", OwnTVIcons.Edit, macBox));
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Username", OwnTVIcons.Person, usernameBox));
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Password", OwnTVIcons.Lock, passwordBox));

                AddSourceChoices.Children.Add(AddSourceSectionHeader("ADVANCED DEVICE IDENTIFICATION"));
                AddSourceChoices.Children.Add(AddSourceField("Serial Number (optional)", OwnTVIcons.Edit, serialNumberBox));
                AddSourceChoices.Children.Add(AddSourceField("Device ID (optional)", OwnTVIcons.Edit, deviceIdBox));
                AddSourceChoices.Children.Add(AddSourceField("Device ID2 (optional)", OwnTVIcons.Edit, deviceId2Box));
                AddSourceChoices.Children.Add(AddSourceField("Signature (optional)", OwnTVIcons.Edit, signatureBox));
                AddSourceChoices.Children.Add(AddSourceField("Device model preset (User-Agent)", OwnTVIcons.Smartphone, deviceModelPresetBox));

                AddSourceChoices.Children.Add(AddSourceSectionHeader("OPTIONAL"));
                AddSourceChoices.Children.Add(AddSourceField("User-Agent (optional)", OwnTVIcons.Edit, userAgentBox));
                AddSourceChoices.Children.Add(AddSourceField("Referer (optional)", OwnTVIcons.Edit, refererBox));

                AddAutoRefreshRow();

                AddSourceChoices.Children.Add(AddSourceSectionHeader("WHAT TO SYNC"));
                AddSourceChoices.Children.Add(new TextBlock
                {
                    Text = "Now imports first. Later syncs in background. Off is never fetched or shown.",
                    Style = (Style)FindResource("SettingsRowLine"),
                    TextWrapping = TextWrapping.Wrap,
                });
                AddSourceChoices.Children.Add(AddSourceSyncRow("Live TV", "Channels and categories", "Now", OwnTVIcons.LiveTv, out var liveChoice));
                AddSourceChoices.Children.Add(AddSourceSyncRow("Movies", "VOD movie catalog", "Later", OwnTVIcons.Movies, out var moviesChoice));
                AddSourceChoices.Children.Add(AddSourceSyncRow("Series", "TV series catalog", "Later", OwnTVIcons.Series, out var seriesChoice));
                syncLiveChoice = liveChoice;
                syncMoviesChoice = moviesChoice;
                syncSeriesChoice = seriesChoice;
            }
            else
            {
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Portal", OwnTVIcons.Folder, portalBox));
                AddSourceChoices.Children.Add(AddSourceField("Settings.Playlists.Add.Mac", OwnTVIcons.Edit, macBox));
            }

            var start = new Button
            {
                Style = (Style)FindResource("BrandButton"),
                Background = (Brush)FindResource("AddSourceStartImportBrush"),
                Foreground = (Brush)FindResource("OnAccentBrush"),
                BorderThickness = new Thickness(0),
                Margin = new Thickness(0, 12, 0, 0),
                Height = 36,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Padding = new Thickness(14, 6, 14, 6),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new Path
                        {
                            Data = OwnTVIcons.ArrowDown,
                            Width = 14,
                            Height = 14,
                            Stretch = Stretch.Uniform,
                            Stroke = (Brush)FindResource("OnAccentBrush"),
                            StrokeThickness = 1.8,
                            Fill = Brushes.Transparent,
                            Margin = new Thickness(0, 0, 8, 0),
                            VerticalAlignment = VerticalAlignment.Center,
                        },
                        new TextBlock { Text = "Start Import", VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("OnAccentBrush"), FontWeight = FontWeights.SemiBold },
                    },
                },
            };
            start.Click += (_, _) =>
            {
                var liveScope = ReadSyncScope(syncLiveChoice, SyncScopeChoice.Now);
                var moviesScope = ReadSyncScope(syncMoviesChoice, SyncScopeChoice.Later);
                var seriesScope = ReadSyncScope(syncSeriesChoice, SyncScopeChoice.Later);
                if ((kind is "stalker" or "xtream") &&
                    liveScope == SyncScopeChoice.Off &&
                    moviesScope == SyncScopeChoice.Off &&
                    seriesScope == SyncScopeChoice.Off)
                {
                    SetStatus(T.Get("Settings.Playlists.Add.SelectAtLeastOneSection"));
                    return;
                }

                _ = AddPlaylistAsync(
                    kind,
                    nameBox.Text,
                    kind switch
                    {
                        "xtream" => serverBox.Text,
                        "m3u" => m3uBox.Text,
                        _ => portalBox.Text,
                    },
                    kind == "stalker" ? macBox.Text : string.Empty,
                    usernameBox.Text,
                    passwordBox.Password,
                    preferHls: kind == "xtream" && preferHlsCheck.IsChecked == true,
                    serialNumber: kind == "stalker" ? serialNumberBox.Text : string.Empty,
                    deviceId: kind == "stalker" ? deviceIdBox.Text : string.Empty,
                    deviceId2: kind == "stalker" ? deviceId2Box.Text : string.Empty,
                    signature: kind == "stalker" ? signatureBox.Text : string.Empty,
                    userAgent: kind is "stalker" or "m3u" or "xtream" ? userAgentBox.Text : string.Empty,
                    referer: kind is "stalker" or "m3u" or "xtream" ? refererBox.Text : string.Empty,
                    catchupPreferHls: (kind is "m3u" or "xtream") && catchupPreferHlsCheck.IsChecked == true,
                    epgUrl: kind == "m3u" ? epgUrlBox.Text : string.Empty,
                    makeDefault: kind == "m3u" && makeDefaultCheck.IsChecked == true,
                    autoRefresh: kind is "stalker" or "m3u" or "xtream" ? ReadAutoRefresh() : PlaylistRefresh.Off,
                    live: kind is "stalker" or "xtream" ? liveScope : SyncScopeChoice.Now,
                    movies: kind is "stalker" or "xtream" ? moviesScope : SyncScopeChoice.Now,
                    series: kind is "stalker" or "xtream" ? seriesScope : SyncScopeChoice.Now);
            };
            AddSourceChoices.Children.Add(start);
        }

        Render();
        SheetOverlay.Visibility = Visibility.Collapsed;
    }

    private static SyncScopeChoice ReadSyncScope(ComboBox? combo, SyncScopeChoice fallback) =>
        combo?.SelectedItem?.ToString() switch
        {
            "Now" => SyncScopeChoice.Now,
            "Later" => SyncScopeChoice.Later,
            "Off" => SyncScopeChoice.Off,
            _ => fallback,
        };

    private static PlaylistRefresh ReadPlaylistRefresh(ComboBox? combo) =>
        combo?.SelectedItem?.ToString() switch
        {
            "Startup" => new PlaylistRefresh(PlaylistRefreshMode.Startup),
            "Every 6 hours" => new PlaylistRefresh(PlaylistRefreshMode.Hours6),
            "Every 12 hours" => new PlaylistRefresh(PlaylistRefreshMode.Hours12),
            "Manual" => new PlaylistRefresh(PlaylistRefreshMode.Manual),
            _ => PlaylistRefresh.Off,
        };

    private TextBlock AddSourceSectionHeader(string text) => new()
    {
        Text = text,
        FontSize = 11.5,
        FontWeight = FontWeights.Bold,
        Foreground = (Brush)FindResource("MutedTextBrush"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 14, 0, 6),
    };

    private FrameworkElement AddSourceSyncRow(string title, string subtitle, string value, Geometry icon, out ComboBox combo)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 0), MinHeight = 44 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(AddSourceIconPlate(icon));

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(11.891, 0, 0, 0) };
        text.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("SettingsRowTitle") });
        text.Children.Add(new TextBlock { Text = subtitle, Style = (Style)FindResource("SettingsRowLine") });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        combo = new ComboBox
        {
            Width = 110,
            Height = 30,
            VerticalAlignment = VerticalAlignment.Center,
            Style = (Style)FindResource("AddSourceValueCombo"),
        };
        combo.Items.Add("Now");
        combo.Items.Add("Later");
        combo.Items.Add("Off");
        combo.SelectedItem = value;
        Grid.SetColumn(combo, 2);
        grid.Children.Add(combo);
        return grid;
    }

    private Border AddSourceIconPlate(Geometry icon)
    {
        var plate = new Border
        {
            Width = 40,
            Height = 40,
            CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0x15, 0x17, 0x1B)),
            BorderThickness = new Thickness(0),
            Margin = new Thickness(-6, 0, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        plate.Child = new Path
        {
            Data = icon,
            Width = 20.528,
            Height = 20.528,
            Stretch = Stretch.Uniform,
            Stroke = (Brush)FindResource("MutedTextBrush"),
            StrokeThickness = 1.8,
            Fill = Brushes.Transparent,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        return plate;
    }

    private Button AddSourceKindButton(
        string labelKey,
        string value,
        string selected,
        Action<string> onSelect)
    {
        var button = new Button
        {
            Content = value == "m3u" ? "M3U/M3U8" :
                value == "stalker" ? T.Get(labelKey) + " (MAC)" : T.Get(labelKey),
            Tag = value,
            Width = 168,
            Height = 30,
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(0),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            FontWeight = FontWeights.SemiBold,
            Style = (Style)FindResource("AddSourceKindButtonStyle"),
            BorderThickness = new Thickness(0),
            Background = new SolidColorBrush(
                value == selected
                    ? System.Windows.Media.Color.FromArgb(0xFF, 0x3E, 0x41, 0x43)
                    : System.Windows.Media.Color.FromArgb(0xFF, 0x18, 0x1E, 0x21)),
            Foreground = new SolidColorBrush(
                value == selected
                    ? System.Windows.Media.Color.FromArgb(0xFF, 0xF1, 0xF1, 0xF1)
                    : System.Windows.Media.Color.FromArgb(0xFF, 0xA7, 0xB3, 0xAE)),
        };
        button.Click += (_, _) => onSelect(value);
        return button;
    }

    private async Task AddPlaylistAsync(
        string kind,
        string name,
        string origin,
        string mac,
        string username = "",
        string password = "",
        bool preferHls = false,
        string serialNumber = "",
        string deviceId = "",
        string deviceId2 = "",
        string signature = "",
        string userAgent = "",
        string referer = "",
        bool catchupPreferHls = false,
        string epgUrl = "",
        bool makeDefault = false,
        PlaylistRefresh? autoRefresh = null,
        SyncScopeChoice live = SyncScopeChoice.Now,
        SyncScopeChoice movies = SyncScopeChoice.Now,
        SyncScopeChoice series = SyncScopeChoice.Now)
    {
        origin = origin.Trim();
        var sourceName = !string.IsNullOrWhiteSpace(name)
            ? name.Trim()
            : kind == "stalker" && !string.IsNullOrWhiteSpace(origin)
                ? origin
                : T.Get(kind switch
                {
                    "xtream" => "Settings.Playlists.Add.DefaultXtream",
                    "m3u" => "Settings.Playlists.Add.DefaultM3u",
                    _ => "Settings.Playlists.Add.DefaultStalker",
                });
        HideSheet();
        try
        {
            if (kind == "xtream")
            {
                var link = XtreamM3uLink.Parse(origin);
                var server = (link?.Server ?? origin).Trim();
                var user = link?.Username ?? username.Trim();
                var pass = link?.Password ?? password;
                if (!IsValidPortalUrl(server) ||
                    string.IsNullOrWhiteSpace(user) ||
                    string.IsNullOrWhiteSpace(pass))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.XtreamRequired"));
                    return;
                }

                var progress = StartImport(out var token);
                AddPlaylistButton.IsEnabled = false;
                SetStatus(T.Get("Settings.Playlists.Add.Importing", sourceName));
                var result = await Task.Run(
                    () => _services.ImportXtreamSourceAsync(
                        new XtreamImportRequest(
                            sourceName,
                            server,
                            user,
                            pass,
                            link?.PreferHls == true || preferHls,
                            CatchupPreferHls: catchupPreferHls,
                            UserAgent: string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim(),
                            Referer: string.IsNullOrWhiteSpace(referer) ? null : referer.Trim(),
                            Live: live,
                            Movies: movies,
                            Series: series),
                        progress,
                        token,
                        autoRefresh ?? PlaylistRefresh.Off,
                        makeDefault));
                SetStatus(T.Get(
                    "Settings.Playlists.Add.Imported",
                    result.Channels.Channels,
                    result.Channels.Categories,
                    result.Vod.Titles,
                    result.Vod.Episodes));
            }
            else if (kind == "m3u")
            {
                if (string.IsNullOrWhiteSpace(origin))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.OriginRequired"));
                    return;
                }

                var trimmedUserAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim();
                var trimmedReferer = string.IsNullOrWhiteSpace(referer) ? null : referer.Trim();
                var trimmedEpg = epgUrl.Trim();
                if (trimmedEpg.Length > 0 &&
                    (!Uri.TryCreate(trimmedEpg, UriKind.Absolute, out var epgUri) ||
                     epgUri.Scheme is not ("http" or "https")))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.EpgUrlInvalid"));
                    return;
                }

                var progress = StartImport(out var token);
                AddPlaylistButton.IsEnabled = false;
                SetStatus(T.Get("Settings.Playlists.Add.Importing", sourceName));

                // A provider's get.php "M3U" export is an Xtream account; import it as one when the
                // panel confirms it, so movies and series are not filed under Live TV.
                var link = XtreamM3uLink.Parse(origin);
                long sourceId;
                if (link is not null &&
                    await _services.Xtream.IsXtreamAccountAsync(
                        new XtreamAccount(link.Server, link.Username, link.Password, link.PreferHls),
                        token))
                {
                    var xtream = await Task.Run(
                        () => _services.ImportXtreamAsync(
                            new XtreamImportRequest(
                                sourceName,
                                link.Server,
                                link.Username,
                                link.Password,
                                link.PreferHls,
                                UserAgent: trimmedUserAgent,
                                Referer: trimmedReferer,
                                CatchupPreferHls: catchupPreferHls),
                            progress,
                            token));
                    sourceId = xtream.Channels.SourceId;
                    SetStatus(T.Get(
                        "Settings.Playlists.Add.Imported",
                        xtream.Channels.Channels,
                        xtream.Channels.Categories,
                        xtream.Vod.Titles,
                        xtream.Vod.Episodes));
                    if (trimmedEpg.Length > 0)
                    {
                        await _services.EnsureEpgFeedAsync(
                            sourceName,
                            trimmedEpg,
                            trimmedUserAgent,
                            sourceId);
                    }
                }
                else
                {
                    // The importer registers the manual EPG URL (or the playlist header's url-tvg).
                    var result = await Task.Run(
                        () => _services.ImportPlaylistAsync(
                            sourceName,
                            origin,
                            userAgent: trimmedUserAgent,
                            referer: trimmedReferer,
                            catchupPreferHls: catchupPreferHls,
                            epgUrl: trimmedEpg.Length > 0 ? trimmedEpg : null,
                            progress: progress,
                            ct: token));
                    sourceId = result.Channels.SourceId;
                    SetStatus(T.Get(
                        "Settings.Playlists.Add.Imported",
                        result.Channels.Channels,
                        result.Channels.Categories,
                        result.Vod.Titles,
                        result.Vod.Episodes));
                }

                if (sourceId > 0)
                {
                    await _services.PlaylistPreferencesStore.SetRefreshAsync(
                        sourceId,
                        autoRefresh ?? PlaylistRefresh.Off);
                    if (makeDefault)
                    {
                        await _services.PlaylistPreferencesStore.SetDefaultSourceAsync(sourceId);
                    }
                }
            }
            else
            {
                if (!IsValidPortalUrl(origin))
                {
                    SetStatus(T.Get("Settings.Playlists.Add.PortalRequired"));
                    return;
                }

                var canonicalMac = CanonicalizeMac(mac);
                if (canonicalMac is null)
                {
                    SetStatus(T.Get("Settings.Playlists.Add.MacInvalid"));
                    return;
                }

                var settings = (await _services.EpgSettingsStore.LoadAsync()) with
                {
                    PortalUrl = origin,
                    Mac = canonicalMac,
                    Token = null,
                    Login = string.IsNullOrWhiteSpace(username) ? null : username.Trim(),
                    Password = string.IsNullOrWhiteSpace(password) ? null : password,
                    SerialNumber = string.IsNullOrWhiteSpace(serialNumber) ? null : serialNumber.Trim(),
                    DeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId.Trim(),
                    DeviceId2 = string.IsNullOrWhiteSpace(deviceId2) ? null : deviceId2.Trim(),
                    Signature = string.IsNullOrWhiteSpace(signature) ? null : signature.Trim(),
                    UserAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Trim(),
                    Referer = string.IsNullOrWhiteSpace(referer) ? null : referer.Trim(),
                };
                await _services.SaveEpgSettingsAsync(settings);
                _settings = settings;
                var progress = StartImport(out var token);
                AddPlaylistButton.IsEnabled = false;
                SetStatus(T.Get("Settings.Playlists.Add.Importing", sourceName));
                var result = await Task.Run(
                    () => _services.ImportStalkerLibraryAsync(sourceName, progress, token, live, movies, series));
                if (result.Channels.SourceId > 0)
                {
                    await _services.PlaylistPreferencesStore.SetRefreshAsync(
                        result.Channels.SourceId,
                        autoRefresh ?? PlaylistRefresh.Off);
                }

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
        catch (OperationCanceledException)
        {
            SetStatus(T.Get("Settings.Status.ImportCancelled"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Playlists.Add.Failed"), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            AddPlaylistButton.IsEnabled = true;
            FinishImport();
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
        HideSheet();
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
            ShowSheet();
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

        ShowSheet();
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

        ShowSheet();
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

    private async void OnOpenEditPlaylistSheet(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

        var kind = row.Kind.ToLowerInvariant();
        var isStalker = kind == "stalker";
        var isXtream = kind == "xtream";
        var source = await _services.Sources.GetAsync(row.Id, CancellationToken.None).ConfigureAwait(true);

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

        panel.Children.Add(EditFieldLabel("Settings.Playlists.Edit.UserAgent"));
        var userAgentBox = new TextBox { Text = source?.UserAgent ?? string.Empty };
        panel.Children.Add(userAgentBox);
        panel.Children.Add(EditFieldLabel("Settings.Playlists.Edit.Referer"));
        var refererBox = new TextBox { Text = source?.Referer ?? string.Empty };
        panel.Children.Add(refererBox);

        TextBox? usernameBox = null;
        PasswordBox? passwordBox = null;
        if (isXtream)
        {
            panel.Children.Add(EditFieldLabel("Settings.Playlists.Add.Username"));
            usernameBox = new TextBox { Text = source?.Username ?? string.Empty };
            panel.Children.Add(usernameBox);
            panel.Children.Add(EditFieldLabel("Settings.Playlists.Add.Password"));
            passwordBox = new PasswordBox { Password = source?.Password ?? string.Empty };
            panel.Children.Add(passwordBox);
        }

        CheckBox? preferHlsCheck = null;
        if (isXtream)
        {
            preferHlsCheck = new CheckBox
            {
                Content = T.Get("Settings.Playlists.Add.PreferHls"),
                IsChecked = source?.PreferHls == true,
                Margin = new Thickness(0, 8, 0, 0),
            };
            panel.Children.Add(preferHlsCheck);
        }

        var catchupCheck = new CheckBox
        {
            Content = T.Get("Settings.Live.CatchupSources.PreferHls"),
            IsChecked = source?.CatchupPreferHls == true,
            Margin = new Thickness(0, 8, 0, 0),
        };
        panel.Children.Add(catchupCheck);

        var syncLiveCheck = new CheckBox
        {
            Content = T.Get("Settings.Stalker.SyncLive"),
            IsChecked = source?.SyncLive ?? true,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var syncMoviesCheck = new CheckBox
        {
            Content = T.Get("Settings.Stalker.SyncMovies"),
            IsChecked = source?.SyncMovies ?? true,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var syncSeriesCheck = new CheckBox
        {
            Content = T.Get("Settings.Stalker.SyncSeries"),
            IsChecked = source?.SyncSeries ?? true,
            Margin = new Thickness(0, 4, 0, 0),
        };
        panel.Children.Add(syncLiveCheck);
        panel.Children.Add(syncMoviesCheck);
        panel.Children.Add(syncSeriesCheck);

        var save = new Button
        {
            Content = T.Get("Common.Save"),
            HorizontalContentAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
            Margin = new Thickness(0, 10, 0, 0),
        };
        var mac = macBox;
        var username = usernameBox;
        var password = passwordBox;
        var preferHls = preferHlsCheck;
        save.Click += (_, _) => _ = SavePlaylistEditAsync(
            row,
            nameBox.Text,
            urlBox.Text,
            mac?.Text,
            userAgentBox.Text,
            refererBox.Text,
            username?.Text ?? source?.Username ?? string.Empty,
            password?.Password ?? source?.Password ?? string.Empty,
            preferHls?.IsChecked == true,
            catchupCheck.IsChecked == true,
            syncLiveCheck.IsChecked == true,
            syncMoviesCheck.IsChecked == true,
            syncSeriesCheck.IsChecked == true);
        panel.Children.Add(save);
        SheetChoices.Children.Add(panel);

        ShowSheet();
    }

    private Grid AddSourceField(string key, Geometry icon, FrameworkElement input)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 2), MinHeight = 48 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(AddSourceIconPlate(icon));
        var label = new TextBlock
        {
            Text = T.Get(key),
            FontSize = 18.4423,
            FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF1, 0xF5, 0xF3)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(11.891, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            LayoutTransform = new ScaleTransform(0.94583721, 1.0572644),
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        FrameworkElement fieldContent = input;
        var fieldMargin = new Thickness(11.891, 15.953049, 0, 0);
        input.VerticalAlignment = VerticalAlignment.Center;
        input.Margin = fieldMargin;
        if (input is TextBox textBox)
        {
            textBox.Style = (Style)FindResource("AddSourceInput");
            textBox.Height = double.NaN;
            textBox.Width = double.NaN;
            textBox.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
            textBox.VerticalAlignment = VerticalAlignment.Stretch;
            textBox.Margin = new Thickness(0);
            textBox.Background = Brushes.Transparent;
            textBox.BorderBrush = Brushes.Transparent;
            textBox.BorderThickness = new Thickness(0);

            fieldContent = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                BorderBrush = (Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Width = 800,
                Height = 34.093903,
                Margin = fieldMargin,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = textBox,
            };
        }
        else if (input is System.Windows.Controls.PasswordBox passwordBox)
        {
            passwordBox.Style = (Style)FindResource("AddSourcePassword");
            passwordBox.Height = double.NaN;
            passwordBox.Width = double.NaN;
            passwordBox.HorizontalAlignment = System.Windows.HorizontalAlignment.Stretch;
            passwordBox.VerticalAlignment = VerticalAlignment.Stretch;
            passwordBox.Margin = new Thickness(0);
            passwordBox.Background = Brushes.Transparent;
            passwordBox.BorderBrush = Brushes.Transparent;
            passwordBox.BorderThickness = new Thickness(0);

            fieldContent = new Border
            {
                Background = (Brush)FindResource("SurfaceBrush"),
                BorderBrush = (Brush)FindResource("SubtleBorderBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(5),
                Width = 800,
                Height = 34.093903,
                Margin = fieldMargin,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
                Child = passwordBox,
            };
        }
        else if (input is ComboBox comboBox)
        {
            comboBox.HorizontalAlignment = System.Windows.HorizontalAlignment.Right;
            comboBox.Margin = new Thickness(11.891, 0, 0, 0);
        }
        Grid.SetColumn(fieldContent, 2);
        grid.Children.Add(fieldContent);
        return grid;
    }

    private Grid AddSourceFieldLabel(string key, Geometry? icon = null)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 2), MinHeight = 48 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(AddSourceIconPlate(icon ?? OwnTVIcons.Edit));
        var label = new TextBlock
        {
            Text = T.Get(key),
            FontSize = 18.4423,
            FontWeight = FontWeights.Normal,
            Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(0xF1, 0xF5, 0xF3)),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(11.891, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            LayoutTransform = new ScaleTransform(0.94583721, 1.0572644),
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        return grid;
    }

    private TextBlock EditFieldLabel(string key) => new()
    {
        Text = T.Get(key),
        Style = (Style)FindResource("SettingsNote"),
        TextWrapping = TextWrapping.Wrap,
        Margin = new Thickness(0, 8, 0, 2),
    };

    private Grid EditFieldLabel(string key, Geometry icon)
    {
        var grid = new Grid { Margin = new Thickness(0, 8, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new Path
        {
            Data = icon,
            Width = 16,
            Height = 16,
            Stretch = Stretch.Uniform,
            Stroke = (Brush)FindResource("MutedTextBrush"),
            StrokeThickness = 1.8,
            Fill = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
        });
        var label = new TextBlock
        {
            Text = T.Get(key),
            Style = (Style)FindResource("SettingsNote"),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        return grid;
    }

    private async Task SavePlaylistEditAsync(
        SourceRow row,
        string name,
        string url,
        string? mac,
        string userAgent,
        string referer,
        string username,
        string password,
        bool preferHls,
        bool catchupPreferHls,
        bool syncLive,
        bool syncMovies,
        bool syncSeries)
    {
        HideSheet();
        var newName = string.IsNullOrWhiteSpace(name) ? row.Name : name.Trim();
        var typedUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        var isStalker = string.Equals(row.Kind, "stalker", StringComparison.OrdinalIgnoreCase);
        var newUrl = isStalker || row.Url is not null ? typedUrl : row.Url;
        var origin = typedUrl ?? row.ImportOrigin;
        try
        {
            var needsResync = await _services.UpdateSourceDetailsAsync(
                row.Id,
                newName,
                newUrl,
                origin,
                mac,
                userAgent,
                referer,
                username,
                password,
                preferHls,
                catchupPreferHls,
                syncLive,
                syncMovies,
                syncSeries,
                CancellationToken.None);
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

        ShowSheet();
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
            HideSheet();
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
                HideSheet();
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
            .Where(source => string.Equals(source.Kind, "stalker", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(source.Kind, "xtream", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var feeds = await _services.ListEpgFeedsAsync(CancellationToken.None);
        if (_route == "leaf:epg-sources")
        {
            Breadcrumb.Text = T.Get("Nav.Settings") + " · " +
                              T.Get("Settings.EpgSources.Count", epgSources.Count + feeds.Count);
        }
        RenderEpgFeedRows(epgSources, feeds);
    }

    private static string DescribeEpgState(Source source)
    {
        var status = source.EpgStatus switch
        {
            EpgSyncStatus.Connecting => T.Get("Settings.Sources.Epg.Connecting"),
            EpgSyncStatus.Synced => T.Get("Settings.Sources.Epg.Synced"),
            EpgSyncStatus.Failed => T.Get("Settings.Sources.Epg.Failed"),
            EpgSyncStatus.DisabledNoChannels => T.Get("Settings.Sources.Epg.DisabledNoChannels"),
            _ => T.Get("Settings.Sources.Epg.NotSynced")
        };
        var last = source.EpgLastSyncUtc is { } timestamp
            ? T.Get("Settings.Sources.Epg.LastSync", timestamp.ToLocalTime())
            : T.Get("Settings.Sources.Epg.Never");
        return $"{status} · {last} · {T.Get("Settings.Sources.Epg.Channels", source.EpgChannels)} · " +
               T.Get("Settings.Sources.Epg.Programmes", source.EpgProgrammes);
    }

    private void RenderEpgFeedRows(IReadOnlyList<Source> sources, IReadOnlyList<EpgFeed> feeds)
    {
        EpgFeedRows.Children.Clear();
        if (sources.Count == 0 && feeds.Count == 0)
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

        for (var i = 0; i < feeds.Count; i++)
        {
            EpgFeedRows.Children.Add(BuildEpgFeedRow(feeds[i], i, feeds.Count));
        }
    }

    private UIElement BuildEpgFeedRow(EpgFeed feed, int index, int total)
    {
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = $"#{index + 1} · {feed.Name}",
            Style = (Style)FindResource("SettingsRowTitle"),
        });
        var state = string.IsNullOrWhiteSpace(feed.LastError)
            ? feed.LastSyncAtMs is { } at
                ? T.Get("Settings.EpgSources.FeedSynced", DateTimeOffset.FromUnixTimeMilliseconds(at).ToLocalTime())
                : T.Get("Settings.EpgSources.FeedNever")
            : T.Get("Settings.EpgSources.FeedError", feed.LastError);
        text.Children.Add(new TextBlock { Text = feed.Url, Style = (Style)FindResource("SettingsRowLine") });
        text.Children.Add(new TextBlock { Text = state, Style = (Style)FindResource("SettingsRowLine") });

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(SmallActionButton(T.Get("Settings.Playlists.Edit"), feed.Id, OnEditEpgFeed));
        actions.Children.Add(SmallActionButton(T.Get("Settings.EpgSources.SyncNow"), feed.Id, OnSyncEpgFeed));
        if (index > 0)
        {
            actions.Children.Add(SmallActionButton("↑", feed.Id, OnMoveEpgFeedUp));
        }
        if (index < total - 1)
        {
            actions.Children.Add(SmallActionButton("↓", feed.Id, OnMoveEpgFeedDown));
        }
        actions.Children.Add(SmallActionButton(T.Get("Settings.EpgSources.Delete"), feed.Id, OnRemoveEpgFeed));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(text, 0);
        Grid.SetColumn(actions, 1);
        grid.Children.Add(text);
        grid.Children.Add(actions);
        return new Border
        {
            Style = (Style)FindResource("SettingsRow"),
            Margin = new Thickness(0, 0, 0, 6),
            Child = grid,
        };
    }

    private Button SmallActionButton(string label, long id, RoutedEventHandler handler)
    {
        var button = new Button
        {
            Content = label,
            Tag = id,
            Margin = new Thickness(4, 0, 0, 0),
            Padding = new Thickness(8, 4, 8, 4),
            Style = (Style)FindResource("BrandButton"),
        };
        button.Click += handler;
        return button;
    }

    private async void OnAddEpgFeed(object sender, RoutedEventArgs e)
    {
        SheetEyebrow.Text = T.Get("Settings.EpgSources.MenuEyebrow");
        SheetTitle.Text = T.Get("Settings.EpgSources.AddFeed");
        SheetText.Text = T.Get("Settings.EpgSources.AddFeedHint");
        SheetChoices.Children.Clear();

        var nameBox = new TextBox { Margin = new Thickness(0, 0, 0, 6) };
        var urlBox = new TextBox { Margin = new Thickness(0, 0, 0, 6) };
        var uaBox = new TextBox { Margin = new Thickness(0, 0, 0, 6) };
        SheetChoices.Children.Add(EditFieldLabel("Settings.EpgSources.FeedName"));
        SheetChoices.Children.Add(nameBox);
        SheetChoices.Children.Add(EditFieldLabel("Settings.EpgSources.FeedUrl"));
        SheetChoices.Children.Add(urlBox);
        SheetChoices.Children.Add(EditFieldLabel("Settings.EpgSources.FeedUserAgent"));
        SheetChoices.Children.Add(uaBox);
        var save = new Button
        {
            Content = T.Get("Common.Save"),
            Style = (Style)FindResource("BrandButton"),
        };
        save.Click += async (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(nameBox.Text) || string.IsNullOrWhiteSpace(urlBox.Text))
            {
                SetStatus(T.Get("Settings.EpgSources.FeedRequired"));
                return;
            }
            try
            {
                await _services.AddEpgFeedAsync(nameBox.Text, urlBox.Text, uaBox.Text);
                HideSheet();
                await LoadEpgSourcesAsync();
                SetStatus(T.Get("Settings.EpgSources.FeedSaved"));
            }
            catch (Exception ex)
            {
                AppLogger.Log("Failed to add EPG feed", ex);
                SetStatus(ex.Message);
            }
        };
        SheetChoices.Children.Add(save);
        ShowSheet();
    }

    /// <summary>Edit an existing EPG source; a changed URL drops its cached programmes.</summary>
    private async void OnEditEpgFeed(object sender, RoutedEventArgs e)
    {
        var id = FeedId(sender);
        if (id == 0)
        {
            return;
        }

        var feeds = await _services.ListEpgFeedsAsync(CancellationToken.None);
        var feed = feeds.FirstOrDefault(item => item.Id == id);
        if (feed is null)
        {
            return;
        }

        SheetEyebrow.Text = T.Get("Settings.EpgSources.MenuEyebrow");
        SheetTitle.Text = T.Get("Settings.Playlists.Edit.Title", feed.Name);
        SheetText.Text = T.Get("Settings.EpgSources.AddFeedHint");
        SheetChoices.Children.Clear();

        var nameBox = new TextBox { Text = feed.Name, Margin = new Thickness(0, 0, 0, 6) };
        var urlBox = new TextBox { Text = feed.Url, Margin = new Thickness(0, 0, 0, 6) };
        var uaBox = new TextBox { Text = feed.UserAgent ?? string.Empty, Margin = new Thickness(0, 0, 0, 6) };
        SheetChoices.Children.Add(EditFieldLabel("Settings.EpgSources.FeedName"));
        SheetChoices.Children.Add(nameBox);
        SheetChoices.Children.Add(EditFieldLabel("Settings.EpgSources.FeedUrl"));
        SheetChoices.Children.Add(urlBox);
        SheetChoices.Children.Add(EditFieldLabel("Settings.EpgSources.FeedUserAgent"));
        SheetChoices.Children.Add(uaBox);

        var save = new Button
        {
            Content = T.Get("Common.Save"),
            Style = (Style)FindResource("BrandButton"),
        };
        save.Click += async (_, _) =>
        {
            var name = nameBox.Text.Trim();
            var url = urlBox.Text.Trim();
            if (name.Length == 0 || url.Length == 0)
            {
                SetStatus(T.Get("Settings.EpgSources.FeedRequired"));
                return;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            {
                SetStatus(T.Get("Settings.Playlists.Add.EpgUrlInvalid"));
                return;
            }

            try
            {
                await _services.UpdateEpgFeedAsync(
                    feed with
                    {
                        Name = name,
                        Url = url,
                        UserAgent = string.IsNullOrWhiteSpace(uaBox.Text) ? null : uaBox.Text.Trim(),
                    });
                HideSheet();
                await LoadEpgSourcesAsync();
                SetStatus(T.Get("Settings.EpgSources.FeedSaved"));
            }
            catch (Exception ex)
            {
                AppLogger.Log("Failed to save EPG feed", ex);
                SetStatus(ex.Message);
            }
        };
        SheetChoices.Children.Add(save);
        ShowSheet();
    }

    private static long FeedId(object sender) => sender is Button { Tag: long id } ? id : 0;

    private async void OnSyncEpgFeed(object sender, RoutedEventArgs e)
    {
        var id = FeedId(sender);
        if (id == 0) return;
        try
        {
            await _services.RefreshEpgFeedAsync(id);
            await LoadEpgSourcesAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to refresh EPG feed", ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnMoveEpgFeedUp(object sender, RoutedEventArgs e) => await MoveFeedAsync(sender, true);

    private async void OnMoveEpgFeedDown(object sender, RoutedEventArgs e) => await MoveFeedAsync(sender, false);

    private async Task MoveFeedAsync(object sender, bool up)
    {
        var id = FeedId(sender);
        if (id != 0)
        {
            await _services.MoveEpgFeedAsync(id, up);
            await LoadEpgSourcesAsync();
        }
    }

    private async void OnRemoveEpgFeed(object sender, RoutedEventArgs e)
    {
        var id = FeedId(sender);
        if (id == 0) return;
        await _services.RemoveEpgFeedAsync(id);
        await LoadEpgSourcesAsync();
    }

    private static string EpgStatusLabel(Source source) => source.EpgStatus switch
    {
        EpgSyncStatus.Connecting => T.Get("Settings.EpgSources.Status.Syncing"),
        EpgSyncStatus.Failed => T.Get("Settings.EpgSources.Status.Error"),
        EpgSyncStatus.DisabledNoChannels => T.Get("Settings.EpgSources.Status.DisabledNoChannels"),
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

        ShowSheet();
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
        HideSheet();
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
        SheetText.Text = row.Status == EpgSyncStatus.DisabledNoChannels
            ? T.Get("Settings.EpgSources.AutoRefreshDisabledNoChannels")
            : T.Get("Settings.EpgSources.AutoRefreshHint");
        SheetChoices.Children.Clear();

        AddEpgRefreshChoice(row, T.Get("Settings.EpgSources.RefreshOff"), 0);
        foreach (var hours in new[] { 1, 3, 6, 12, 24, 48 })
        {
            AddEpgRefreshChoice(row, T.Get("Settings.EpgSources.RefreshValue", hours), hours);
        }
        AddPlaylistSheetItem(T.Get("Settings.EpgSources.ManualDays"), row, null);

        ShowSheet();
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
        HideSheet();
        try
        {
            await _services.Sources.SaveEpgConfigAsync(
                choice.Row.Id, enabled, hours, source.EpgUseLogos, CancellationToken.None);
            if (enabled && source.EpgStatus == EpgSyncStatus.DisabledNoChannels)
            {
                await _services.Sources.SetEpgStatusAsync(
                    choice.Row.Id, EpgSyncStatus.NotSynced, CancellationToken.None);
            }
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

    // ---------------------------------------------------------------- Content settings

    private sealed record DownloadChoice(string Label, VodDownload Download);

    private static readonly string[] SubtitleExtensions = [".srt", ".vtt", ".ass", ".ssa"];

    private static HashSet<string> SplitSet(string value) =>
        value.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.Ordinal);

    private TextBlock AddHeading(Panel panel, string text)
    {
        var block = new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("SettingsSectionHead"),
            Margin = new Thickness(0, 12, 0, 4),
        };
        panel.Children.Add(block);
        return block;
    }

    private TextBlock AddNote(Panel panel, string text)
    {
        var block = new TextBlock { Text = text, Style = (Style)FindResource("SettingsNote") };
        panel.Children.Add(block);
        return block;
    }

    private CheckBox AddCheck(Panel panel, string label, bool isChecked)
    {
        var check = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            Margin = new Thickness(0, 4, 0, 0),
        };
        panel.Children.Add(check);
        return check;
    }

    private TextBox AddField(Panel panel, string label, string value)
    {
        panel.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("SettingsRowLine"),
            Margin = new Thickness(0, 9, 0, 3),
        });
        var box = new TextBox { Text = value, Height = 32, Style = (Style)FindResource("SoftInput") };
        panel.Children.Add(box);
        return box;
    }

    private PasswordBox AddPasswordField(Panel panel, string label)
    {
        panel.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("SettingsRowLine"),
            Margin = new Thickness(0, 9, 0, 3),
        });
        // SoftInput targets TextBox and cannot be assigned to a PasswordBox; mirror its
        // setters (and the implicit TextBox brush setters it is based on) locally instead.
        var box = new PasswordBox
        {
            Height = 32,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        box.SetResourceReference(PasswordBox.BackgroundProperty, "SurfaceBrush");
        box.SetResourceReference(PasswordBox.ForegroundProperty, "TextBrush");
        box.SetResourceReference(PasswordBox.BorderBrushProperty, "SubtleBorderBrush");
        box.SetResourceReference(PasswordBox.CaretBrushProperty, "AccentBrush");
        panel.Children.Add(box);
        return box;
    }

    private ComboBox AddCombo(Panel panel, string label, IReadOnlyList<string> items, string selected, bool editable = false)
    {
        panel.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("SettingsRowLine"),
            Margin = new Thickness(0, 9, 0, 3),
        });
        var combo = new ComboBox
        {
            ItemsSource = items,
            Height = 32,
            MinWidth = 260,
            IsEditable = editable,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
        };
        if (editable)
        {
            combo.Text = selected;
        }
        else
        {
            combo.SelectedItem = items.Contains(selected) ? selected : items.FirstOrDefault() ?? selected;
        }
        panel.Children.Add(combo);
        return combo;
    }

    private Button AddButton(Panel panel, string label, Action onClick)
    {
        var button = new Button
        {
            Content = label,
            Height = 34,
            MinWidth = 170,
            Margin = new Thickness(0, 14, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
        };
        button.Click += (_, _) => onClick();
        panel.Children.Add(button);
        return button;
    }

    private async Task LoadSportsAsync(string slug)
    {
        AppSections.Children.Clear();
        var config = _services.Sports.Config;
        try
        {
            if (slug == "sports")
            {
                AddHeading(AppSections, T.Get("Sports.SettingsTitle"));
                AddNote(AppSections, T.Get("Sports.SettingsHint"));
                var rebuilds = new[]
                {
                    (AutoRebuild.H1, T.Get("Sports.AutoRebuild.H1")),
                    (AutoRebuild.H2, T.Get("Sports.AutoRebuild.H2")),
                    (AutoRebuild.H4, T.Get("Sports.AutoRebuild.H4")),
                    (AutoRebuild.H8, T.Get("Sports.AutoRebuild.H8")),
                    (AutoRebuild.APP_START, T.Get("Sports.AutoRebuild.AppStart")),
                    (AutoRebuild.MANUAL, T.Get("Sports.AutoRebuild.Manual")),
                };
                var rebuild = AddCombo(AppSections, T.Get("Sports.AutoRebuild"),
                    rebuilds.Select(item => item.Item2).ToArray(),
                    rebuilds.First(item => item.Item1 == config.AutoRebuild).Item2);
                var refresh = AddCombo(AppSections, T.Get("Sports.RefreshSeconds"),
                    SportsConfig.LiveRefreshChoices.Select(value => value.ToString(CultureInfo.InvariantCulture))
                        .ToArray(),
                    config.LiveRefreshSeconds.ToString(CultureInfo.InvariantCulture));
                var spoiler = AddCheck(AppSections, T.Get("Sports.SpoilerFree"), config.SpoilerFree);
                var scoreInfo = AddCheck(AppSections, T.Get("Sports.ScoreInInfoBar"), config.ScoreInInfoBar);
                var liveCard = AddCheck(AppSections, T.Get("Sports.LiveCard"), config.Alerts.LiveCard);
                AddNote(AppSections, T.Get("Sports.SettingsProfileHint"));
                AddButton(AppSections, T.Get("Sports.Leagues"), () => OpenRoute("leaf:sports-leagues"));
                AddButton(AppSections, T.Get("Sports.Teams"), () => OpenRoute("leaf:sports-teams"));
                AddButton(AppSections, T.Get("Sports.Alerts"), () => OpenRoute("leaf:sports-alerts"));
                AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveSportsGeneralAsync(
                    rebuilds[rebuild.SelectedIndex].Item1,
                    int.TryParse(refresh.Text, out var seconds) ? seconds : config.LiveRefreshSeconds,
                    spoiler.IsChecked == true,
                    scoreInfo.IsChecked == true,
                    liveCard.IsChecked == true));
                return;
            }

            if (slug == "sports-leagues")
            {
                AddHeading(AppSections, T.Get("Sports.LeagueHint"));
                var followed = config.FollowedLeagues().ToHashSet(StringComparer.Ordinal);
                var boxes = new Dictionary<string, CheckBox>(StringComparer.Ordinal);
                foreach (var sport in config.OrderedSports())
                {
                    AddHeading(AppSections, T.Get("Sports.Sport." + sport));
                    var wrap = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) };
                    foreach (var league in SportsCatalog.LeaguesOf(sport).DistinctBy(league => league.Key))
                    {
                        var box = new CheckBox
                        {
                            Content = league.Name,
                            IsChecked = followed.Contains(league.Key),
                            Margin = new Thickness(0, 4, 18, 4),
                        };
                        boxes[league.Key] = box;
                        wrap.Children.Add(box);
                    }
                    AppSections.Children.Add(wrap);
                }

                var allSports = AddCheck(AppSections, T.Get("Sports.AllSports"), config.AllSports);
                AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveSportsLeaguesAsync(
                    boxes.Where(pair => pair.Value.IsChecked == true).Select(pair => pair.Key).ToArray(),
                    allSports.IsChecked == true));
                return;
            }

            if (slug == "sports-teams")
            {
                AddHeading(AppSections, T.Get("Sports.TeamHint"));
                var query = AddField(AppSections, T.Get("Sports.TeamSearch"), string.Empty);
                var results = new List<FollowedTeam>(config.Teams);
                var rows = new StackPanel();
                AppSections.Children.Add(rows);
                AddButton(AppSections, T.Get("Sports.Search"), () => _ = SearchSportsTeamsAsync(query.Text, results, rows));
                AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveSportsTeamsAsync(results, rows));
                return;
            }

            AddHeading(AppSections, T.Get("Sports.AlertHint"));
            var kinds = config.Alerts.EffectiveKinds;
            var goal = AddCheck(AppSections, T.Get("Sports.AlertKind.GOALS"), kinds.Contains(GoalAlertKind.GOALS));
            var start = AddCheck(AppSections, T.Get("Sports.AlertKind.KICKOFF_FULL_TIME"),
                kinds.Contains(GoalAlertKind.KICKOFF_FULL_TIME));
            var half = AddCheck(AppSections, T.Get("Sports.AlertKind.HALF_TIME"),
                kinds.Contains(GoalAlertKind.HALF_TIME));
            var cards = AddCheck(AppSections, T.Get("Sports.AlertKind.RED_CARDS"),
                kinds.Contains(GoalAlertKind.RED_CARDS));
            var mine = AddCheck(AppSections, T.Get("Sports.AlertMyTeams"), config.Alerts.MyTeams);
            var leagues = AddCheck(AppSections, T.Get("Sports.AlertLeagues"), config.Alerts.FollowedLeagues);
            var closed = AddCheck(AppSections, T.Get("Sports.AlertWhenClosed"), config.Alerts.WhenClosed);
            var alertLead = AddCombo(AppSections, T.Get("Sports.ReminderLead"),
                SportsConfig.ReminderLeadChoices.Select(value => value.ToString(CultureInfo.InvariantCulture))
                    .ToArray(),
                config.ReminderLeadMinutes.ToString(CultureInfo.InvariantCulture));
            AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveSportsAlertsAsync(
                goal.IsChecked == true, start.IsChecked == true, half.IsChecked == true,
                cards.IsChecked == true, mine.IsChecked == true, leagues.IsChecked == true,
                closed.IsChecked == true,
                int.TryParse(alertLead.Text, out var lead) ? lead : config.ReminderLeadMinutes));
            AddButton(AppSections, T.Get("Sports.CheckAlerts"), () => _ = CheckSportsAlertsAsync());
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task SaveSportsGeneralAsync(
        AutoRebuild rebuild, int refresh, bool spoiler, bool scoreInfo, bool liveCard)
    {
        try
        {
            var config = _services.Sports.Config;
            await _services.Sports.SaveConfigAsync(config.With(
                autoRebuild: rebuild,
                liveRefreshSeconds: Math.Clamp(refresh, 10, 600),
                spoilerFree: spoiler,
                scoreInInfoBar: scoreInfo,
                alerts: config.Alerts with { LiveCard = liveCard }));
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task SaveSportsLeaguesAsync(IReadOnlyList<string> leagues, bool allSports)
    {
        try
        {
            var config = _services.Sports.Config;
            await _services.Sports.SaveConfigAsync(config.With(leagues: leagues, allSports: allSports));
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task SearchSportsTeamsAsync(string query, List<FollowedTeam> results, StackPanel rows)
    {
        try
        {
            var found = await _services.Sports.SearchTeamsAsync(query.Trim());
            foreach (var team in found.Where(team => results.All(row => row.Key != team.Key)))
            {
                results.Add(team);
            }

            RenderSportsTeamRows(results, rows);
            SetStatus(T.Get("Sports.TeamResults", found.Count));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private void RenderSportsTeamRows(IReadOnlyList<FollowedTeam> teams, StackPanel rows)
    {
        rows.Children.Clear();
        foreach (var team in teams)
        {
            var box = new CheckBox
            {
                Content = team.LeagueName is null ? team.Name : team.Name + " · " + team.LeagueName,
                IsChecked = true,
                Margin = new Thickness(0, 4, 0, 4),
                Tag = team,
            };
            rows.Children.Add(box);
        }
    }

    private async Task SaveSportsTeamsAsync(IReadOnlyList<FollowedTeam> results, StackPanel rows)
    {
        try
        {
            var selected = rows.Children.OfType<CheckBox>()
                .Where(box => box.IsChecked == true && box.Tag is FollowedTeam)
                .Select(box => (FollowedTeam)box.Tag!)
                .Where(team => results.Any(row => row.Key == team.Key))
                .ToArray();
            var config = _services.Sports.Config;
            await _services.Sports.SaveConfigAsync(config.With(teams: selected));
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task SaveSportsAlertsAsync(
        bool goals, bool kickoff, bool half, bool reds, bool mine, bool leagues, bool closed, int lead)
    {
        try
        {
            var config = _services.Sports.Config;
            var kinds = new List<GoalAlertKind>();
            if (goals) kinds.Add(GoalAlertKind.GOALS);
            if (kickoff) kinds.Add(GoalAlertKind.KICKOFF_FULL_TIME);
            if (half) kinds.Add(GoalAlertKind.HALF_TIME);
            if (reds) kinds.Add(GoalAlertKind.RED_CARDS);
            await _services.Sports.SaveConfigAsync(config.With(
                reminderLeadMinutes: Math.Clamp(lead, 1, 120),
                alerts: new GoalAlerts(
                    Enabled: goals || kickoff || half || reds,
                    WhenClosed: closed,
                    Kinds: kinds,
                    MyTeams: mine,
                    FollowedLeagues: leagues,
                    LiveCard: config.Alerts.LiveCard)));
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task CheckSportsAlertsAsync()
    {
        try
        {
            await _services.Sports.CheckAlertsAsync();
            SetStatus(T.Get("Sports.AlertsChecked"));
        }
        catch (Exception ex)
        {
            SetStatus(ex.Message);
        }
    }

    private async Task LoadAppAsync(string slug)
    {
        AppSections.Children.Clear();
        _general = _services.GeneralSettings;

        if (slug is "sports" or "sports-leagues" or "sports-teams" or "sports-alerts")
        {
            await LoadSportsAsync(slug);
            return;
        }

        if (slug == "proxy")
        {
            var proxy = _services.Proxy;
            AddHeading(AppSections, T.Get("Settings.Network.Proxy"));
            AddNote(AppSections, T.Get("Settings.Network.ProxyHint"));
            var enabled = AddCheck(AppSections, T.Get("Settings.Network.Enabled"), proxy.Enabled);
            var host = AddField(AppSections, T.Get("Settings.Network.Host"), proxy.Host);
            var port = AddField(AppSections, T.Get("Settings.Network.Port"),
                proxy.Port > 0 ? proxy.Port.ToString(CultureInfo.InvariantCulture) : string.Empty);
            var username = AddField(AppSections, T.Get("Settings.Network.Username"), proxy.Username);
            var password = AddPasswordField(AppSections, T.Get("Settings.Network.Password"));
            AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveProxyAsync(
                new ProxyConfig(
                    enabled.IsChecked == true,
                    host.Text,
                    int.TryParse(port.Text, out var p) ? p : 0,
                    username.Text,
                    password.Password)));
            return;
        }

        if (slug == "dns")
        {
            var dns = _services.Dns;
            AddHeading(AppSections, T.Get("Settings.Network.Dns"));
            AddNote(AppSections, T.Get("Settings.Network.DnsHint"));
            var enabled = AddCheck(AppSections, T.Get("Settings.Network.Enabled"), dns.Enabled);
            var host = AddField(AppSections, T.Get("Settings.Network.DnsHost"), dns.Host);
            var port = AddField(AppSections, T.Get("Settings.Network.Port"),
                dns.Port.ToString(CultureInfo.InvariantCulture));
            var presets = new[] { T.Get("Settings.Network.DnsCustom") }
                .Concat(DohPresets.All.Select(preset => preset.Name)).ToList();
            var selected = DohPresets.All.FirstOrDefault(preset => preset.Url == dns.DohUrl).Name ?? presets[0];
            var presetBox = AddCombo(AppSections, T.Get("Settings.Network.DnsPreset"), presets, selected);
            var doh = AddField(AppSections, T.Get("Settings.Network.DnsUrl"), dns.DohUrl);
            presetBox.SelectionChanged += (_, _) =>
            {
                if (presetBox.SelectedIndex > 0)
                {
                    doh.Text = DohPresets.All[presetBox.SelectedIndex - 1].Url;
                }
            };
            AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveDnsAsync(
                new DnsConfig(
                    enabled.IsChecked == true,
                    host.Text,
                    int.TryParse(port.Text, out var p) ? p : 53,
                    doh.Text)));
            return;
        }

        if (slug == "language")
        {
            AddHeading(AppSections, T.Get("Settings.App.LanguageHint"));
            var names = AppLanguages.Languages.Select(language => language.Endonym).ToArray();
            var selected = Array.FindIndex(names, name =>
                string.Equals(name, AppLanguages.DisplayName(_services.Language.Culture), StringComparison.OrdinalIgnoreCase));
            var combo = AddCombo(AppSections, T.Get("Settings.App.Language"), names,
                selected >= 0 ? names[selected] : names[0]);
            AddButton(AppSections, T.Get("Common.Save"), () =>
            {
                var index = Array.FindIndex(names, name => string.Equals(name, combo.SelectedItem as string, StringComparison.OrdinalIgnoreCase));
                var culture = index >= 0
                    ? AppLanguages.Languages[index].Culture
                    : AppLanguages.English;
                _ = SaveLanguageAsync(culture);
            });
            return;
        }

        if (slug == "app-lock")
        {
            AddHeading(AppSections, T.Get("Settings.AppLock.Title"));
            AddNote(AppSections, T.Get("Settings.AppLock.Hint"));
            var enabled = _general.GetBool("settings_lock");
            if (enabled)
            {
                AddNote(AppSections, T.Get("Settings.AppLock.Enabled"));
            }

            var pin = AddPasswordField(AppSections, T.Get("Settings.AppLock.Pin"));
            var confirm = AddPasswordField(AppSections, T.Get("Settings.AppLock.Confirm"));
            AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveAppLockAsync(pin.Password, confirm.Password));
            if (enabled)
            {
                var current = AddPasswordField(AppSections, T.Get("Settings.AppLock.Current"));
                AddButton(AppSections, T.Get("Settings.AppLock.Disable"), () => _ = DisableAppLockAsync(current.Password));
            }

            return;
        }

        AddHeading(AppSections, T.Get("Settings.Diagnostics.Title"));
        AddNote(AppSections, T.Get("Settings.Diagnostics.Hint"));
        var measured = AddCheck(AppSections, T.Get("Settings.Diagnostics.Measured"),
            _general.GetBool("measured_stats"));
        var logging = AddCheck(AppSections, T.Get("Settings.Diagnostics.Logging"),
            _general.GetBool("logging"));
        AddButton(AppSections, T.Get("Common.Save"), () => _ = SaveDiagnosticsAsync(
            measured.IsChecked == true, logging.IsChecked == true));
        AddButton(AppSections, T.Get("Settings.Diagnostics.OpenLog"),
            () => AppServices.OpenFile(AppLogger.LogPath));
        AddButton(AppSections, T.Get("Settings.Diagnostics.ClearLog"), () =>
        {
            if (MessageBox.Show(Window.GetWindow(this), T.Get("Settings.Diagnostics.ClearConfirm"),
                    T.Get("Settings.Diagnostics.Title"), MessageBoxButton.YesNo, MessageBoxImage.Question) ==
                MessageBoxResult.Yes)
            {
                AppLogger.Clear();
                SetStatus(T.Get("Settings.Status.Saved"));
            }
        });
    }

    private async Task SaveProxyAsync(ProxyConfig config)
    {
        try
        {
            await _services.SaveProxyAsync(config);
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadAppAsync("proxy");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task SaveDnsAsync(DnsConfig config)
    {
        try
        {
            await _services.SaveDnsAsync(config);
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadAppAsync("dns");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task SaveLanguageAsync(string culture)
    {
        try
        {
            await _services.SaveLanguageAsync(culture);
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task SaveAppLockAsync(string pin, string confirm)
    {
        if (pin.Length < 4 || !string.Equals(pin, confirm, StringComparison.Ordinal))
        {
            SetStatus(T.Get("Settings.AppLock.Mismatch"));
            return;
        }

        try
        {
            await _services.SaveGeneralSettingAsync("settings_lock_pin", ProfilePin.Hash(pin));
            await _services.SaveGeneralSettingAsync("settings_lock", true);
            _general = _services.GeneralSettings;
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadAppAsync("app-lock");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task DisableAppLockAsync(string pin)
    {
        if (!await _services.VerifySettingsPinAsync(pin))
        {
            SetStatus(T.Get("Settings.Lock.Wrong"));
            return;
        }

        try
        {
            await _services.SaveGeneralSettingAsync("settings_lock", false);
            await _services.SaveGeneralSettingAsync("settings_lock_pin", string.Empty);
            _general = _services.GeneralSettings;
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadAppAsync("app-lock");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task SaveDiagnosticsAsync(bool measured, bool logging)
    {
        try
        {
            await _services.SaveGeneralSettingAsync("measured_stats", measured);
            await _services.SaveGeneralSettingAsync("logging", logging);
            _general = _services.GeneralSettings;
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadProfilesAsync(string slug)
    {
        ProfileSections.Children.Clear();
        _general = _services.GeneralSettings;

        if (slug == "parental")
        {
            AddHeading(ProfileSections, T.Get("Settings.Parental.Title"));
            AddNote(ProfileSections, T.Get("Settings.Parental.Hint"));
            var allProfiles = await _services.Profiles.ListAsync();
            var locked = await _services.VodLibrary.ListLockedCategoriesAsync();
            AddNote(ProfileSections, string.Format(
                CultureInfo.CurrentCulture,
                T.Get("Settings.Parental.Counts"),
                allProfiles.Count(profile => profile.IsKids),
                locked.Count));
            AddButton(ProfileSections, T.Get("Settings.Parental.Manage"), () => OpenRoute("leaf:profiles"));
            AddButton(ProfileSections, T.Get("Settings.Parental.LockSettings"), () => OpenRoute("leaf:profile-lock"));
            return;
        }

        if (slug == "profile-lock")
        {
            AddHeading(ProfileSections, T.Get("Settings.ProfileLock.Title"));
            AddNote(ProfileSections, T.Get("Settings.ProfileLock.Hint"));
            var hasPin = !string.IsNullOrEmpty(_services.CurrentProfile?.PinHash);
            AddNote(ProfileSections, hasPin
                ? T.Get("Settings.ProfileLock.HasPin")
                : T.Get("Settings.ProfileLock.NoPin"));
            var check = AddCheck(ProfileSections, T.Get("Settings.ProfileLock.Enable"),
                _general.GetBool("profile_lock"));
            AddButton(ProfileSections, T.Get("Common.Save"), () => _ = SaveProfileLockAsync(check.IsChecked == true));
            return;
        }

        var profiles = await _services.Profiles.ListAsync();
        var current = await _services.Profiles.CurrentAsync();
        Profile? selected = null;
        var adding = false;

        void Render()
        {
            ProfileSections.Children.Clear();
            AddHeading(ProfileSections, T.Get("Settings.Profile.ListTitle"));
            AddNote(ProfileSections, T.Get("Settings.Profile.Hint"));

            if (selected is null && !adding)
            {
                foreach (var profile in profiles)
                {
                    var tags = new List<string>();
                    if (profile.Id == current?.Id)
                    {
                        tags.Add(T.Get("Settings.Profile.InUse"));
                    }
                    if (profile.IsKids)
                    {
                        tags.Add(T.Get("Settings.Profile.KidsTag"));
                    }
                    if (!string.IsNullOrEmpty(profile.PinHash))
                    {
                        tags.Add(T.Get("Settings.Profile.PinTag"));
                    }

                    var row = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(0, 6, 0, 0),
                    };
                    row.Children.Add(new TextBlock
                    {
                        Text = profile.Name,
                        Width = 220,
                        VerticalAlignment = VerticalAlignment.Center,
                        FontWeight = FontWeights.SemiBold,
                    });
                    row.Children.Add(new TextBlock
                    {
                        // Fixed column so the Edit buttons align across rows regardless of tag text.
                        Text = string.Join(" · ", tags),
                        Width = 140,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                        Foreground = (Brush)FindResource("MutedTextBrush"),
                    });
                    var edit = new Button
                    {
                        Content = T.Get("Settings.Profile.Edit"),
                        Style = (Style)FindResource("BrandButton"),
                        Height = 28,
                        Margin = new Thickness(12, 0, 0, 0),
                    };
                    var captured = profile;
                    edit.Click += (_, _) => { selected = captured; Render(); };
                    row.Children.Add(edit);
                    ProfileSections.Children.Add(row);
                }

                AddButton(ProfileSections, T.Get("Settings.Profile.Add"), () => { adding = true; Render(); });
                return;
            }

            var profileBack = AddButton(ProfileSections, T.Get("Common.Back"), () =>
            {
                selected = null;
                adding = false;
                Render();
            });
            BackNavigation.SetIsBackButton(profileBack, true);
            BackNavigation.SetPriority(profileBack, BackNavigation.PanelPriority);
            var name = AddField(ProfileSections, T.Get("Settings.Profile.Name"), selected?.Name ?? string.Empty);
            var kids = AddCheck(ProfileSections, T.Get("Settings.Profile.Kids"), selected?.IsKids ?? false);
            var pin = AddPasswordField(ProfileSections, T.Get("Settings.Profile.Pin"));
            var confirm = AddPasswordField(ProfileSections, T.Get("Settings.Profile.Confirm"));
            AddNote(ProfileSections, T.Get("Settings.Profile.PinHint"));

            AddButton(ProfileSections, T.Get("Common.Save"), () => _ = SaveProfileAsync(
                selected, adding, name.Text.Trim(), kids.IsChecked == true,
                pin.Password, confirm.Password, Refresh));

            if (selected is not null && selected.Id != current?.Id)
            {
                var switchPin = AddPasswordField(ProfileSections, T.Get("Settings.Profile.SwitchPin"));
                AddButton(ProfileSections, T.Get("Settings.Profile.Switch"), () => _ = SwitchProfileAsync(
                    selected.Id, switchPin.Password, Refresh));
            }

            if (selected is not null && profiles.Count > 1)
            {
                AddButton(ProfileSections, T.Get("Settings.Profile.Delete"), () => _ = DeleteProfileAsync(
                    selected.Id, Refresh));
            }
        }

        async Task Refresh()
        {
            profiles = await _services.Profiles.ListAsync();
            current = await _services.Profiles.CurrentAsync();
            selected = null;
            adding = false;
            Render();
        }

        Render();
    }

    private async Task SaveProfileAsync(
        Profile? selected, bool adding, string name, bool kids, string pin, string confirm, Func<Task> refresh)
    {
        if (!adding && !string.IsNullOrEmpty(pin) && !string.Equals(pin, confirm, StringComparison.Ordinal))
        {
            SetStatus(T.Get("Settings.Profile.Mismatch"));
            return;
        }
        if (adding && (pin.Length < 4 || !string.Equals(pin, confirm, StringComparison.Ordinal)))
        {
            SetStatus(T.Get("Settings.Profile.Mismatch"));
            return;
        }

        try
        {
            if (adding)
            {
                await _services.Profiles.CreateAsync(name, kids, pin.Length > 0 ? pin : null);
            }
            else if (selected is not null)
            {
                await _services.Profiles.UpdateAsync(
                    selected.Id, name, kids, pin.Length > 0 ? pin : null, true);
            }

            SetStatus(T.Get("Settings.Status.Saved"));
            await refresh();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task SwitchProfileAsync(long id, string pin, Func<Task> refresh)
    {
        var switched = await _services.Profiles.SwitchAsync(id, pin);
        // Step 11B.7E test-only observation: strict no-op unless the profile-switch gate
        // is enabled on this process; recorded only after SwitchAsync actually returned.
        ProfileSwitchTestGate.RecordSwitchReturned(id, switched);
        if (!switched)
        {
            SetStatus(T.Get("Settings.Lock.Wrong"));
            return;
        }

        SetStatus(T.Get("Settings.Status.Saved"));
        await refresh();
    }

    private async Task DeleteProfileAsync(long id, Func<Task> refresh)
    {
        if (MessageBox.Show(Window.GetWindow(this), T.Get("Settings.Profile.DeleteConfirm"),
                T.Get("Settings.Profile.Delete"), MessageBoxButton.YesNo, MessageBoxImage.Warning) !=
            MessageBoxResult.Yes)
        {
            return;
        }

        try
        {
            await _services.Profiles.DeleteAsync(id);
            SetStatus(T.Get("Settings.Status.Saved"));
            await refresh();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task SaveProfileLockAsync(bool enabled)
    {
        try
        {
            await _services.SaveGeneralSettingAsync("profile_lock", enabled);
            _general = _services.GeneralSettings;
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadProfilesAsync("profile-lock");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadContentAsync(string slug)
    {
        ContentSections.Children.Clear();
        _general = _services.GeneralSettings;
        try
        {
            switch (slug)
            {
                case "customize":
                    await LoadCustomizeContentAsync();
                    break;
                case "metadata":
                    await LoadMetadataContentAsync();
                    break;
                case "open-subtitles":
                    await LoadSubtitleSearchContentAsync();
                    break;
                case "delete-subtitles":
                    LoadSubtitleDeleteContent();
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.LoadFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadCustomizeContentAsync()
    {
        AddHeading(ContentSections,T.Get("Settings.Content.Customize.Categories"));
        AddNote(ContentSections,T.Get("Settings.Content.Customize.CategoriesHint"));
        var filters = await _services.SourceFilterStore.LoadAsync();
        var regexCheck = AddCheck(ContentSections,T.Get("Settings.Content.Customize.ShowRegexHidden"), filters.ShowHiddenCategories);
        regexCheck.Click += async (_, _) =>
            await SaveSourceFilterVisibilityAsync(filters.CategoryRegex, regexCheck.IsChecked == true);

        foreach (var (kind, key) in new[]
        {
            (VodKind.Movie, "customize_hidden_movie"),
            (VodKind.Series, "customize_hidden_series"),
        })
        {
            AddHeading(ContentSections,T.Get(kind == VodKind.Movie ? "Movies.Title" : "Series.Title"));
            var categories = await _services.VodQuery.ListCategoriesAsync(kind);
            if (categories.Count == 0)
            {
                AddNote(ContentSections,T.Get("Settings.Content.Customize.NoCategories"));
                continue;
            }

            var hidden = SplitSet(_general.Get(key));
            foreach (var category in categories.OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                var check = AddCheck(ContentSections,category.Name, !hidden.Contains(category.Name));
                check.Tag = (kind, category.Name);
                check.Click += OnCustomizeCategoryToggle;
            }
        }

        AddHeading(ContentSections,T.Get("Settings.Content.Customize.HiddenItems"));
        var hiddenKeys = await _services.VodLibraryStore.ListHiddenAsync(_services.VodLibrary.ProfileId);
        var titles = new List<VodTitle>();
        foreach (var kind in new[] { VodKind.Movie, VodKind.Series })
        {
            titles.AddRange(await _services.VodQuery.ListAsync(
                new VodFilter(kind, Limit: 4000), CancellationToken.None));
        }
        var hiddenTitles = titles
            .Where(title => hiddenKeys.Contains(title.Key.Value))
            .GroupBy(title => title.Key.Value)
            .Select(group => group.First())
            .OrderBy(title => title.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (hiddenTitles.Count == 0)
        {
            AddNote(ContentSections,T.Get("Settings.Content.Customize.NoHiddenItems"));
            return;
        }

        foreach (var title in hiddenTitles)
        {
            var button = AddButton(ContentSections,
                T.Get("Settings.Content.Customize.Restore", title.Name),
                () => _ = RestoreHiddenItemAsync(title));
            button.MinWidth = 320;
        }
    }

    private async Task SaveSourceFilterVisibilityAsync(string regex, bool showHidden)
    {
        if (!CategoryNameFilter.IsValid(regex))
        {
            SetStatus(T.Get("Settings.Sources.InvalidRegex"));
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

    private async void OnCustomizeCategoryToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: (VodKind kind, string name) })
        {
            return;
        }

        var key = kind == VodKind.Movie ? "customize_hidden_movie" : "customize_hidden_series";
        var hidden = SplitSet(_services.GeneralSettings.Get(key));
        if (((CheckBox)sender).IsChecked == true)
        {
            hidden.Remove(name);
        }
        else
        {
            hidden.Add(name);
        }

        try
        {
            await _services.SaveGeneralSettingAsync(key, string.Join('|', hidden.OrderBy(x => x, StringComparer.Ordinal)));
            _general = _services.GeneralSettings;
            SetStatus(T.Get("Settings.Status.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task RestoreHiddenItemAsync(VodTitle title)
    {
        try
        {
            await _services.SetVodHiddenAsync(title, false);
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadContentAsync("customize");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadMetadataContentAsync()
    {
        AddHeading(ContentSections,T.Get("Settings.Content.Metadata.Title"));
        AddNote(ContentSections,T.Get("Settings.Content.Metadata.Hint"));
        var source = AddCombo(ContentSections,
            T.Get("Settings.Content.Metadata.Source"),
            [T.Get("Settings.Content.Metadata.Off"), T.Get("Settings.Content.Metadata.Provider"), "TMDB"],
            GeneralChoiceLabel("metadata_source", _general.Get("metadata_source")));
        var language = AddCombo(ContentSections,
            T.Get("Settings.Content.Metadata.Language"),
            ["pt-PT", "pt-BR", "en-US", "fr-FR", "es-ES", "de-DE"],
            _general.Get("metadata_language"),
            editable: true);
        var apiKey = AddField(ContentSections,
            T.Get("Settings.Content.Metadata.ApiKey"),
            await _services.VodLibraryStore.GetSettingAsync("tmdbKey") ?? string.Empty);
        AddNote(ContentSections,T.Get("Settings.Content.Metadata.ApiHint"));

        AddButton(ContentSections,T.Get("Common.Save"), async () =>
        {
            try
            {
                var canonical = source.SelectedIndex switch
                {
                    0 => "off",
                    2 => "tmdb",
                    _ => "provider",
                };
                await _services.SaveGeneralSettingAsync("metadata_source", canonical);
                await _services.SaveGeneralSettingAsync("metadata_language",
                    string.IsNullOrWhiteSpace(language.Text) ? "en-US" : language.Text.Trim());
                await _services.VodLibraryStore.SetSettingAsync(
                    "tmdbKey",
                    string.IsNullOrWhiteSpace(apiKey.Text) ? null : apiKey.Text.Trim());
                _general = _services.GeneralSettings;
                SetStatus(T.Get("Settings.Status.Saved"));
                RenderCurrentPage();
            }
            catch (Exception ex)
            {
                AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
                SetStatus(ex.Message);
            }
        });
    }

    private async Task LoadSubtitleSearchContentAsync()
    {
        AddHeading(ContentSections,T.Get("Settings.Content.Subtitles.Title"));
        AddNote(ContentSections,T.Get("Settings.Content.Subtitles.OnlineNa"));
        var language = AddCombo(ContentSections,
            T.Get("Settings.Content.Subtitles.Language"),
            ["pt-PT", "pt-BR", "en-US", "fr-FR", "es-ES", "de-DE"],
            _general.Get("subtitle_language"),
            editable: true);
        var normalize = AddCheck(ContentSections,T.Get("Settings.Content.Subtitles.Normalize"),
            _general.GetBool("subtitle_normalize"));
        AddButton(ContentSections,T.Get("Common.Save"), async () =>
        {
            try
            {
                await _services.SaveGeneralSettingAsync("subtitle_language",
                    string.IsNullOrWhiteSpace(language.Text) ? "en-US" : language.Text.Trim());
                await _services.SaveGeneralSettingAsync("subtitle_normalize", normalize.IsChecked == true);
                _general = _services.GeneralSettings;
                SetStatus(T.Get("Settings.Status.Saved"));
                RenderCurrentPage();
            }
            catch (Exception ex)
            {
                AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
                SetStatus(ex.Message);
            }
        });

        AddHeading(ContentSections,T.Get("Settings.Content.Subtitles.LocalSearch"));
        var downloads = _services.VodDownload.Downloads
            .Select(download => new DownloadChoice(download.Title, download))
            .ToList();
        var pick = new ComboBox
        {
            ItemsSource = downloads,
            DisplayMemberPath = nameof(DownloadChoice.Label),
            Height = 32,
            MinWidth = 360,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Margin = new Thickness(0, 4, 0, 0),
        };
        var title = AddField(ContentSections,T.Get("Settings.Content.Subtitles.TitleOverride"), string.Empty);
        pick.SelectionChanged += (_, _) =>
        {
            if (pick.SelectedItem is DownloadChoice choice)
            {
                title.Text = choice.Download.Title;
            }
        };
        ContentSections.Children.Insert(ContentSections.Children.Count - 1, pick);

        var results = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        ContentSections.Children.Add(results);
        AddButton(ContentSections,T.Get("Settings.Content.Subtitles.Search"), () =>
        {
            results.Children.Clear();
            var roots = new List<string>();
            if (pick.SelectedItem is DownloadChoice choice)
            {
                var directory = System.IO.Path.GetDirectoryName(choice.Download.TargetPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    roots.Add(directory);
                }
            }
            roots.Add(_services.DownloadsDirectory);
            var term = NormalizeSubtitleTitle(title.Text, normalize.IsChecked == true);
            var files = roots
                .Where(Directory.Exists)
                .SelectMany(root => SafeListSubtitleFiles(root))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(path => string.IsNullOrEmpty(term) ||
                    NormalizeSubtitleTitle(System.IO.Path.GetFileNameWithoutExtension(path), normalize.IsChecked == true)
                        .Contains(term, StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                results.Children.Add(new TextBlock
                {
                    Text = T.Get("Settings.Content.Subtitles.None"),
                    Style = (Style)FindResource("SettingsNote"),
                });
                return;
            }

            results.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.Content.Subtitles.Found", files.Count),
                Style = (Style)FindResource("SettingsRowLine"),
            });
            foreach (var file in files)
            {
                results.Children.Add(new TextBlock { Text = file, Style = (Style)FindResource("SettingsRowLine") });
            }
        });
    }

    private static string NormalizeSubtitleTitle(string value, bool normalize)
    {
        var text = value.Trim();
        if (!normalize)
        {
            return text;
        }

        var decomposed = text.Normalize(System.Text.NormalizationForm.FormD);
        var chars = decomposed
            .Where(c => CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark)
            .ToArray();
        var cleaned = new string(chars).Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant();
        return System.Text.RegularExpressions.Regex.Replace(cleaned, "[^a-z0-9]+", " ").Trim();
    }

    private void LoadSubtitleDeleteContent()
    {
        AddHeading(ContentSections,T.Get("Settings.Content.Delete.Title"));
        AddNote(ContentSections,T.Get("Settings.Content.Delete.Hint"));
        var files = SafeListSubtitleFiles(_services.DownloadsDirectory)
            .OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (files.Count == 0)
        {
            AddNote(ContentSections,T.Get("Settings.Content.Delete.None"));
            return;
        }

        var checks = new List<CheckBox>();
        foreach (var file in files)
        {
            var label = string.Format(
                CultureInfo.CurrentCulture,
                "{0}  ·  {1:N0} KB",
                System.IO.Path.GetFileName(file),
                new FileInfo(file).Length / 1024);
            var check = AddCheck(ContentSections,label, false);
            check.Tag = file;
            checks.Add(check);
        }

        AddButton(ContentSections,T.Get("Settings.Content.Delete.Selected"), () =>
        {
            var selected = checks.Where(check => check.IsChecked == true)
                .Select(check => (string)check.Tag)
                .ToList();
            if (selected.Count == 0)
            {
                SetStatus(T.Get("Settings.Content.Delete.NoneSelected"));
                return;
            }

            var confirm = MessageBox.Show(
                Window.GetWindow(this),
                T.Get("Settings.Content.Delete.Confirm", selected.Count),
                T.Get("Settings.Content.Delete.Title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                return;
            }

            var deleted = 0;
            foreach (var file in selected)
            {
                try
                {
                    File.Delete(file);
                    deleted++;
                }
                catch (Exception ex)
                {
                    AppLogger.Log(T.Get("Settings.Content.Delete.Failed", file), ex);
                }
            }
            SetStatus(T.Get("Settings.Content.Delete.Deleted", deleted));
            LoadSubtitleDeleteContent();
        });
    }

    // ---------------------------------------------------------------- Player settings

    private async Task LoadPlayerAsync(string slug)
    {
        PlayerSections.Children.Clear();
        _general = _services.GeneralSettings;
        try
        {
            switch (slug)
            {
                case "latency":
                    LoadLatencyPanel();
                    break;
                case "playback":
                    LoadPlaybackPanel();
                    break;
                case "external-player":
                    LoadExternalPlayerPanel();
                    break;
                case "subtitle-appearance":
                    LoadSubtitleAppearancePanel();
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.LoadFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void LoadLatencyPanel()
    {
        AddHeading(PlayerSections, T.Get("Settings.Player.Latency.Title"));
        AddNote(PlayerSections, T.Get("Settings.Player.Latency.Hint"));
        var profiles = new[]
        {
            T.Get("Settings.Player.Latency.Low"),
            T.Get("Settings.Player.Latency.Medium"),
            T.Get("Settings.Player.Latency.High"),
        };
        var profile = AddCombo(PlayerSections, T.Get("Settings.Player.Latency.Profile"), profiles,
            profiles[Math.Clamp(CanonicalIndex("latency_profile", _general.Get("latency_profile")), 0, profiles.Length - 1)]);

        AddHeading(PlayerSections, T.Get("Settings.Player.Latency.Live.Title"));
        var liveModes = new[] { LiveBufferPolicy.Balanced, LiveBufferPolicy.Low, LiveBufferPolicy.Stable, LiveBufferPolicy.Custom };
        var liveLabels = new[]
        {
            T.Get("Settings.Player.Latency.Live.Balanced"),
            T.Get("Settings.Player.Latency.Low"),
            T.Get("Settings.Player.Latency.Live.Stable"),
            T.Get("Settings.Player.Latency.Live.Custom"),
        };
        var storedMode = _general.Get("live_latency");
        var live = AddCombo(PlayerSections, T.Get("Settings.Player.Latency.Live.Profile"), liveLabels,
            liveLabels[Math.Clamp(Array.FindIndex(liveModes,
                mode => string.Equals(mode, storedMode, StringComparison.OrdinalIgnoreCase)), 0, liveModes.Length - 1)]);
        var storedCustom = _general.Get("live_custom_secs");
        var customSecs = int.TryParse(storedCustom, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedCustom) &&
                         parsedCustom > 0
            ? LiveBufferPolicy.ClampCustom(parsedCustom)
            : LiveBufferPolicy.DefaultCustomSecs;
        var custom = AddField(PlayerSections, T.Get("Settings.Player.Latency.Live.CustomSecs"),
            customSecs.ToString(CultureInfo.InvariantCulture));
        var prerollValues = new[] { 0, 2, 5, 10 };
        var prerollLabels = prerollValues.Select(value => value.ToString(CultureInfo.InvariantCulture)).ToArray();
        var prerollSecs = LiveBufferPolicy.ClampPreroll(_general.GetInt("live_preroll_secs"));
        var preroll = AddCombo(PlayerSections, T.Get("Settings.Player.Latency.Live.Preroll"), prerollLabels,
            prerollLabels[Math.Clamp(Array.IndexOf(prerollValues, prerollSecs), 0, prerollValues.Length - 1)]);

        AddButton(PlayerSections, T.Get("Common.Save"), () =>
        {
            var value = profile.SelectedIndex switch
            {
                1 => "medium",
                2 => "high",
                _ => "low",
            };
            var selectedCustom = int.TryParse(custom.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var entered) &&
                                 entered > 0
                ? LiveBufferPolicy.ClampCustom(entered)
                : LiveBufferPolicy.DefaultCustomSecs;
            custom.Text = selectedCustom.ToString(CultureInfo.InvariantCulture);
            _ = SaveGeneralValuesAsync(
                ("latency_profile", value),
                ("live_latency", liveModes[Math.Clamp(live.SelectedIndex, 0, liveModes.Length - 1)]),
                ("live_custom_secs", selectedCustom.ToString(CultureInfo.InvariantCulture)),
                ("live_preroll_secs", prerollValues[Math.Clamp(preroll.SelectedIndex, 0, prerollValues.Length - 1)]
                    .ToString(CultureInfo.InvariantCulture)));
        });
    }

    private void LoadPlaybackPanel()
    {
        AddHeading(PlayerSections, T.Get("Settings.Player.Playback.Title"));
        AddNote(PlayerSections, T.Get("Settings.Player.Playback.Hint"));
        var speeds = PlaybackSpeed.Steps.Select(PlaybackSpeed.Format).ToList();
        var speed = AddCombo(
            PlayerSections,
            T.Get("Settings.Player.Playback.Speed"),
            speeds,
            PlaybackSpeed.Format(PlaybackSpeed.Parse(_general.Get("playback_speed"))));
        var skipIntro = AddCheck(
            PlayerSections,
            T.Get("Settings.Player.Playback.SkipIntro"),
            _general.GetBool("skip_intro"));
        var introKey = AddPasswordField(PlayerSections, T.Get("Settings.Player.Playback.IntroKey"));

        AddButton(PlayerSections, T.Get("Common.Save"), () =>
        {
            var values = new List<(string Key, string Value)>
            {
                ("playback_speed", PlaybackSpeed.Steps[Math.Clamp(speed.SelectedIndex, 0, speeds.Count - 1)]
                    .ToString("0.##", CultureInfo.InvariantCulture)),
                ("skip_intro", skipIntro.IsChecked == true ? "true" : "false"),
            };
            if (!string.IsNullOrWhiteSpace(introKey.Password))
            {
                values.Add(("introdb_key", introKey.Password.Trim()));
            }

            _ = SaveGeneralValuesAsync([.. values]);
        });
    }

    private void LoadExternalPlayerPanel()
    {
        AddHeading(PlayerSections, T.Get("Settings.Player.External.Title"));
        AddNote(PlayerSections, T.Get("Settings.Player.External.Hint"));
        var storedPath = _general.Get("external_player_path");
        var application = AddField(PlayerSections, T.Get("Settings.Player.External.Application"),
            string.IsNullOrWhiteSpace(storedPath) ? T.Get("Settings.Player.External.None") : storedPath);
        application.IsReadOnly = true;
        AddButton(PlayerSections, T.Get("Settings.Player.External.Pick"), () =>
        {
            var dialog = new OpenFileDialog
            {
                Title = T.Get("Settings.Player.External.Pick"),
                Filter = L("Aplicações|*.exe|Todos os ficheiros|*.*", "Applications|*.exe|All files|*.*"),
            };
            if (dialog.ShowDialog() == true)
            {
                application.Text = dialog.FileName;
            }
        });
        var formats = AddField(PlayerSections, T.Get("Settings.Player.External.Formats"),
            _general.Get("external_player_formats"));
        AddNote(PlayerSections, T.Get("Settings.Player.External.FormatsHint"));
        AddButton(PlayerSections, T.Get("Common.Save"), () =>
        {
            var selected = application.Text.Trim();
            if (string.Equals(selected, T.Get("Settings.Player.External.None"), StringComparison.OrdinalIgnoreCase))
            {
                selected = string.Empty;
            }
            _ = SaveGeneralValuesAsync(
                ("external_player_path", selected),
                ("external_player_formats", formats.Text.Trim()));
        });
    }

    private void LoadSubtitleAppearancePanel()
    {
        AddHeading(PlayerSections, T.Get("Settings.Player.Subtitle.Title"));
        AddNote(PlayerSections, T.Get("Settings.Player.Subtitle.Hint"));
        var size = AddCombo(PlayerSections, T.Get("Settings.Player.Subtitle.Size"),
            ["50%", "75%", "100%", "125%", "150%", "200%"],
            _general.Get("subtitle_size") + "%", editable: true);
        var fonts = new[] { "sans-serif", "serif", "monospace" };
        var fontLabels = new[]
        {
            T.Get("Settings.Player.Subtitle.Sans"),
            T.Get("Settings.Player.Subtitle.Serif"),
            T.Get("Settings.Player.Subtitle.Mono"),
        };
        var font = AddCombo(PlayerSections, T.Get("Settings.Player.Subtitle.Font"), fontLabels,
            fontLabels[Math.Clamp(CanonicalIndex("subtitle_font", _general.Get("subtitle_font")), 0, fontLabels.Length - 1)]);
        var colours = GeneralChoiceCanonicals["subtitle_color"];
        var colourLabels = new[]
        {
            T.Get("Settings.Player.Subtitle.Default"),
            T.Get("Settings.Player.Subtitle.White"),
            T.Get("Settings.Player.Subtitle.Yellow"),
            T.Get("Settings.Player.Subtitle.Cyan"),
            T.Get("Settings.Player.Subtitle.Green"),
        };
        var colour = AddCombo(PlayerSections, T.Get("Settings.Player.Subtitle.Colour"), colourLabels,
            colourLabels[Math.Clamp(CanonicalIndex("subtitle_color", _general.Get("subtitle_color")), 0, colourLabels.Length - 1)]);
        var anchors = SubtitleStyle.Anchors;
        var anchorLabels = anchors
            .Select(anchor => T.Get("Settings.Player.Subtitle.Anchor." + anchor))
            .ToArray();
        var anchor = AddCombo(PlayerSections, T.Get("Settings.Player.Subtitle.Anchor"), anchorLabels,
            anchorLabels[Math.Clamp(CanonicalIndex("subtitle_anchor", SubtitleStyle.NormaliseAnchor(_general.Get("subtitle_anchor"))), 0, anchorLabels.Length - 1)]);
        var position = AddCombo(PlayerSections, T.Get("Settings.Player.Subtitle.Position"),
            ["0", "25", "50", "75", "100", "125", "150"],
            _general.Get("subtitle_position"), editable: true);
        var opacity = _general.GetInt("subtitle_background");
        var backgroundItems = new List<string> { T.Get("Settings.Player.Subtitle.Default") };
        backgroundItems.AddRange(new[] { "0%", "25%", "50%", "75%", "100%" });
        var background = AddCombo(PlayerSections, T.Get("Settings.Player.Subtitle.Background"), backgroundItems,
            opacity == SubtitleStyle.OpacityDefault ? backgroundItems[0] : opacity + "%", editable: true);
        AddButton(PlayerSections, T.Get("Common.Save"), () =>
        {
            var opacityText = background.Text.Trim().TrimEnd('%');
            var opacityValue = int.TryParse(opacityText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? SubtitleStyle.ClampOpacity(parsed)
                : SubtitleStyle.OpacityDefault;
            _ = SaveGeneralValuesAsync(
                ("subtitle_size", ClampText(size.Text, SubtitleStyle.ScaleMin, SubtitleStyle.ScaleMax, 100)),
                ("subtitle_font", fonts[Math.Clamp(font.SelectedIndex, 0, fonts.Length - 1)]),
                ("subtitle_color", colours[Math.Clamp(colour.SelectedIndex, 0, colours.Length - 1)]),
                ("subtitle_anchor", anchors[Math.Clamp(anchor.SelectedIndex, 0, anchors.Count - 1)]),
                ("subtitle_position", ClampText(position.Text, 0, 150, 100)),
                ("subtitle_background", opacityValue.ToString(CultureInfo.InvariantCulture)));
        });
    }

    private async Task LoadLiveAsync(string slug)
    {
        LiveSections.Children.Clear();
        _general = _services.GeneralSettings;
        try
        {
            switch (slug)
            {
                case "live-preview":
                    AddHeading(LiveSections, T.Get("Settings.Live.Preview.Title"));
                    AddNote(LiveSections, T.Get("Settings.Live.Preview.Note"));
                    break;
                case "category-order":
                    await LoadCategoryOrderPanelAsync();
                    break;
                case "guide-density":
                    AddHeading(LiveSections, T.Get("Settings.Live.Density.Title"));
                    AddNote(LiveSections, T.Get("Settings.Live.Density.Hint"));
                    var density = AddCombo(LiveSections, T.Get("Settings.Live.Density.Value"),
                        ["70%", "85%", "100%", "115%", "130%"],
                        _general.GetInt("guide_density") + "%", editable: true);
                    AddButton(LiveSections, T.Get("Common.Save"), () =>
                        _ = SaveGeneralValuesAsync(
                            ("guide_density", ClampText(density.Text, 70, 130, 100))));
                    break;
                case "keep-watching":
                    AddHeading(LiveSections, T.Get("Settings.Watch.KeepWatching.Title"));
                    AddNote(LiveSections, T.Get("Settings.Watch.KeepWatching.Hint"));
                    var rows = AddCombo(LiveSections, T.Get("Settings.Watch.KeepWatching.Rows"),
                        ["1", "2", "3", "4", "5", "6", "7", "8"],
                        _general.GetInt("keep_watching").ToString(CultureInfo.InvariantCulture));
                    AddButton(LiveSections, T.Get("Common.Save"), () =>
                        _ = SaveGeneralValuesAsync(
                            ("keep_watching", ClampText(rows.Text, 1, 8, 3))));
                    break;
                case "clear-history":
                    AddHeading(LiveSections, T.Get("Settings.Watch.ClearHistory.Title"));
                    AddNote(LiveSections, T.Get("Settings.Watch.ClearHistory.Hint"));
                    AddButton(LiveSections, T.Get("Settings.Watch.ClearHistory.Button"), ClearWatchHistory);
                    break;
                case "recordings":
                    await LoadRecordingsPanelAsync();
                    break;
                case "schedule":
                    await LoadSchedulePanelAsync();
                    break;
                case "storage":
                    AddHeading(LiveSections, T.Get("Settings.Watch.Storage.Title"));
                    AddNote(LiveSections, T.Get("Settings.Watch.Storage.Hint"));
                    var path = AddField(LiveSections, T.Get("Settings.Watch.Storage.Path"), _services.DownloadsDirectory);
                    path.IsReadOnly = true;
                    break;
                case "catchup-sources":
                    await LoadCatchupSourcesPanelAsync();
                    break;
                case "preroll":
                case "tune-timeout":
                    AddHeading(LiveSections, T.Get("Settings.Watch.UnavailableTitle"));
                    AddNote(LiveSections, T.Get("Settings.Watch.UnavailableNote"));
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.LoadFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadCatchupSourcesPanelAsync()
    {
        AddHeading(LiveSections, T.Get("Settings.Live.CatchupSources.Title"));
        AddNote(LiveSections, T.Get("Settings.Live.CatchupSources.Hint"));
        var sources = (await _services.Sources.ListAsync(CancellationToken.None))
            .OrderBy(source => source.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (sources.Count == 0)
        {
            AddNote(LiveSections, T.Get("Settings.Live.CatchupSources.None"));
            return;
        }

        var picker = AddCombo(LiveSections, T.Get("Settings.Live.CatchupSources.Source"),
            sources.Select(source => source.Name).ToList(), sources[0].Name);
        var days = AddField(LiveSections, T.Get("Settings.Live.CatchupSources.Days"), string.Empty);
        var zone = AddField(LiveSections, T.Get("Settings.Live.CatchupSources.TimeZone"), string.Empty);
        var giveUp = AddField(LiveSections, T.Get("Settings.Live.CatchupSources.GiveUp"), string.Empty);
        var referer = AddField(LiveSections, T.Get("Settings.Live.CatchupSources.Referer"), string.Empty);
        var hls = AddCheck(LiveSections, T.Get("Settings.Live.CatchupSources.PreferHls"), false);

        void Fill(Source source)
        {
            days.Text = source.CatchupDays.ToString(CultureInfo.InvariantCulture);
            zone.Text = source.ServerTimeZone ?? string.Empty;
            giveUp.Text = source.GiveUpMs.ToString(CultureInfo.InvariantCulture);
            referer.Text = source.Referer ?? string.Empty;
            hls.IsChecked = source.CatchupPreferHls;
        }

        Fill(sources[0]);
        picker.SelectionChanged += (_, _) =>
        {
            var index = picker.SelectedIndex;
            if (index >= 0 && index < sources.Count)
            {
                Fill(sources[index]);
            }
        };
        AddButton(LiveSections, T.Get("Common.Save"), () => _ = SaveCatchupSourceAsync(
            sources[Math.Clamp(picker.SelectedIndex, 0, sources.Count - 1)],
            days.Text,
            zone.Text,
            giveUp.Text,
            referer.Text,
            hls.IsChecked == true));
    }

    private async Task SaveCatchupSourceAsync(
        Source source,
        string days,
        string zone,
        string giveUp,
        string referer,
        bool preferHls)
    {
        try
        {
            await _services.Sources.SaveProviderConfigAsync(
                source.Id,
                source.Username,
                source.Password,
                source.UserAgent,
                string.IsNullOrWhiteSpace(referer) ? null : referer.Trim(),
                source.PreferHls,
                int.TryParse(days, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d)
                    ? Math.Clamp(d, 0, 30)
                    : 0,
                preferHls,
                string.IsNullOrWhiteSpace(zone) ? null : zone.Trim(),
                int.TryParse(giveUp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var g)
                    ? Math.Max(0, g)
                    : 0,
                CancellationToken.None).ConfigureAwait(false);
            SetStatus(T.Get("Settings.Live.CatchupSources.Saved"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadCategoryOrderPanelAsync()
    {
        AddHeading(LiveSections, T.Get("Settings.Live.CategoryOrder.Title"));
        AddNote(LiveSections, T.Get("Settings.Live.CategoryOrder.Hint"));
        var categories = (await _services.Categories.ListAsync(null, CancellationToken.None))
            .OrderBy(category => category.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        if (categories.Count == 0)
        {
            AddNote(LiveSections, T.Get("Settings.Live.CategoryOrder.Empty"));
            return;
        }

        var order = GeneralSettingsValues.ParseCategoryOrder(_general.Get("live_category_order")).ToList();
        var ordered = categories
            .OrderBy(category =>
            {
                var index = order.IndexOf(category.Id);
                return index < 0 ? int.MaxValue : index;
            })
            .ThenBy(category => category.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
        for (var index = 0; index < ordered.Count; index++)
        {
            var current = index;
            AddLiveAction(
                ordered[current].Name,
                T.Get("Settings.Live.CategoryOrder.Up"),
                () => MoveCategory(ordered, current, -1));
        }
    }

    private void MoveCategory(IList<Category> categories, int index, int delta)
    {
        var target = index + delta;
        if (target < 0 || target >= categories.Count)
        {
            return;
        }

        (categories[index], categories[target]) = (categories[target], categories[index]);
        var order = string.Join("|", categories.Select(category =>
            category.Id.ToString(CultureInfo.InvariantCulture)));
        _ = SaveGeneralValuesAsync(("live_category_order", order));
    }

    private async Task LoadRecordingsPanelAsync()
    {
        AddHeading(LiveSections, T.Get("Settings.Watch.Recordings.Title"));
        AddNote(LiveSections, T.Get("Settings.Watch.Recordings.Note"));
        var schedules = await _services.RecordingScheduleStore.ListAsync();
        if (schedules.Count == 0)
        {
            AddNote(LiveSections, T.Get("Settings.Watch.Recordings.Empty"));
        }

        foreach (var schedule in schedules)
        {
            var kind = schedule.Capture
                ? T.Get("Settings.Watch.Schedule.Record")
                : string.Format(CultureInfo.CurrentCulture, T.Get("Settings.Watch.Schedule.RemindMinutes"), schedule.LeadMinutes);
            var label = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1} · {2} · {3}",
                DateTimeOffset.FromUnixTimeMilliseconds(schedule.StartUtcMs).ToLocalTime(),
                schedule.ChannelName,
                schedule.Title,
                kind);
            AddLiveAction(label, T.Get("Settings.Watch.Recordings.Remove"), () =>
            {
                _ = RemoveScheduleAsync(schedule.Id);
            });
        }

        var recordings = await _services.RecordingManager.ListAsync();
        if (recordings.Count == 0)
        {
            return;
        }

        AddHeading(LiveSections, T.Get("Settings.Watch.Recordings.Captures"));
        foreach (var recording in recordings.Take(12))
        {
            var state = recording.State switch
            {
                LocalRecordingState.Recording => T.Get("Settings.Watch.Recordings.Active"),
                LocalRecordingState.Completed => T.Get("Settings.Watch.Recordings.Done"),
                LocalRecordingState.Refused => T.Get("Settings.Watch.Recordings.Refused"),
                _ => T.Get("Settings.Watch.Recordings.Failed")
            };
            var label = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1} · {2} · {3}",
                recording.Title,
                state,
                recording.Bytes / 1048576.0,
                ServiceErrors.Format(recording.Error));
            AddNote(LiveSections, label.TrimEnd(' ', '·'));
        }
    }

    private async Task RemoveScheduleAsync(long id)
    {
        try
        {
            await _services.RecordingScheduleStore.RemoveAsync(id);
            SetStatus(T.Get("Settings.Watch.Recordings.Removed"));
            RenderCurrentPage();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async Task LoadSchedulePanelAsync()
    {
        AddHeading(LiveSections, T.Get("Settings.Watch.Schedule.Title"));
        AddNote(LiveSections, T.Get("Settings.Watch.Schedule.Note"));
        var channels = await _services.Channels.ListGuideChannelsAsync(null, null);
        var byKey = channels
            .GroupBy(channel => channel.EpgKey, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.Ordinal);
        var keys = byKey.Keys.Take(60).ToArray();
        if (keys.Length == 0)
        {
            AddNote(LiveSections, T.Get("Settings.Watch.Schedule.Empty"));
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var programmes = await _services.Programmes.ListAsync(
            new GuideWindow(keys, now, now.AddHours(24)));
        var upcoming = programmes
            .Where(programme => programme.StartUtc > now)
            .OrderBy(programme => programme.StartUtc)
            .Take(12)
            .ToList();
        if (upcoming.Count == 0)
        {
            AddNote(LiveSections, T.Get("Settings.Watch.Schedule.Empty"));
            return;
        }

        foreach (var programme in upcoming)
        {
            if (!byKey.TryGetValue(programme.ChannelKey, out var channel))
            {
                continue;
            }

            var label = string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1} · {2}",
                programme.StartUtc.ToLocalTime(),
                channel.Name,
                programme.Title);
            AddLiveAction(label, T.Get("Settings.Watch.Schedule.RemindNow"), () =>
                _ = AddScheduleAsync(channel, programme, false, 0));
            AddLiveAction(label, T.Get("Settings.Watch.Schedule.Remind1"), () =>
                _ = AddScheduleAsync(channel, programme, false, 1));
            AddLiveAction(label, T.Get("Settings.Watch.Schedule.Remind5"), () =>
                _ = AddScheduleAsync(channel, programme, false, 5));
            AddLiveAction(label, T.Get("Settings.Watch.Schedule.Record"), () =>
                _ = AddScheduleAsync(channel, programme, true, ReminderSchedule.NormalizeLead(_general.GetInt("reminder_lead"))));
        }
    }

    private async Task AddScheduleAsync(GuideChannel channel, Programme programme, bool capture, int leadMinutes)
    {
        try
        {
            await _services.RecordingScheduleStore.AddAsync(new RecordingSchedule(
                0,
                channel.Id.SourceId.ToString(CultureInfo.InvariantCulture) + ":" + channel.Id.NativeId,
                channel.Name,
                programme.Title,
                programme.StartUtc.ToUnixTimeMilliseconds(),
                programme.EndUtc.ToUnixTimeMilliseconds(),
                channel.LogoUrl,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                capture,
                leadMinutes));
            SetStatus(T.Get("Settings.Watch.Schedule.Added"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private async void ClearWatchHistory()
    {
        try
        {
            if (MessageBox.Show(
                T.Get("Settings.Watch.ClearHistory.Confirm"),
                T.Get("Settings.Watch.ClearHistory.Title"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                return;
            }

            await _services.WatchHistory.ClearAsync();
            await _services.SaveGeneralSettingAsync(
                "watch_history", _services.GeneralSettings.GetBool("watch_history"));
            SetStatus(T.Get("Settings.Watch.ClearHistory.Cleared"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void AddLiveAction(string label, string action, Action onClick)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        row.Children.Add(new TextBlock
        {
            Text = label,
            Style = (Style)FindResource("SettingsRowLine"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 420,
        });
        var button = new Button
        {
            Content = action,
            Height = 30,
            Margin = new Thickness(12, 0, 0, 0),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
            Style = (Style)FindResource("BrandButton"),
        };
        button.Click += (_, _) => onClick();
        row.Children.Add(button);
        LiveSections.Children.Add(row);
    }

    private static string ClampText(string text, int min, int max, int fallback)
    {
        var value = text.Trim().TrimEnd('%');
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, min, max).ToString(CultureInfo.InvariantCulture)
            : fallback.ToString(CultureInfo.InvariantCulture);
    }

    private async Task SaveGeneralValuesAsync(params (string Key, string Value)[] values)
    {
        try
        {
            foreach (var (key, value) in values)
            {
                await _services.SaveGeneralSettingAsync(key, value);
            }

            _general = _services.GeneralSettings;
            SetStatus(T.Get("Settings.Status.Saved"));
            RenderCurrentPage();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private static IEnumerable<string> SafeListSubtitleFiles(string root)
    {
        try
        {
            return Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
                .Where(path => SubtitleExtensions.Contains(
                    System.IO.Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
                .ToList();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Content.Delete.Failed", root), ex);
            return [];
        }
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

        HideSheet();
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

        HideSheet();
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
        HideSheet();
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

        HideSheet();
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

    private static bool IsValidMac(string value) => CanonicalizeMac(value) is not null;

    private static string? CanonicalizeMac(string value)
    {
        var body = value.Trim()
            .Replace(":", string.Empty, StringComparison.Ordinal)
            .Replace("-", string.Empty, StringComparison.Ordinal)
            .Replace(".", string.Empty, StringComparison.Ordinal)
            .Replace(" ", string.Empty, StringComparison.Ordinal);
        if (body.Length != 12 || body.Any(character =>
                !(character >= '0' && character <= '9') &&
                !(character >= 'a' && character <= 'z') &&
                !(character >= 'A' && character <= 'Z')))
        {
            return null;
        }

        var pairs = Enumerable.Range(0, 6)
            .Select(index => body.Substring(index * 2, 2).ToUpperInvariant());
        return string.Join(":", pairs);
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

        var progress = StartImport(out var token);
        StalkerImportButton.IsEnabled = false;
        try
        {
            await _services.SaveEpgSettingsAsync(settings);
            SetStatus(T.Get("Main.ImportingStalker"));
            var result = await Task.Run(
                () => _services.ImportStalkerLibraryAsync(provider, progress, token));
            _settings = settings;
            SetStatus(T.Get(
                "Main.StalkerLibraryResult",
                result.Channels.Channels,
                result.Channels.Categories,
                result.Vod.Titles,
                result.Vod.Episodes));
            await LoadInfoAsync();
        }
        catch (OperationCanceledException)
        {
            SetStatus(T.Get("Settings.Status.ImportCancelled"));
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Main.StalkerImportFailed", ex.Message), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            StalkerImportButton.IsEnabled = true;
            FinishImport();
        }
    }

    private async void OnSyncEpgSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: EpgSourceRow row })
        {
            return;
        }

        HideSheet();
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
