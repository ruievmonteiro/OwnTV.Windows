using System.Windows;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Modal dialog shown before importing Stalker channels. Collects the portal URL,
/// MAC and optional token/map/template, then saves them for the rest of the app.
/// </summary>
public partial class StalkerCredentialsWindow : Window
{
    private readonly AppServices _services;
    private readonly EpgSettings _settings;

    private static TranslationSource T => TranslationSource.Instance;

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
            ShowError(T.Get("Stalker.AddressRequired"));
            return;
        }

        if (mac.Length == 0)
        {
            ShowError(T.Get("Stalker.MacRequired"));
            return;
        }

        if (ClearChannels &&
            MessageBox.Show(
                this,
                T.Get("Stalker.ClearConfirm"),
                T.Get("Stalker.ClearTitle"),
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
