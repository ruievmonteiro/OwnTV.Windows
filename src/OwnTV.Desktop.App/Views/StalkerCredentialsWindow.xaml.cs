using System.Windows;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Modal dialog shown before importing Stalker channels. Collects the portal URL,
/// MAC and optional token/map/template, then saves them for the rest of the app.
/// </summary>
public partial class StalkerCredentialsWindow : Window
{
    private readonly AppServices _services;
    private readonly EpgSettings _settings;

    public bool ClearChannels => ClearChannelsBox.IsChecked == true;

    public string PortalUrl => PortalBox.Text.Trim();

    public string ProviderName => ProviderBox.Text.Trim();

    public StalkerCredentialsWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        var settings = services.EpgSettingsStore.LoadAsync().GetAwaiter().GetResult();
        _settings = settings;
        PortalBox.Text = settings.PortalUrl ?? string.Empty;
        MacBox.Text = settings.Mac ?? string.Empty;
        TokenBox.Text = settings.Token ?? string.Empty;
        ChannelMapBox.Text = settings.ChannelMap ?? string.Empty;
        StreamTemplateBox.Text = settings.StreamTemplate ?? string.Empty;
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        var portal = PortalUrl;
        var mac = MacBox.Text.Trim();
        if (portal.Length == 0)
        {
            ShowError("Indica o endereço do portal Stalker.");
            return;
        }

        if (mac.Length == 0)
        {
            ShowError("Indica o MAC do portal Stalker.");
            return;
        }

        if (ClearChannels &&
            MessageBox.Show(
                this,
                "Vais apagar todos os canais, categorias e fontes atuais antes da importação. Continuar?",
                "Limpar canais existentes",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            return;
        }

        var settings = _settings with
        {
            PortalUrl = portal,
            Token = TokenBox.Text.Trim(),
            ChannelMap = ChannelMapBox.Text.Trim(),
            StreamTemplate = StreamTemplateBox.Text.Trim(),
            Mac = mac
        };

        IsEnabled = false;
        try
        {
            await _services.SaveEpgSettingsAsync(settings);
            DialogResult = true;
        }
        catch (Exception ex)
        {
            ShowError(ex.Message);
            IsEnabled = true;
        }
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
