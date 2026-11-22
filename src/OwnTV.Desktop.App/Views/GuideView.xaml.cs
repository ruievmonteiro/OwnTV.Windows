using System.Windows;
using System.Windows.Controls;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using GuideRequest = OwnTV.Core.Ports.GuideWindow;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>EPG guide hosted inside the single main window.</summary>
public partial class GuideView : UserControl
{
    private readonly AppServices _services;
    private DateTimeOffset? _lastUpdated;
    private EpgSettings _settings = new(null, null);
    private CancellationTokenSource? _refreshCts;
    private bool _loadedOnce;

    private static TranslationSource T => TranslationSource.Instance;

    /// <summary>Raised when a catch-up programme should play inside the main window.</summary>
    public event EventHandler<(string Url, string Title)>? CatchupRequested;

    public GuideView(AppServices services)
    {
        _services = services;
        InitializeComponent();

        StatusText.Text = T.Get("Common.Ready");
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        ChannelCombo.SelectionChanged += async (_, _) => await LoadProgrammesAsync();
        T.LanguageChanged += OnLanguageChanged;
    }

    private sealed record ProgrammeItem(
        Programme Programme,
        string TimeRange,
        string Title,
        string? Description,
        string CatchupHint);

    private DateTimeOffset Day => new(
        DateTime.SpecifyKind(DayPicker.SelectedDate ?? DateTime.Today, DateTimeKind.Local));

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce)
        {
            return;
        }

        _loadedOnce = true;
        DayPicker.SelectedDate = DateTime.Today;
        var settings = await _services.EpgSettingsStore.LoadAsync();
        _settings = settings;
        PortalBox.Text = settings.PortalUrl ?? string.Empty;
        TokenBox.Text = settings.Token ?? string.Empty;
        MacBox.Text = settings.Mac ?? string.Empty;
        ChannelMapBox.Text = settings.ChannelMap ?? string.Empty;
        StreamTemplateBox.Text = settings.StreamTemplate ?? string.Empty;

        var keys = await _services.Channels.ListEpgKeysAsync();
        ChannelCombo.ItemsSource = keys;
        if (keys.Count == 0)
        {
            StatusText.Text = T.Get("Guide.NoPlaylist");
            return;
        }

        _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
        ChannelCombo.SelectedIndex = 0;
    }

    public async Task RefreshAsync()
    {
        var keys = await _services.Channels.ListEpgKeysAsync();
        ChannelCombo.ItemsSource = keys;
        _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
        if (keys.Count == 0)
        {
            StatusText.Text = T.Get("Guide.NoPlaylist");
            ProgrammeList.ItemsSource = null;
            return;
        }

        if (ChannelCombo.SelectedIndex < 0)
        {
            ChannelCombo.SelectedIndex = 0;
        }
        else
        {
            await LoadProgrammesAsync();
        }
    }

    private async void OnLoad(object sender, RoutedEventArgs e) => await LoadProgrammesAsync();

    private async Task LoadProgrammesAsync()
    {
        if (!IsLoaded)
        {
            return;
        }

        var key = ChannelCombo.SelectedItem as string;
        IReadOnlyList<string> keys = string.IsNullOrWhiteSpace(key) ? [] : new[] { key };
        var from = Day;
        var to = from.AddDays(1);
        var items = new List<ProgrammeItem>();

        try
        {
            await foreach (var programme in _services.Programmes.StreamAsync(
                               new GuideRequest(keys, from, to),
                               CancellationToken.None))
            {
                items.Add(new ProgrammeItem(
                    programme,
                    $"{programme.StartUtc.ToLocalTime():HH:mm}–{programme.EndUtc.ToLocalTime():HH:mm}",
                    programme.Title,
                    programme.Description,
                    programme.CatchupUrl is null ? string.Empty : T.Get("Guide.Catchup")));
            }

            ProgrammeList.ItemsSource = items;
            var updated = _lastUpdated is null
                ? T.Get("Guide.NeverUpdated")
                : T.Get("Guide.UpdatedAt", _lastUpdated.Value.ToLocalTime());
            var channel = key ?? T.Get("Guide.AllChannels");
            StatusText.Text = items.Count == 0
                ? T.Get("Guide.NoProgrammes", channel, from, updated)
                : T.Get("Guide.Programmes", items.Count, channel, from, updated);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to load guide", ex);
            StatusText.Text = T.Get("Guide.LoadFailed", ex.Message);
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_refreshCts is not null)
        {
            StatusText.Text = T.Get("Common.Cancelling");
            _refreshCts.Cancel();
            return;
        }

        var settings = CurrentSettings();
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

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        RefreshButton.Content = T.Get("Common.Cancel");
        var progress = new Progress<EpgFetchProgress>(value =>
            StatusText.Text = T.Get("Guide.Refreshing", value.Completed, value.Total));
        try
        {
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(Day, Day.AddDays(1), progress, cts.Token),
                cts.Token);
            _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
            await LoadProgrammesAsync();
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
            RefreshButton.Content = T.Get("Guide.Refresh");
        }
    }

    private EpgSettings CurrentSettings() => _settings with
    {
        PortalUrl = PortalBox.Text.Trim(),
        Token = TokenBox.Text.Trim(),
        ChannelMap = ChannelMapBox.Text.Trim(),
        StreamTemplate = StreamTemplateBox.Text.Trim(),
        Mac = MacBox.Text.Trim()
    };

    private async void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            await _services.SaveEpgSettingsAsync(CurrentSettings());
            StatusText.Text = T.Get("Guide.PortalSaved");
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to save portal settings", ex);
            StatusText.Text = T.Get("Guide.PortalSaveFailed", ex.Message);
        }
    }

    private async void OnImportChannels(object sender, RoutedEventArgs e)
    {
        var settings = CurrentSettings();
        if (string.IsNullOrWhiteSpace(settings.PortalUrl))
        {
            StatusText.Text = T.Get("Guide.ImportAddressRequired");
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.Mac))
        {
            StatusText.Text = T.Get("Guide.ImportMacRequired");
            return;
        }

        StatusText.Text = T.Get("Guide.Importing");
        IsEnabled = false;
        try
        {
            await _services.SaveEpgSettingsAsync(CurrentSettings());
            var result = await Task.Run(
                () => _services.ImportStalkerChannelsAsync("Stalker", CancellationToken.None));
            StatusText.Text = T.Get("Guide.Imported", result.Channels, result.Categories);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to import Stalker channels from the guide", ex);
            StatusText.Text = T.Get("Guide.ImportFailed", ex.Message);
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void OnProgrammeActivated(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (ProgrammeList.SelectedItem is not ProgrammeItem item)
        {
            return;
        }

        if (item.Programme.CatchupUrl is null)
        {
            StatusText.Text = T.Get("Guide.NoCatchup");
            return;
        }

        CatchupRequested?.Invoke(this, (item.Programme.CatchupUrl, $"{item.Title} · {item.TimeRange}"));
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(() =>
    {
        RefreshButton.Content = T.Get(_refreshCts is null ? "Guide.Refresh" : "Common.Cancel");
        if (IsLoaded)
        {
            _ = LoadProgrammesAsync();
        }
    });

    private void OnUnloaded(object sender, RoutedEventArgs e) => _refreshCts?.Cancel();
}
