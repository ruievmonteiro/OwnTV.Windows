using System.Windows;
using OwnTV.Core.Ports;
using OwnTV.Core.Updates;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

/// <summary>Checks GitHub Releases and offers download, page and skip actions.</summary>
public partial class UpdateWindow : Window
{
    private readonly AppServices _services;
    private UpdateInfo? _info;
    private bool _ready;
    private bool _disabled;
    private Func<string> _status = null!;

    private static TranslationSource T => TranslationSource.Instance;

    public UpdateWindow(AppServices services)
    {
        _services = services;
        InitializeComponent();
        CurrentVersionText.Text = _services.CurrentVersion;
        PageButton.IsEnabled = true;

        if (UpdateDistribution.UpdatesEnabled)
        {
            AutoCheckBox.IsChecked = _services.UpdateSettings.AutoCheckEnabled;
            _ready = true;
            SetStatus(() => T.Get("Update.Checking"));
            Loaded += async (_, _) => await RefreshAsync();
        }
        else
        {
            _disabled = true;
            AutoCheckBox.Visibility = Visibility.Collapsed;
            LatestVersionText.Text = "—";
            NotesBox.Text = T.Get("Update.NoReleasesHint");
            SetStatus(() => T.Get("Update.Disabled"));
        }

        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
    }

    private void SetStatus(Func<string> message)
    {
        _status = message;
        StatusText.Text = message();
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        StatusText.Text = _status();
        if (_disabled)
        {
            NotesBox.Text = T.Get("Update.NoReleasesHint");
        }
    }

    private void OnClosed(object? sender, EventArgs e) => T.LanguageChanged -= OnLanguageChanged;

    private async Task RefreshAsync()
    {
        SetStatus(() => T.Get("Update.Checking"));
        try
        {
            _info = await Task.Run(() => _services.GetLatestReleaseAsync()).ConfigureAwait(true);
            if (_info is null)
            {
                SetStatus(() => T.Get("Update.NoPublished"));
                return;
            }

            LatestVersionText.Text = _info.Version;
            NotesBox.Text = string.IsNullOrWhiteSpace(_info.Notes)
                ? T.Get("Update.NoNotes")
                : _info.Notes;

            if (!_services.IsUpdateAvailable(_info))
            {
                var skipped = string.Equals(
                    UpdateVersion.Normalize(_info.Version),
                    _services.UpdateSettings.SkippedVersion,
                    StringComparison.OrdinalIgnoreCase);
                SetStatus(skipped
                    ? () => T.Get("Update.Skipped", _info!.Version, _services.CurrentVersion)
                    : () => T.Get("Update.UpToDate", _services.CurrentVersion));
                return;
            }

            SetStatus(() => T.Get("Update.NewVersion", _info!.Version));
            DownloadButton.IsEnabled = _info.Assets.Count > 0;
            PageButton.IsEnabled = !string.IsNullOrWhiteSpace(_info.PageUrl);
            SkipButton.IsEnabled = true;
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to check for updates", ex);
            SetStatus(() => T.Get("Update.CheckFailed", ex.Message));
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
            SetStatus(() => T.Get("Update.Downloaded", path));
            AppServices.OpenFile(path);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Failed to download update", ex);
            SetStatus(() => T.Get("Update.DownloadFailed", ex.Message));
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
            AppLogger.Log("Failed to open the release page", ex);
            SetStatus(() => T.Get("Update.PageFailed", ex.Message));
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
            AppLogger.Log("Failed to skip version", ex);
            SetStatus(() => T.Get("Update.SkipFailed", ex.Message));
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
            AppLogger.Log("Failed to save update preference", ex);
            SetStatus(() => T.Get("Update.PrefFailed", ex.Message));
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
