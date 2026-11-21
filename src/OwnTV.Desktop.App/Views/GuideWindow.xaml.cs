using System.Windows;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using GuideRequest = OwnTV.Core.Ports.GuideWindow;

namespace OwnTV.Desktop.App.Views;

public partial class GuideWindow : Window
{
    private readonly AppServices _services;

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
        PortalBox.Text = settings.PortalUrl ?? string.Empty;
        TokenBox.Text = settings.Token ?? string.Empty;
        MacBox.Text = settings.Mac ?? string.Empty;
        ChannelMapBox.Text = settings.ChannelMap ?? string.Empty;
        StreamTemplateBox.Text = settings.StreamTemplate ?? string.Empty;

        var keys = await _services.Channels.ListEpgKeysAsync();
        ChannelCombo.ItemsSource = keys;
        if (keys.Count > 0)
        {
            ChannelCombo.SelectedIndex = 0;
        }
        else
        {
            StatusText.Text = "Importa uma playlist com tvg-id para ver a programação.";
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
                    programme.CatchupUrl is null ? string.Empty : "catch-up"));
            }

            ProgrammeList.ItemsSource = items;
            StatusText.Text = $"{items.Count} programa(s) · {key ?? "todos os canais"} · {from:dd/MM/yyyy}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Falha ao carregar guia: {ex.Message}";
        }
    }

    private async void OnRefresh(object sender, RoutedEventArgs e)
    {
        StatusText.Text = "A atualizar do Stalker…";
        IsEnabled = false;
        try
        {
            var result = await Task.Run(
                () => _services.RefreshEpgAsync(Day, Day.AddDays(1), CancellationToken.None));
            await LoadProgrammesAsync();
            StatusText.Text = $"Atualizado: {result.Programmes} programa(s) de {result.Channels} canal(is).";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Falha na atualização: {ex.Message}";
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private EpgSettings CurrentSettings() => new(
        PortalBox.Text.Trim(),
        TokenBox.Text.Trim(),
        ChannelMapBox.Text.Trim(),
        StreamTemplateBox.Text.Trim(),
        MacBox.Text.Trim());

    private async void OnSaveSettings(object sender, RoutedEventArgs e)
    {
        try
        {
            await _services.SaveEpgSettingsAsync(CurrentSettings());
            StatusText.Text = "Configuração do portal guardada.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Falha ao guardar configuração: {ex.Message}";
        }
    }

    private async void OnImportChannels(object sender, RoutedEventArgs e)
    {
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

        new PlayerWindow(item.Programme.CatchupUrl, $"{item.Title} · {item.TimeRange}")
        {
            Owner = this
        }.Show();
    }
}
