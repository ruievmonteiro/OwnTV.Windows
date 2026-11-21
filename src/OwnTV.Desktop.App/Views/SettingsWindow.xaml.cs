using System.ComponentModel;
using System.Globalization;
using System.Windows;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App.Views;

/// <summary>Application preferences: Stalker connection, EPG cadence and read-only diagnostics.</summary>
public partial class SettingsWindow : Window
{
    private readonly AppServices _services;
    private EpgSettings _settings = new(null, null);
    private OverlayPreferences _overlay = OverlayPreferences.Default;
    private CancellationTokenSource? _refreshCts;

    public SettingsWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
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

        await LoadInfoAsync();
    }

    private async Task LoadInfoAsync()
    {
        var counts = await _services.Stats.GetCountsAsync(CancellationToken.None);
        var last = await _services.EpgStore.LastUpdatedAsync();
        var preferences = _services.Preferences;

        VersionText.Text = _services.CurrentVersion;
        DataModeText.Text = AppPaths.IsPortable ? "Portátil (pasta data)" : "Instalado (%LOCALAPPDATA%)";
        DataPathText.Text = AppPaths.DataRoot;
        LogosPathText.Text = AppPaths.LogosRoot;
        CatalogText.Text =
            $"{counts.Channels:N0} canais · {counts.Categories:N0} categorias · {counts.Sources:N0} fontes";
        EpgLastText.Text = last is null
            ? "Guia ainda não atualizado."
            : $"Última atualização do guia: {last.Value.ToLocalTime():dd/MM/yyyy HH:mm}";
        SyncText.Text =
            $"Auto-sync: {(preferences.AutoSyncEnabled ? "ativado" : "desativado")} · porta {preferences.Port} · intervalo {preferences.GapMs / 60_000} min";

        UpdateModeText.Text = UpdateDistribution.UpdatesEnabled
            ? "Verificações automáticas disponíveis."
            : "Atualizações automáticas desativadas nesta compilação (repositório privado). Use a página de versões.";
        UpdateVersionText.Text = _services.CurrentVersion;
        var checkedAt = _services.UpdateSettings.LastCheckUtcMs;
        UpdateLastText.Text = checkedAt > 0
            ? $"Última verificação: {DateTimeOffset.FromUnixTimeMilliseconds(checkedAt).ToLocalTime():dd/MM/yyyy HH:mm}"
            : "Ainda não foi verificada.";
    }

    private bool TryGetSettings(out EpgSettings settings)
    {
        settings = _settings;
        if (!int.TryParse(RefreshHoursBox.Text.Trim(), NumberStyles.Integer,
                CultureInfo.InvariantCulture, out var hours) ||
            hours is < 1 or > 720)
        {
            EpgStatusText.Text = "Indica o intervalo em horas com um número inteiro entre 1 e 720.";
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
            OverlayStatusText.Text =
                $"Indica o tamanho da fonte com um número inteiro entre {OverlayPreferences.MinClockFontSize} e {OverlayPreferences.MaxClockFontSize}.";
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

    private void SetStatus(string text)
    {
        EpgStatusText.Text = text;
        OverlayStatusText.Text = text;
    }

    private async void OnSave(object sender, RoutedEventArgs e)
    {
        if (!TryGetSettings(out var settings) || !TryGetOverlayPreferences(out var overlay))
        {
            return;
        }

        try
        {
            await _services.SaveEpgSettingsAsync(settings);
            await _services.SaveOverlaySettingsAsync(overlay);
            _settings = settings;
            _overlay = overlay;
            SetStatus("Configuração guardada.");
            await LoadInfoAsync();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao guardar configurações", ex);
            SetStatus(ex.Message);
        }
    }

    private async void OnRefreshEpg(object sender, RoutedEventArgs e)
    {
        if (_refreshCts is not null)
        {
            EpgStatusText.Text = "A cancelar…";
            _refreshCts.Cancel();
            return;
        }

        if (!TryGetSettings(out var settings))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.PortalUrl) || string.IsNullOrWhiteSpace(settings.Mac))
        {
            EpgStatusText.Text = "Indica o endereço e o MAC do portal antes de atualizar.";
            return;
        }

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        RefreshEpgButton.Content = "Cancelar";
        var progress = new Progress<EpgFetchProgress>(value =>
            EpgStatusText.Text = $"A atualizar do Stalker… {value.Completed:N0}/{value.Total:N0}");
        try
        {
            await _services.SaveEpgSettingsAsync(settings, cts.Token);
            _settings = settings;
            var now = DateTimeOffset.UtcNow;
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(now, now.AddDays(2), progress, cts.Token),
                cts.Token);
            await LoadInfoAsync();
            EpgStatusText.Text = $"Atualizado: {result.Programmes} programa(s) de {result.Channels} canal(is).";
        }
        catch (OperationCanceledException)
        {
            EpgStatusText.Text = "Atualização cancelada.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao atualizar EPG a partir das configurações", ex);
            EpgStatusText.Text = ex.Message;
        }
        finally
        {
            _refreshCts = null;
            RefreshEpgButton.Content = "Atualizar EPG agora";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _refreshCts?.Cancel();
        base.OnClosing(e);
    }

    private void OnOpenReleases(object sender, RoutedEventArgs e) =>
        AppServices.OpenFile(UpdateDistribution.ReleasesPageUrl);

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
