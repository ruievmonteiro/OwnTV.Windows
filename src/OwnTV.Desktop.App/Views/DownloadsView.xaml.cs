using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using OwnTV.Application.Ports;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;
using Button = System.Windows.Controls.Button;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>Local copy queue with pause, resume, play and delete actions.</summary>
public sealed partial class DownloadsView : UserControl
{
    private sealed class DownloadRow
    {
        public DownloadRow(VodDownload item, string state, string action, double percent, int order)
        {
            Item = item;
            StateText = state;
            ActionText = action;
            Percent = percent;
            Order = order.ToString(CultureInfo.CurrentCulture);
            SizeText = item.BytesTotal is { } total && total > 0
                ? string.Format(
                    CultureInfo.CurrentCulture,
                    "{0} / {1} MB",
                    item.BytesDone / 1048576.0,
                    total / 1048576.0)
                : string.Format(CultureInfo.CurrentCulture, "{0} MB", item.BytesDone / 1048576.0);
        }

        public VodDownload Item { get; }
        public string StateText { get; }
        public string ActionText { get; }
        public double Percent { get; }
        public string SizeText { get; }
        public string Order { get; }

        public string SpeedText => Item.SpeedBytesPerSec is > 0
            ? string.Format(
                CultureInfo.CurrentCulture,
                "{0} · {1} conn",
                FormatBytes(Item.SpeedBytesPerSec) + "/s",
                Math.Max(1, Item.Connections))
            : string.Empty;

        public string EtaText => Item.EtaSeconds is { } eta && eta > 0
            ? T.Get("Movies.DownloadEta", FormatDuration(eta))
            : string.Empty;

        public string ErrorText => ServiceErrors.Format(Item.Error);

        private static string FormatBytes(long bytes) => bytes switch
        {
            >= 1_073_741_824 => string.Format(CultureInfo.CurrentCulture, "{0:0.0} GB", bytes / 1073741824.0),
            >= 1_048_576 => string.Format(CultureInfo.CurrentCulture, "{0:0.0} MB", bytes / 1048576.0),
            _ => string.Format(CultureInfo.CurrentCulture, "{0:0} KB", bytes / 1024.0)
        };

        private static string FormatDuration(long seconds) => seconds switch
        {
            < 60 => string.Format(CultureInfo.CurrentCulture, "{0}s", seconds),
            < 3600 => string.Format(CultureInfo.CurrentCulture, "{0}m {1}s", seconds / 60, seconds % 60),
            _ => string.Format(CultureInfo.CurrentCulture, "{0}h {1}m", seconds / 3600, seconds % 3600 / 60)
        };
    }

    private readonly AppServices _services;
    private readonly Action? _close;

    private static TranslationSource T => TranslationSource.Instance;

    public event EventHandler<string>? PlaybackRequested;

    public DownloadsView(AppServices services, Action? close = null)
    {
        _services = services;
        _close = close;
        InitializeComponent();
        CloseButton.Visibility = close is null ? Visibility.Collapsed : Visibility.Visible;
        _services.VodDownload.Changed += OnChanged;
        Refresh();
        T.LanguageChanged += OnLanguageChanged;
        Unloaded += (_, _) =>
        {
            _services.VodDownload.Changed -= OnChanged;
            T.LanguageChanged -= OnLanguageChanged;
        };
    }

    private void OnChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            Refresh();
        }
        else
        {
            Dispatcher.Invoke(Refresh);
        }
    }

    private void Refresh()
    {
        var rows = _services.VodDownload.Downloads
            .OrderByDescending(item => item.AddedAtMs)
            .ThenByDescending(item => item.Id)
            .Select((item, index) =>
        {
            var state = item.State switch
            {
                VodDownloadState.Queued => T.Get("Movies.DownloadQueuedState"),
                VodDownloadState.Downloading => T.Get("Movies.DownloadingState"),
                VodDownloadState.Paused => T.Get("Movies.DownloadPausedState"),
                VodDownloadState.Completed => T.Get("Movies.DownloadCompletedState"),
                _ => T.Get("Movies.DownloadFailedState")
            };
            var action = item.State == VodDownloadState.Paused
                ? T.Get("Movies.ResumeDownload")
                : T.Get("Movies.PauseDownload");
            var percent = item.BytesTotal is { } total && total > 0
                ? Math.Clamp(100.0 * item.BytesDone / total, 0, 100)
                : 0;
            return new DownloadRow(item, state, action, percent, index + 1);
        }).ToArray();

        Items.ItemsSource = rows;
    }

    private void OnClose(object sender, RoutedEventArgs e) => _close?.Invoke();

    private VodDownload? GetItem(object sender) =>
        (sender as FrameworkElement)?.DataContext is DownloadRow row ? row.Item : null;

    private void OnPlay(object sender, RoutedEventArgs e)
    {
        var item = GetItem(sender);
        if (item is not null && item.State == VodDownloadState.Completed && File.Exists(item.TargetPath))
        {
            PlaybackRequested?.Invoke(this, item.TargetPath);
        }
    }

    private async void OnToggle(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is not { } item)
        {
            return;
        }

        if (item.State == VodDownloadState.Paused)
        {
            await _services.VodDownload.ResumeAsync(item.Id);
        }
        else if (item.State is VodDownloadState.Queued or VodDownloadState.Downloading)
        {
            await _services.VodDownload.PauseAsync(item.Id);
        }
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        if (GetItem(sender) is { } item)
        {
            await _services.VodDownload.DeleteAsync(item.Id);
        }
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => Refresh();
}
