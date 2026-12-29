using System.Windows;
using System.Windows.Automation;
using UserControl = System.Windows.Controls.UserControl;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Minimal explicit unavailable state shown in place of an adaptive destination
/// that has no content yet, so the content region is never blank. The host shell
/// owns navigation: it sets <see cref="DestinationTitle"/> and handles
/// <see cref="GoHomeRequested"/>; this control holds no services and does not
/// navigate by itself.
/// </summary>
public partial class AdaptiveUnavailableView : UserControl
{
    /// <summary>Identifies the <see cref="DestinationTitle"/> dependency property.</summary>
    public static readonly DependencyProperty DestinationTitleProperty = DependencyProperty.Register(
        nameof(DestinationTitle),
        typeof(string),
        typeof(AdaptiveUnavailableView),
        new FrameworkPropertyMetadata(string.Empty, OnDestinationTitleChanged));

    public AdaptiveUnavailableView()
    {
        InitializeComponent();
    }

    /// <summary>Name of the unavailable destination, shown as the heading.</summary>
    public string DestinationTitle
    {
        get => (string)GetValue(DestinationTitleProperty);
        set => SetValue(DestinationTitleProperty, value);
    }

    /// <summary>Raised when the user asks to return to Home.</summary>
    public event EventHandler? GoHomeRequested;

    /// <summary>Moves keyboard focus to the "Go to Home" button, when it can take it.</summary>
    public bool TryFocusGoHomeButton() => GoHomeButton.Focus();

    private static void OnDestinationTitleChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is AdaptiveUnavailableView view && view.TitleText is not null)
        {
            var title = (string?)e.NewValue ?? string.Empty;
            view.TitleText.Text = title;
            AutomationProperties.SetName(view.TitleText, title);
        }
    }

    private void OnGoHomeClick(object sender, RoutedEventArgs e) =>
        GoHomeRequested?.Invoke(this, EventArgs.Empty);
}
