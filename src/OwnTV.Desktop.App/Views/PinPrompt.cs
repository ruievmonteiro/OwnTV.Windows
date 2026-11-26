using System.Windows;
using OwnTV.Desktop.App.Localization;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using PasswordBox = System.Windows.Controls.PasswordBox;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace OwnTV.Desktop.App.Views;

/// <summary>Small modal password prompt used by the settings door.</summary>
public static class PinPrompt
{
    public static string? Show(Window owner, string title, string message)
    {
        var window = new Window
        {
            Owner = owner,
            Title = title,
            Width = 380,
            Height = 190,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
        };

        var root = new StackPanel { Margin = new Thickness(20) };
        root.Children.Add(new TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12),
        });

        var pin = new PasswordBox { Height = 32 };
        root.Children.Add(pin);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };
        var cancel = new Button
        {
            Content = TranslationSource.Instance.Get("Common.Cancel"),
            Width = 90,
            Height = 30,
            IsCancel = true,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var ok = new Button
        {
            Content = TranslationSource.Instance.Get("Common.OK"),
            Width = 90,
            Height = 30,
            IsDefault = true,
        };
        string? result = null;
        cancel.Click += (_, _) => { result = null; window.DialogResult = false; };
        ok.Click += (_, _) => { result = pin.Password; window.DialogResult = true; };
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        root.Children.Add(buttons);
        window.Content = root;

        return window.ShowDialog() == true ? result : null;
    }
}
