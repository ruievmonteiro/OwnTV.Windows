using System.Globalization;
using System.Windows;

namespace OwnTV.Desktop.App.Views;

public partial class PairDeviceWindow : Window
{
    private readonly AppServices _services;

    public PairDeviceWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Closed += OnClosed;
    }

    private async void OnDiscover(object sender, RoutedEventArgs e)
    {
        ResultText.Text = "A procurar dispositivos na rede…";
        try
        {
            var devices = await _services.DiscoverAsync();
            if (devices.Count == 0)
            {
                ResultText.Text = "Nenhum dispositivo encontrado. Introduz o endereço manualmente.";
                return;
            }

            var first = devices[0];
            AddressBox.Text = first.Endpoint.Address;
            PortBox.Text = first.Endpoint.Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            ResultText.Text = $"Encontrado: {first.Name} · {devices.Count} dispositivo(s).";
        }
        catch (Exception ex)
        {
            ResultText.Text = $"Falha na descoberta: {ex.Message}";
        }
    }

    private async void OnPair(object sender, RoutedEventArgs e)
    {
        ResultText.Text = "A emparelhar…";
        IsEnabled = false;

        try
        {
            if (!int.TryParse(PortBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
            {
                throw new FormatException("A porta deve ser um número.");
            }

            var info = await _services.PairAsync(
                AddressBox.Text.Trim(),
                port,
                PinBox.Text.Trim(),
                AutoSyncCheck.IsChecked == true);

            ResultText.Text = $"Emparelhado com {info.Name} ({info.AppVersion}). A janela pode ser fechada.";
        }
        catch (Exception ex)
        {
            ResultText.Text = $"Falha: {ex.Message}";
        }
        finally
        {
            IsEnabled = true;
        }
    }

    private void OnShowPin(object sender, RoutedEventArgs e)
    {
        var pin = _services.BeginPairing();
        LocalPinText.Text = pin;
        ResultText.Text = "PIN ativo durante 5 minutos. Introduz este PIN no outro dispositivo.";
    }

    private void OnClosed(object? sender, System.EventArgs e) => _services.EndPairing();
}
