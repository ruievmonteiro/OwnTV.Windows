using System.ComponentModel;
using System.Windows;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using GuideRequest = OwnTV.Core.Ports.GuideWindow;

namespace OwnTV.Desktop.App.Views;

public partial class GuideWindow : Window
{
    private readonly AppServices _services;
    private DateTimeOffset? _lastUpdated;
    private EpgSettings _settings = new(null, null);
    private CancellationTokenSource? _refreshCts;

    public GuideWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += OnLoaded;
        ChannelCombo.SelectionChanged += async (_, _) => await LoadProgrammesAsync();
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
            StatusText.Text = "Importa uma playlist com tvg-id para ver a programação.";
            return;
        }

        _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
        ChannelCombo.SelectedIndex = 0;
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
                    programme.CatchupUrl is null ? string.Empty : "catch-up"));
            }

            ProgrammeList.ItemsSource = items;
            var updated = _lastUpdated is null
                ? "guia ainda não atualizado"
                : $"guia atualizado a {_lastUpdated.Value.ToLocalTime():dd/MM HH:mm}";
            StatusText.Text = items.Count == 0
                ? $"Sem programas para {key ?? "todos os canais"} a {from:dd/MM/yyyy} · {updated}."
                : $"{items.Count} programa(s) · {key ?? "todos os canais"} · {from:dd/MM/yyyy} · {updated}.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao carregar guia", ex);
            StatusText.Text = $"Falha ao carregar guia: {ex.Message}";
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        if (_refreshCts is not null)
        {
            StatusText.Text = "A cancelar…";
            _refreshCts.Cancel();
            return;
        }

        var settings = CurrentSettings();
        if (string.IsNullOrWhiteSpace(settings.PortalUrl))
        {
            StatusText.Text = "Indica o endereço do portal Stalker na configuração antes de atualizar.";
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.Mac))
        {
            StatusText.Text = "Indica o MAC do portal Stalker na configuração antes de atualizar.";
            return;
        }

        using var cts = new CancellationTokenSource();
        _refreshCts = cts;
        RefreshButton.Content = "Cancelar";
        var progress = new Progress<EpgFetchProgress>(value =>
            StatusText.Text = $"A atualizar do Stalker… {value.Completed:N0}/{value.Total:N0}");
        try
        {
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(Day, Day.AddDays(1), progress, cts.Token),
                cts.Token);
            _lastUpdated = await _services.EpgStore.LastUpdatedAsync();
            await LoadProgrammesAsync();
            StatusText.Text = $"Atualizado: {result.Programmes} programa(s) de {result.Channels} canal(is).";
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Atualização cancelada.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao atualizar EPG", ex);
            StatusText.Text = $"Falha na atualização: {ex.Message}";
        }
        finally
        {
            _refreshCts = null;
            RefreshButton.Content = "Atualizar do Stalker";
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _refreshCts?.Cancel();
        base.OnClosing(e);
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
            StatusText.Text = "Configuração do portal guardada.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao guardar configuração do portal", ex);
            StatusText.Text = $"Falha ao guardar configuração: {ex.Message}";
        }
    }

    private async void OnImportChannels(object sender, RoutedEventArgs e)
    {
        var settings = CurrentSettings();
        if (string.IsNullOrWhiteSpace(settings.PortalUrl))
        {
            StatusText.Text = "Indica o endereço do portal Stalker na configuração antes de importar.";
            return;
        }

        if (string.IsNullOrWhiteSpace(settings.Mac))
        {
            StatusText.Text = "Indica o MAC do portal Stalker na configuração antes de importar.";
            return;
        }

        StatusText.Text = "A importar canais do Stalker…";
        IsEnabled = false;
        try
        {
            await _services.SaveEpgSettingsAsync(CurrentSettings());
            var result = await Task.Run(
                () => _services.ImportStalkerChannelsAsync("Stalker", CancellationToken.None));
            StatusText.Text =
                $"Importados {result.Channels} canais e {result.Categories} categorias do Stalker.";
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao importar canais do Stalker a partir do guia", ex);
            StatusText.Text = $"Falha ao importar canais: {ex.Message}";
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
            StatusText.Text = "Este programa não tem URL de catch-up.";
            return;
        }

        var player = new PlayerWindow(
            item.Programme.CatchupUrl,
            $"{item.Title} · {item.TimeRange}",
            _services.OverlaySettings)
        {
            Owner = this
        };
        player.ShowForeground();
    }
}
