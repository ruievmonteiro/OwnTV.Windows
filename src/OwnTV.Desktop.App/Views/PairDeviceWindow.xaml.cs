using System.Globalization;
using System.Windows;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

public partial class PairDeviceWindow : Window
{
    private readonly AppServices _services;
    private Action _refreshResult = null!;

    private static TranslationSource T => TranslationSource.Instance;

    public PairDeviceWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
        _refreshResult = () => ResultText.Text = T.Get("Pair.ResultInitial");
        _refreshResult();
    }

    private async void OnDiscover(object sender, RoutedEventArgs e)
    {
        SetResult(() => T.Get("Pair.Discovering"));
        try
        {
            var devices = await _services.DiscoverAsync();
            if (devices.Count == 0)
            {
                SetResult(() => T.Get("Pair.NoDevices"));
                return;
            }

            var first = devices[0];
            AddressBox.Text = first.Endpoint.Address;
            PortBox.Text = first.Endpoint.Port.ToString(CultureInfo.InvariantCulture);
            SetResult(() => T.Get("Pair.Found", first.Name, devices.Count));
        }
        catch (Exception ex)
        {
            SetResult(() => T.Get("Pair.DiscoverFailed", ex.Message));
        }
    }

    private async void OnPair(object sender, RoutedEventArgs e)
    {
        SetResult(() => T.Get("Pair.Pairing"));
        IsEnabled = false;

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
                AutoSyncCheck.IsChecked == true);

            SetResult(() => T.Get("Pair.Paired", info.Name, info.AppVersion));
        }
        catch (Exception ex)
        {
            SetResult(() => T.Get("Pair.PairFailed", ex.Message));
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
        SetResult(() => T.Get("Pair.PinActive"));
    }

    private void SetResult(Func<string> message)
    {
        _refreshResult = () => ResultText.Text = message();
        _refreshResult();
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => _refreshResult();

    private void OnClosed(object? sender, System.EventArgs e) => T.LanguageChanged -= OnLanguageChanged;
}
