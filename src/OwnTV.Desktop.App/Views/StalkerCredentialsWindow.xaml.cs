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

    public StalkerCredentialsWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();

        var settings = services.EpgSettingsStore.LoadAsync().GetAwaiter().GetResult();
        PortalBox.Text = settings.PortalUrl ?? string.Empty;
        MacBox.Text = settings.Mac ?? string.Empty;
        TokenBox.Text = settings.Token ?? string.Empty;
        ChannelMapBox.Text = settings.ChannelMap ?? string.Empty;
        StreamTemplateBox.Text = settings.StreamTemplate ?? string.Empty;
    }

    private async void OnImport(object sender, RoutedEventArgs e)
    {
        ErrorText.Visibility = Visibility.Collapsed;

        var portal = PortalBox.Text.Trim();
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

        var settings = new EpgSettings(
            portal,
            TokenBox.Text.Trim(),
            ChannelMapBox.Text.Trim(),
            StreamTemplateBox.Text.Trim(),
            mac);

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
