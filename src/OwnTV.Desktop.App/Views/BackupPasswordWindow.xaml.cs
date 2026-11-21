using System.Windows;

namespace OwnTV.Desktop.App.Views;

public partial class BackupPasswordWindow : Window
{
    public BackupPasswordWindow(bool requirePassword, bool allowNoPassword)
    {
        InitializeComponent();

        PromptText.Text = requirePassword
            ? "Este backup está encriptado. Introduz a palavra-passe para o ler."
            : "Podes proteger o backup com uma palavra-passe.";

        NoPasswordCheck.Visibility = allowNoPassword ? Visibility.Visible : Visibility.Collapsed;
        NoPasswordCheck.IsChecked = !requirePassword;
        PasswordBox.IsEnabled = requirePassword || !allowNoPassword;
        PasswordBox.PasswordChanged += (_, _) => UpdateOk();
        NoPasswordCheck.Checked += (_, _) => UpdateOk();
        NoPasswordCheck.Unchecked += (_, _) => UpdateOk();
        UpdateOk();
    }

    /// <summary>Null means a plain (unencrypted) container.</summary>
    public string? EffectivePassword =>
        NoPasswordCheck.Visibility == Visibility.Visible && NoPasswordCheck.IsChecked == true
            ? null
            : PasswordBox.Password;

    private void UpdateOk()
    {
        var noPassword = NoPasswordCheck.Visibility == Visibility.Visible && NoPasswordCheck.IsChecked == true;
        OkButton.IsEnabled = noPassword || PasswordBox.Password.Length > 0;
    }

    private void OnOk(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
