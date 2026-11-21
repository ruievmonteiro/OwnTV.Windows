using System.Windows;
using OwnTV.Desktop.App.Views;
using OwnTV.Player.Mpv;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App;

public partial class App : WpfApplication
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var player = new MpvPlayer();
        new MpvSpikeWindow(player).Show();
    }
}
