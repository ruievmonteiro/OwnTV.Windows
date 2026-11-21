using System.Windows;
using OwnTV.Core.Ports;

namespace OwnTV.Desktop.App.Views;

public partial class SyncDevicesWindow : Window
{
    private readonly AppServices _services;

    public SyncDevicesWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async Task RefreshAsync()
    {
        var devices = await _services.ListPairedAsync();
        DeviceList.ItemsSource = devices;
    }

    private async void OnSyncNow(object sender, RoutedEventArgs e)
    {
        try
        {
            var report = await _services.RunSyncAsync();
            MessageBox.Show(
                this,
                report.Success
                    ? $"{report.AppliedChanges} alterações aplicadas · {report.Conflicts} conflitos"
                    : report.Error ?? "Falha na sincronização.",
                "Sincronização",
                MessageBoxButton.OK,
                report.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Falha na sincronização", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not PairedDevice device)
        {
            return;
        }

        var answer = MessageBox.Show(
            this,
            $"Remover '{device.Name}' e o acordo de auto-sync?",
            "Confirmar",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);

        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await _services.RemovePairedAsync(device.DeviceId);
        await RefreshAsync();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
