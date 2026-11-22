using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using TextBlock = System.Windows.Controls.TextBlock;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Application preferences hosted inside the single main window.</summary>
public partial class SettingsView : UserControl
{
    private readonly AppServices _services;
    private readonly List<SourceRow> _sourceRows = [];
    private EpgSettings _settings = new(null, null);
    private OverlayPreferences _overlay = OverlayPreferences.Default;
    private UiPreferences _ui = UiPreferences.Default;
    private CancellationTokenSource? _refreshCts;
    private bool _loadedOnce;

    private static TranslationSource T => TranslationSource.Instance;

    private sealed record SourceRow(long Id, string Name);

    public SettingsView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += OnLoaded;
        T.LanguageChanged += OnLanguageChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        LanguageCombo.SelectedValue = _services.Language.Culture;
        _ui = _services.UiPreferences;
        UiScaleSlider.Value = _ui.ScalePercent;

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
        UiScaleText.Text = T.Get("Settings.App.UiScaleValue", _ui.ScalePercent);
    }

    private bool TryGetSettings(out EpgSettings settings)
    {
        settings = _settings;
        if (!int.TryParse(RefreshHoursBox.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var hours) ||
            hours is < 1 or > 720)
        {
            EpgStatusText.Text = T.Get("Settings.Status.RefreshHoursInvalid");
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
            OverlayStatusText.Text = T.Get(
                "Settings.Status.ClockSizeInvalid",
                OverlayPreferences.MinClockFontSize,
                OverlayPreferences.MaxClockFontSize);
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
            SourceStatusText.Text = T.Get("Settings.Sources.InvalidRegex");
            return false;
        }

        return true;
    }

    private void SetStatus(string text)
    {
        EpgStatusText.Text = text;
        OverlayStatusText.Text = text;
        SourceStatusText.Text = text;
    }

    private async Task LoadSourcesAsync()
    {
        var sources = await _services.Sources.ListAsync(CancellationToken.None);
        _sourceRows.Clear();
        SourceRows.Children.Clear();
        if (sources.Count == 0)
        {
            SourceRows.Children.Add(new TextBlock
            {
                Text = T.Get("Settings.Sources.NoSources"),
                Foreground = FindResource("MutedTextBrush") as Brush
            });
            return;
        }

        foreach (var source in sources)
        {
            var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            var header = new DockPanel();
            var resync = new Button
            {
                Content = T.Get("Settings.Sources.Resync"),
                Width = 140,
                Height = 30,
                Margin = new Thickness(8, 0, 0, 0),
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };
            DockPanel.SetDock(resync, Dock.Right);
            header.Children.Add(resync);

            var row = new SourceRow(source.Id, source.Name);
            resync.Tag = row;
            resync.Click += OnResyncSource;
            header.Children.Add(new TextBlock
            {
                Text = $"{source.Name} ({source.Kind})",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            });

            panel.Children.Add(header);
            SourceRows.Children.Add(panel);
            _sourceRows.Add(row);
        }
    }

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
        RegexResultText.Text = regex is null
            ? T.Get("Settings.Sources.Visible", categories.Count)
            : T.Get("Settings.Sources.Matches", categories.Count(category => CategoryNameFilter.IsMatch(category.Name, regex)));
    }

    private async void OnResyncSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: SourceRow row })
        {
            return;
        }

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

        SetStatus(T.Get("Settings.Sources.Resyncing", row.Name));
        _services.ReportProgress(T.Get("Progress.Resync"), row.Name);
        try
        {
            var result = await Task.Run(() => _services.ResyncSourceAsync(row.Id, CancellationToken.None));
            SetStatus(T.Get("Settings.Sources.ResyncDone", result.Channels, result.Categories));
            await LoadSourcesAsync();
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Sources.ResyncFailed"), ex);
            SetStatus(ex.Message);
        }
        finally
        {
            _services.ClearProgress();
        }
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!TryGetSettings(out var settings) ||
            !TryGetOverlayPreferences(out var overlay) ||
            !TryGetSourceFilters(out var regex, out var showHidden))
        {
            return;
        }

        var ui = new UiPreferences((int)UiScaleSlider.Value);
        try
        {
            await _services.SaveLanguageAsync(LanguageCombo.SelectedValue as string ?? AppLanguages.Portuguese);
            await _services.SaveEpgSettingsAsync(settings);
            await _services.SaveOverlaySettingsAsync(overlay);
            await _services.SaveUiPreferencesAsync(ui);
            await _services.SaveSourceFiltersAsync(regex, showHidden);
            _settings = settings;
            _overlay = overlay;
            _ui = ui;
            SetStatus(T.Get("Settings.Status.Saved"));
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Status.SaveFailed"), ex);
            SetStatus(ex.Message);
        }
    }

    private void OnUiScaleChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (UiScaleText is not null)
        {
            UiScaleText.Text = T.Get("Settings.App.UiScaleValue", (int)e.NewValue);
        }
    }

    private async void OnRefreshEpg(object sender, RoutedEventArgs e)
    {
        if (_refreshCts is not null)
        {
            EpgStatusText.Text = T.Get("Common.Cancelling");
            _refreshCts.Cancel();
            return;
        }

        if (!TryGetSettings(out var settings))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.PortalUrl) || string.IsNullOrWhiteSpace(settings.Mac))
        {
            EpgStatusText.Text = T.Get("Settings.Epg.NoPortal");
            return;
        }

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        RefreshEpgButton.Content = T.Get("Common.Cancel");
        var progress = new Progress<EpgFetchProgress>(value =>
            EpgStatusText.Text = T.Get("Settings.Epg.Refreshing", value.Completed, value.Total));
        try
        {
            await _services.SaveEpgSettingsAsync(settings, cts.Token);
            _settings = settings;
            var now = DateTimeOffset.UtcNow;
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(now, now.AddDays(2), progress, cts.Token),
                cts.Token);
            await LoadInfoAsync();
            EpgStatusText.Text = T.Get("Settings.Epg.Updated", result.Programmes, result.Channels);
        }
        catch (OperationCanceledException)
        {
            EpgStatusText.Text = T.Get("Settings.Epg.Cancelled");
        }
        catch (Exception ex)
        {
            AppLogger.Log(T.Get("Settings.Epg.Failed"), ex);
            EpgStatusText.Text = ex.Message;
        }
        finally
        {
            _refreshCts = null;
            RefreshEpgButton.ClearValue(Button.ContentProperty);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        RefreshEpgButton.Content = T.Get(_refreshCts is null ? "Settings.RefreshEpg" : "Common.Cancel");
        if (IsLoaded)
        {
            UiScaleText.Text = T.Get("Settings.App.UiScaleValue", (int)UiScaleSlider.Value);
            _ = LoadInfoAsync();
            _ = LoadSourcesAsync();
        }
    });

    private void OnOpenReleases(object sender, RoutedEventArgs e) =>
        AppServices.OpenFile(UpdateDistribution.ReleasesPageUrl);
}
