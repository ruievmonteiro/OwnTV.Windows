using System.Drawing;
using System.Windows.Forms;
using OwnTV.Application;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App;

/// <summary>In-process tray icon: keeps auto-sync alive after the catalog window is hidden.</summary>
public sealed class TrayController : IDisposable
{
    private readonly AppServices _services;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _openItem;
    private readonly ToolStripMenuItem _syncItem;
    private readonly ToolStripMenuItem _pairItem;
    private readonly ToolStripMenuItem _releasesItem;
    private readonly ToolStripMenuItem _autoSync;
    private readonly ToolStripMenuItem _exitItem;
    private readonly Action _showWindow;
    private readonly Action _showUpdates;
    private readonly Action _exit;
    private IDisposable? _statusSubscription;

    private static TranslationSource T => TranslationSource.Instance;

    public TrayController(AppServices services, Action showWindow, Action showUpdates, Action exit)
    {
        _services = services;
        _showWindow = showWindow;
        _showUpdates = showUpdates;
        _exit = exit;

        _icon = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Text = "OwnTV",
            Visible = true
        };

        _openItem = new ToolStripMenuItem(T.Get("Tray.Open"), null, (_, _) => _showWindow());
        _syncItem = new ToolStripMenuItem(T.Get("Tray.SyncNow"), null, async (_, _) => await SyncNowAsync());
        _pairItem = new ToolStripMenuItem(T.Get("Tray.Pair"), null, (_, _) => ShowPairWindow());
        _releasesItem = new ToolStripMenuItem(T.Get("Tray.Releases"), null, (_, _) => _showUpdates());
        _autoSync = new ToolStripMenuItem(T.Get("Menu.AutoSync"))
        {
            CheckOnClick = true,
            Checked = services.Preferences.AutoSyncEnabled
        };
        _autoSync.CheckedChanged += async (_, _) => await ToggleAutoSyncAsync();
        _exitItem = new ToolStripMenuItem(T.Get("Tray.Exit"), null, (_, _) => _exit());

        var menu = new ContextMenuStrip();
        menu.Items.Add(_openItem);
        menu.Items.Add(_syncItem);
        menu.Items.Add(_pairItem);
        menu.Items.Add(_releasesItem);
        menu.Items.Add(_autoSync);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(_exitItem);

        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => _showWindow();

        _statusSubscription = services.Sync.Status.Subscribe(status =>
        {
            var text = $"OwnTV · {status.Stage}";
            _icon.Text = text.Length > 63 ? text[..63] : text;
        });

        T.LanguageChanged += OnLanguageChanged;
    }

    private void OnLanguageChanged(object? sender, EventArgs e)
    {
        _openItem.Text = T.Get("Tray.Open");
        _syncItem.Text = T.Get("Tray.SyncNow");
        _pairItem.Text = T.Get("Tray.Pair");
        _releasesItem.Text = T.Get("Tray.Releases");
        _autoSync.Text = T.Get("Menu.AutoSync");
        _exitItem.Text = T.Get("Tray.Exit");
    }

    private async Task SyncNowAsync()
    {
        try
        {
            var report = await _services.RunSyncAsync();
            ShowBalloon(
                report.Success ? T.Get("Tray.SyncDone") : T.Get("Tray.SyncFailed"),
                report.Success
                    ? T.Get("Tray.Changes", report.AppliedChanges, report.Conflicts)
                    : report.Error ?? T.Get("Common.UnknownError"));
        }
        catch (Exception ex)
        {
            ShowBalloon(T.Get("Tray.SyncFailed"), ex.Message);
        }
    }

    private void ShowPairWindow() => new PairDeviceWindow(_services).Show();

    private async Task ToggleAutoSyncAsync()
    {
        try
        {
            await _services.SetAutoSyncAsync(_autoSync.Checked);
        }
        catch (Exception ex)
        {
            ShowBalloon(T.Get("Menu.AutoSync"), ex.Message);
        }
    }

    public void ShowBalloon(string title, string message)
    {
        var text = message.Length > 200 ? message[..200] : message;
        _icon.ShowBalloonTip(3_000, title, text, ToolTipIcon.Info);
    }

    public void Dispose()
    {
        T.LanguageChanged -= OnLanguageChanged;
        _statusSubscription?.Dispose();
        _statusSubscription = null;
        _icon.Visible = false;
        _icon.Dispose();
        _icon.ContextMenuStrip?.Dispose();
    }
}
