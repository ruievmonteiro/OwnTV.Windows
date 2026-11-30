using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using OwnTV.Sync.Local;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ListBox = System.Windows.Controls.ListBox;
using TextBlock = System.Windows.Controls.TextBlock;
using TextBox = System.Windows.Controls.TextBox;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// The Local sync leaf under More. It exposes the pairing, discovery, device list, manual sync and
/// background auto-sync operations the shell already had in its top-bar menu, in one place.
/// </summary>
public partial class LocalSyncView : UserControl
{
    private readonly AppServices _services;
    private bool _busy;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler? BackRequested;

    public LocalSyncView(AppServices services)
    {
        _services = services;
        InitializeComponent();
        PortBox.Text = _services.SyncServer.Port.ToString(CultureInfo.InvariantCulture);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        T.LanguageChanged += OnLanguageChanged;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e) => await RefreshAsync();

    public async Task RefreshAsync()
    {
        try
        {
            DeviceList.ItemsSource = await _services.ListPairedAsync().ConfigureAwait(true);
            AutoSyncCheck.IsChecked = _services.Preferences.AutoSyncEnabled;
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    /// <summary>Closes the pairing window when the leaf is left, as the mobile app does.</summary>
    public void StopHosting()
    {
        if (HostingCheck.IsChecked != true)
        {
            return;
        }

        HostingCheck.IsChecked = false;
        _services.EndPairing();
        LocalPinText.Visibility = Visibility.Collapsed;
    }

    private void OnBack(object sender, RoutedEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);

    private void OnHostingChanged(object sender, RoutedEventArgs e)
    {
        if (HostingCheck.IsChecked == true)
        {
            var pin = _services.BeginPairing();
            LocalPinText.Text = T.Get("More.SyncPin") + ": " + pin;
            LocalPinText.Visibility = Visibility.Visible;
            StatusText.Text = T.Get("Pair.PinActive");
        }
        else
        {
            _services.EndPairing();
            LocalPinText.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnDiscover(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        StatusText.Text = T.Get("Pair.Discovering");
        try
        {
            var devices = await _services.DiscoverAsync().ConfigureAwait(true);
            if (devices.Count == 0)
            {
                StatusText.Text = T.Get("Pair.NoDevices");
                return;
            }

            var first = devices[0];
            AddressBox.Text = first.Endpoint.Address;
            PortBox.Text = first.Endpoint.Port.ToString(CultureInfo.InvariantCulture);
            StatusText.Text = T.Get("Pair.Found", first.Name, devices.Count);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Pair.DiscoverFailed", ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnPair(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        StatusText.Text = T.Get("Pair.Pairing");
        try
        {
            if (!int.TryParse(PortBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var port))
            {
                throw new FormatException(T.Get("Pair.PortInvalid"));
            }

            var info = await _services.PairAsync(
                AddressBox.Text.Trim(),
                port,
                PinBox.Text.Trim(),
                PairAutoSyncCheck.IsChecked == true).ConfigureAwait(true);

            StatusText.Text = T.Get("Pair.Paired", info.Name, info.AppVersion);
            StopHosting();
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Pair.PairFailed", ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnAutoSyncChanged(object sender, RoutedEventArgs e)
    {
        try
        {
            var enabled = await _services.SetAutoSyncAsync(AutoSyncCheck.IsChecked == true).ConfigureAwait(true);
            AutoSyncCheck.IsChecked = enabled;
            StatusText.Text = T.Get(enabled ? "Main.AutoSyncOn" : "Main.AutoSyncOff");
        }
        catch (Exception ex)
        {
            AutoSyncCheck.IsChecked = !AutoSyncCheck.IsChecked;
            StatusText.Text = T.Get("Main.AutoSyncFailed", ex.Message);
        }
    }

    private async void OnSyncNow(object sender, RoutedEventArgs e)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        StatusText.Text = T.Get("Main.Syncing");
        try
        {
            var previews = await _services.PreviewSyncAsync().ConfigureAwait(true);
            var failed = previews.FirstOrDefault(preview => !preview.Success);
            if (failed is not null)
            {
                StatusText.Text = T.Get("Preview.SyncFailed", failed.Error ?? T.Get("Common.UnknownError"));
                return;
            }

            var total = previews.Sum(preview => preview.Preview.Total);
            if (total > 0)
            {
                var confirm = MessageBox.Show(
                    T.Get(
                        "Preview.SyncDetail",
                        previews.Count,
                        previews.Sum(preview => preview.Preview.TakeLocal),
                        previews.Sum(preview => preview.Preview.AddRemote),
                        previews.Sum(preview => preview.Preview.Remove),
                        previews.Sum(preview => preview.Preview.Conflicts)),
                    T.Get("Preview.SyncTitle"),
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    StatusText.Text = T.Get("Main.SyncCancelled");
                    return;
                }
            }

            var report = await _services.RunSyncAsync().ConfigureAwait(true);
            StatusText.Text = report.Success
                ? T.Get("Main.SyncResult", report.AppliedChanges, report.Conflicts)
                : report.Error ?? T.Get("Sync.SyncFailed");
        }
        catch (Exception ex)
        {
            StatusText.Text = T.Get("Main.SyncFailed", ex.Message);
        }
        finally
        {
            _busy = false;
        }
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        if (DeviceList.SelectedItem is not PairedDevice device || _busy)
        {
            return;
        }

        var answer = MessageBox.Show(
            T.Get("Sync.RemoveConfirm", device.Name),
            T.Get("Sync.Confirm"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _busy = true;
        try
        {
            await _services.RemovePairedAsync(device.DeviceId).ConfigureAwait(true);
            await RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
        finally
        {
            _busy = false;
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => _ = RefreshAsync();

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        T.LanguageChanged -= OnLanguageChanged;
        Unloaded -= OnUnloaded;
        StopHosting();
    }
}
