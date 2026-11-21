using System.Windows;
using OwnTV.Core.Ports;
using OwnTV.Core.Updates;

namespace OwnTV.Desktop.App.Views;

/// <summary>Checks GitHub Releases and offers download, page and skip actions.</summary>
public partial class UpdateWindow : Window
{
    private readonly AppServices _services;
    private UpdateInfo? _info;
    private bool _ready;

    public UpdateWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        CurrentVersionText.Text = _services.CurrentVersion;
        PageButton.IsEnabled = true;
        AutoCheckBox.Visibility = UpdateDistribution.UpdatesEnabled
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (!UpdateDistribution.UpdatesEnabled)
        {
            StatusText.Text = "As atualizações automáticas não estão disponíveis nesta instalação privada.";
            LatestVersionText.Text = "—";
            NotesBox.Text = "Abre a página de releases no GitHub para ver as versões e transferir o ZIP portátil.";
            return;
        }

        AutoCheckBox.IsChecked = _services.UpdateSettings.AutoCheckEnabled;
        _ready = true;
        Loaded += async (_, _) => await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        StatusText.Text = "A verificar atualizações…";
        try
        {
            _info = await Task.Run(() => _services.GetLatestReleaseAsync()).ConfigureAwait(true);
            if (_info is null)
            {
                StatusText.Text = "Ainda não há versões publicadas neste repositório.";
                return;
            }

            LatestVersionText.Text = _info.Version;
            NotesBox.Text = string.IsNullOrWhiteSpace(_info.Notes)
                ? "Sem notas de versão."
                : _info.Notes;

            if (!_services.IsUpdateAvailable(_info))
            {
                StatusText.Text = string.Equals(
                    UpdateVersion.Normalize(_info.Version),
                    _services.UpdateSettings.SkippedVersion,
                    StringComparison.OrdinalIgnoreCase)
                    ? $"Versão {_info.Version} ignorada. Estás na {_services.CurrentVersion}."
                    : $"Já tens a versão mais recente ({_services.CurrentVersion}).";
                return;
            }

            StatusText.Text = $"Nova versão disponível: {_info.Version}.";
            DownloadButton.IsEnabled = _info.Assets.Count > 0;
            PageButton.IsEnabled = !string.IsNullOrWhiteSpace(_info.PageUrl);
            SkipButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao verificar atualizações", ex);
            StatusText.Text = $"Falha ao verificar atualizações: {ex.Message}";
        }
    }

    private async void OnDownload(object sender, RoutedEventArgs e)
    {
        if (_info is null)
        {
            return;
        }

        DownloadButton.IsEnabled = false;
        DownloadProgress.Visibility = Visibility.Visible;
        var progress = new Progress<double>(value =>
            Dispatcher.Invoke(() => DownloadProgress.Value = value * 100));

        try
        {
            var path = await Task.Run(() => _services.DownloadUpdateAsync(_info, progress)).ConfigureAwait(true);
            StatusText.Text = $"Transferido para {path}.";
            AppServices.OpenFile(path);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao transferir atualização", ex);
            StatusText.Text = $"Falha ao transferir: {ex.Message}";
        }
        finally
        {
            DownloadProgress.Visibility = Visibility.Collapsed;
            DownloadButton.IsEnabled = true;
        }
    }

    private void OnOpenPage(object sender, RoutedEventArgs e)
    {
        var url = string.IsNullOrWhiteSpace(_info?.PageUrl)
            ? UpdateDistribution.ReleasesPageUrl
            : _info!.PageUrl;

        try
        {
            AppServices.OpenFile(url);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao abrir página da versão", ex);
            StatusText.Text = $"Falha ao abrir a página: {ex.Message}";
        }
    }

    private async void OnSkip(object sender, RoutedEventArgs e)
    {
        if (_info is null)
        {
            return;
        }

        try
        {
            await _services.SkipVersionAsync(_info.Version);
            Close();
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao ignorar versão", ex);
            StatusText.Text = $"Falha ao ignorar versão: {ex.Message}";
        }
    }

    private async void OnAutoCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!_ready)
        {
            return;
        }

        try
        {
            await _services.SetAutoCheckAsync(AutoCheckBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Falha ao guardar preferência de atualizações", ex);
            StatusText.Text = $"Falha ao guardar preferência: {ex.Message}";
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
