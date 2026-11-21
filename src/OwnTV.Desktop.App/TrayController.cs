using System.Drawing;
using System.Windows.Forms;
using OwnTV.Application;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App;

/// <summary>In-process tray icon: keeps auto-sync alive after the catalog window is hidden.</summary>
public sealed class TrayController : IDisposable
{
    private readonly AppServices _services;
    private readonly NotifyIcon _icon;
    private readonly ToolStripMenuItem _autoSync;
    private readonly Action _showWindow;
    private readonly Action _showUpdates;
    private readonly Action _exit;
    private IDisposable? _statusSubscription;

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

        var menu = new ContextMenuStrip();
        menu.Items.Add("Abrir OwnTV", null, (_, _) => _showWindow());
        menu.Items.Add("Sincronizar agora", null, async (_, _) => await SyncNowAsync());
        menu.Items.Add("Emparelhar…", null, (_, _) => ShowPairWindow());
        menu.Items.Add("Abrir página de versões…", null, (_, _) => _showUpdates());
        _autoSync = new ToolStripMenuItem("Auto-sync")
        {
            CheckOnClick = true,
            Checked = services.Preferences.AutoSyncEnabled
        };
        _autoSync.CheckedChanged += async (_, _) => await ToggleAutoSyncAsync();
        menu.Items.Add(_autoSync);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Sair", null, (_, _) => _exit());

        _icon.ContextMenuStrip = menu;
        _icon.DoubleClick += (_, _) => _showWindow();

        _statusSubscription = services.Sync.Status.Subscribe(status =>
        {
            var text = $"OwnTV · {status.Stage}";
            _icon.Text = text.Length > 63 ? text[..63] : text;
        });
    }

    private async Task SyncNowAsync()
    {
        try
        {
            var report = await _services.RunSyncAsync();
            ShowBalloon(
                report.Success ? "Sincronização concluída" : "Falha na sincronização",
                report.Success
                    ? $"{report.AppliedChanges} alterações · {report.Conflicts} conflitos"
                    : report.Error ?? "Erro desconhecido");
        }
        catch (Exception ex)
        {
            ShowBalloon("Falha na sincronização", ex.Message);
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
            ShowBalloon("Auto-sync", ex.Message);
        }
    }

    public void ShowBalloon(string title, string message)
    {
        var text = message.Length > 200 ? message[..200] : message;
        _icon.ShowBalloonTip(3_000, title, text, ToolTipIcon.Info);
    }

    public void Dispose()
    {
        _statusSubscription?.Dispose();
        _statusSubscription = null;
        _icon.Visible = false;
        _icon.Dispose();
        _icon.ContextMenuStrip?.Dispose();
    }
}
