using System.Windows;
using OwnTV.Desktop.App.Localization;

namespace OwnTV.Desktop.App.Views;

public partial class BackupPasswordWindow : Window
{
    private readonly bool _requirePassword;

    private static TranslationSource T => TranslationSource.Instance;

    public BackupPasswordWindow(bool requirePassword, bool allowNoPassword)
    {
        _requirePassword = requirePassword;
        InitializeComponent();

        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
        ApplyPrompt();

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

    private void ApplyPrompt() => PromptText.Text = T.Get(
        _requirePassword ? "Backup.EncryptedPrompt" : "Backup.OptionalPrompt");

    private void OnLanguageChanged(object? sender, EventArgs e) => ApplyPrompt();

    private void OnClosed(object? sender, EventArgs e) => T.LanguageChanged -= OnLanguageChanged;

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
