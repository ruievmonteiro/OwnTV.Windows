using System.Windows;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

public partial class SyncDevicesWindow : Window
{
    private readonly AppServices _services;

    private static TranslationSource T => TranslationSource.Instance;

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
                    ? T.Get("Sync.SyncResult", report.AppliedChanges, report.Conflicts)
                    : report.Error ?? T.Get("Sync.SyncFailed"),
                T.Get("Sync.SyncTitle"),
                MessageBoxButton.OK,
                report.Success ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                this,
                ex.Message,
                T.Get("Sync.SyncFailed"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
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
            T.Get("Sync.RemoveConfirm", device.Name),
            T.Get("Sync.Confirm"),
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
