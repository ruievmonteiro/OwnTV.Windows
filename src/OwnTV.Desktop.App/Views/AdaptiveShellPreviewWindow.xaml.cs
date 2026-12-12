using System.Windows;
using System.Windows.Controls;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Isolated, opt-in adaptive-shell prototype. Mock content only: this window holds no
/// services, subscriptions, playback or storage, and does not navigate to production views.
/// Responsiveness is driven by the window's available width in DIPs (ActualWidth) using
/// Grid Auto/* sizing only — no proportional window-fraction scaling.
/// </summary>
public partial class AdaptiveShellPreviewWindow : Window
{
    // Provisional breakpoints, in WPF DIPs (not physical pixels). Tune after manual
    // checks at 900x600, 1280x720, 1600x900, 1920x1080 and 100/125/150% scaling.
    private const double ExpandsRailAtDip = 1100;
    private const double ShowsDetailPaneAtDip = 1440;

    private static readonly GridLength HiddenColumn = new(0, GridUnitType.Star);

    private TextBlock[] _railLabels = [];

    public AdaptiveShellPreviewWindow()
    {
        InitializeComponent();
        _railLabels =
        [
            NavHomeLabel, NavLiveLabel, NavGuideLabel, NavMoviesLabel,
            NavSeriesLabel, NavSportsLabel, NavDownloadsLabel, NavSettingsLabel,
        ];
        Loaded += (_, _) => UpdateResponsiveLayout(ActualWidth);
        SizeChanged += (_, _) => UpdateResponsiveLayout(ActualWidth);
    }

    private void UpdateResponsiveLayout(double availableWidthDip)
    {
        if (availableWidthDip <= 0)
        {
            return;
        }

        var expanded = availableWidthDip >= ExpandsRailAtDip;
        RailColumn.Width = new GridLength(expanded ? 232 : 76);
        SetLabelsVisible(expanded);

        // Card grid: three star columns when expanded, two when the rail is compact.
        CardColumnThird.Width = expanded ? new GridLength(1, GridUnitType.Star) : HiddenColumn;
        var thirdColumnVisibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        CardThirdTop.Visibility = thirdColumnVisibility;
        CardThirdHidden.Visibility = thirdColumnVisibility;

        // Hero side detail and the lower detail pane only exist in the wide layout;
        // below their breakpoints the star content spans the full width instead.
        HeroSidePanel.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        HeroSideColumn.Width = expanded ? new GridLength(280) : HiddenColumn;

        var showDetailPane = availableWidthDip >= ShowsDetailPaneAtDip;
        LowerDetailPanel.Visibility = showDetailPane ? Visibility.Visible : Visibility.Collapsed;
        LowerDetailColumn.Width = showDetailPane ? new GridLength(316) : HiddenColumn;
        Grid.SetColumnSpan(LowerListPanel, showDetailPane ? 1 : 2);
    }

    private void SetLabelsVisible(bool visible)
    {
        var visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        foreach (var label in _railLabels)
        {
            label.Visibility = visibility;
        }

        NavSectionLabel.Visibility = visibility;
        RailProfileText.Visibility = visibility;
        RailFooterText.Visibility = visibility;

        // The 76-wide compact rail cannot fit the 40-wide expanded avatar plus padding.
        RailAvatar.Width = visible ? 40 : 32;
        RailAvatar.Height = visible ? 40 : 32;
        RailAvatar.CornerRadius = new CornerRadius(visible ? 20 : 16);
        RailProfileBorder.Padding = visible ? new Thickness(12) : new Thickness(8, 10, 8, 10);
    }
}
