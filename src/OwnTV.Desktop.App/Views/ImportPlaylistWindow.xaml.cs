using System.IO;
using System.Windows;
using Microsoft.Win32;

namespace OwnTV.Desktop.App.Views;

/// <summary>Collects the optional provider label and the M3U file to import.</summary>
public partial class ImportPlaylistWindow : Window
{
    public ImportPlaylistWindow()
    {
        InitializeComponent();
    }

    public string? ProviderName => ProviderBox.Text.Trim();

    public string? FilePath => FileBox.Text.Trim();

    private void OnBrowse(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "Importar playlist M3U",
            Filter = "Playlists (*.m3u;*.m3u8)|*.m3u;*.m3u8|Todos os ficheiros (*.*)|*.*",
            CheckFileExists = true,
            FileName = FilePath ?? string.Empty
        };

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        FileBox.Text = dialog.FileName;
        if (ProviderBox.Text.Trim().Length == 0)
        {
            ProviderBox.Text = Path.GetFileName(dialog.FileName);
        }

        ErrorText.Visibility = Visibility.Collapsed;
    }

    private void OnImport(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(FilePath) || !File.Exists(FilePath))
        {
            ErrorText.Text = "Escolhe um ficheiro M3U válido.";
            ErrorText.Visibility = Visibility.Visible;
            return;
        }

        DialogResult = true;
    }
}
