using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Localization;
using Path = System.Windows.Shapes.Path;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseWheelEventArgs = System.Windows.Input.MouseWheelEventArgs;
using Panel = System.Windows.Controls.Panel;
using Application = System.Windows.Application;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Shows the catalogue variants of one EPG channel as an expanded source → category → channel
/// tree. Branch rows collapse on click; clicking a channel runs the watch action immediately.
/// </summary>
public sealed partial class ChannelChoiceWindow : Window
{
    private sealed class TreeBranch
    {
        public required Button Header { get; init; }
        public required Path Chevron { get; init; }
        public required FrameworkElement Host { get; init; }
        public bool IsExpanded { get; set; } = true;
    }

    private readonly IReadOnlyList<GuideChannel> _variants;
    private readonly List<TreeBranch> _branches = new();
    private bool _allExpanded = true;
    private GuideChannel? _selected;
    private readonly DispatcherTimer _wheelTimer;
    private double _wheelTarget;

    private static TranslationSource T => TranslationSource.Instance;

    public ChannelChoiceWindow(IReadOnlyList<GuideChannel> variants)
    {
        ArgumentNullException.ThrowIfNull(variants);
        if (variants.Count < 2)
        {
            throw new ArgumentException("A choice needs at least two channels.", nameof(variants));
        }

        _variants = variants;
        InitializeComponent();
        _wheelTimer = new DispatcherTimer(
            TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, OnWheelTick, Dispatcher)
        {
            IsEnabled = false,
        };
        Closed += OnClosed;
        T.LanguageChanged += OnLanguageChanged;
        ApplyLabels();
        BuildTree();
    }

    public GuideChannel? SelectedChannel => _selected;

    private void ApplyLabels()
    {
        Title = T.Get("Guide.ChooseTitle");
        EyebrowText.Text = T.Get("Guide.ChooseEyebrow");
        TitleText.Text = string.IsNullOrWhiteSpace(_variants[0].EpgKey)
            ? _variants[0].Name
            : _variants[0].EpgKey;
        SubtitleText.Text = T.Get(
            "Guide.ChooseSubtitle",
            _variants.Count,
            _variants.Select(GuideGroup.ProviderOf).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        TreeCaption.Text = T.Get("Guide.ChooseTreeCaption");
        UpdateCollapseLabel();
    }

    private void OnLanguageChanged(object? sender, EventArgs e) => ApplyLabels();

    private void OnClosed(object? sender, EventArgs e)
    {
        _wheelTimer.Stop();
        T.LanguageChanged -= OnLanguageChanged;
    }

    private void BuildTree()
    {
        var providers = _variants
            .GroupBy(GuideGroup.ProviderOf, StringComparer.OrdinalIgnoreCase)
            .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase);

        foreach (var provider in providers)
        {
            var source = CreateBranch(TreeHost, provider.Key, provider.Count(), depth: 0, out var categories);
            foreach (var category in provider
                         .GroupBy(GuideGroup.CategoryOf, StringComparer.OrdinalIgnoreCase)
                         .OrderBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase))
            {
                CreateBranch(categories, category.Key, category.Count(), depth: 1, out var channels);
                foreach (var channel in category
                             .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
                {
                    AddChannelRow(channels, channel);
                }
            }

            _ = source;
        }
    }

    private TreeBranch CreateBranch(Panel parent, string label, int count, int depth, out StackPanel children)
    {
        var button = new Button
        {
            Style = (Style)FindResource("SheetTreeButton"),
            Padding = new Thickness(10, 0, 12, 0),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = CreateIcon(
            OwnTVIcons.ChevronDown,
            depth == 0 ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("DimTextBrush"));
        Grid.SetColumn(chevron, 0);

        var text = new TextBlock
        {
            Text = label,
            FontSize = depth == 0 ? 13 : 12,
            FontWeight = depth == 0 ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = depth == 0
                ? (Brush)FindResource("TextBrush")
                : (Brush)FindResource("MutedTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(text, 1);

        var countText = new TextBlock
        {
            Text = count.ToString(CultureInfo.InvariantCulture),
            FontSize = 11,
            Foreground = (Brush)FindResource("DimTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(countText, 2);

        grid.Children.Add(chevron);
        grid.Children.Add(text);
        grid.Children.Add(countText);
        button.Content = grid;

        var host = CreateIndentedHost(out children);
        var branch = new TreeBranch { Header = button, Chevron = chevron, Host = host };
        button.Click += (_, _) => Toggle(branch);

        parent.Children.Add(button);
        parent.Children.Add(host);
        _branches.Add(branch);
        return branch;
    }

    private Grid CreateIndentedHost(out StackPanel content)
    {
        var host = new Grid();
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var guide = new Border
        {
            Width = 1,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 2, 0, 2),
            Background = (Brush)FindResource("SheetDividerBrush"),
        };
        Grid.SetColumn(guide, 0);

        content = new StackPanel();
        Grid.SetColumn(content, 1);

        host.Children.Add(guide);
        host.Children.Add(content);
        return host;
    }

    private static Path CreateIcon(Geometry data, Brush stroke) => new()
    {
        Data = data,
        Style = (Style)System.Windows.Application.Current.Resources["SheetActionIcon"],
        Width = 12,
        Height = 12,
        Stroke = stroke,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    private void AddChannelRow(Panel parent, GuideChannel channel)
    {
        var button = new Button
        {
            Style = (Style)FindResource("SheetTreeButton"),
            Padding = new Thickness(22, 0, 12, 0),
            Tag = channel,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new TextBlock
        {
            Text = channel.Name,
            FontSize = 12,
            Foreground = (Brush)FindResource("SoftTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var chevron = CreateIcon(OwnTVIcons.ChevronRight, (Brush)FindResource("DimTextBrush"));
        chevron.Margin = new Thickness(8, 0, 0, 0);
        Grid.SetColumn(chevron, 1);

        grid.Children.Add(text);
        grid.Children.Add(chevron);
        button.Content = grid;
        button.Click += OnChannelClicked;
        parent.Children.Add(button);
    }

    private void OnChannelClicked(object sender, RoutedEventArgs e)
    {
        _selected = (GuideChannel)((Button)sender).Tag;
        DialogResult = true;
        Close();
    }

    private void Toggle(TreeBranch branch)
    {
        branch.IsExpanded = !branch.IsExpanded;
        branch.Host.Visibility = branch.IsExpanded ? Visibility.Visible : Visibility.Collapsed;
        branch.Chevron.Data = branch.IsExpanded ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
        UpdateCollapseLabel();
    }

    private void OnCollapseAll(object sender, RoutedEventArgs e)
    {
        _allExpanded = !_allExpanded;
        foreach (var branch in _branches)
        {
            branch.IsExpanded = _allExpanded;
            branch.Host.Visibility = _allExpanded ? Visibility.Visible : Visibility.Collapsed;
            branch.Chevron.Data = _allExpanded ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
        }
        UpdateCollapseLabel();
    }

    private void UpdateCollapseLabel()
    {
        CollapseLabel.Text = T.Get(_allExpanded ? "Guide.CollapseAll" : "Guide.ExpandAll");
        CollapseChevron.Data = _allExpanded ? OwnTVIcons.ChevronUp : OwnTVIcons.ChevronDown;
    }

    private void OnClose(object sender, RoutedEventArgs e) => Cancel();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }
        Cancel();
        e.Handled = true;
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (TreeScroll.ScrollableHeight <= 0)
        {
            return;
        }

        e.Handled = true;
        if (!_wheelTimer.IsEnabled)
        {
            _wheelTarget = TreeScroll.VerticalOffset;
        }

        // One wheel notch moves 36px; the timer eases towards that target instead of jumping.
        _wheelTarget = Math.Clamp(
            _wheelTarget - (e.Delta / 120.0) * 36,
            0,
            TreeScroll.ScrollableHeight);
        _wheelTimer.Start();
    }

    private void OnWheelTick(object? sender, EventArgs e)
    {
        // A branch may have collapsed mid-animation, shrinking the scrollable range.
        _wheelTarget = Math.Clamp(_wheelTarget, 0, TreeScroll.ScrollableHeight);
        var current = TreeScroll.VerticalOffset;
        var next = current + ((_wheelTarget - current) * 0.28);
        if (Math.Abs(_wheelTarget - next) < 0.4)
        {
            next = _wheelTarget;
            _wheelTimer.Stop();
        }
        TreeScroll.ScrollToVerticalOffset(next);
    }

    private void OnTreeScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Thumb dragging and keyboard scrolling update the target when no wheel animation is active.
        if (!_wheelTimer.IsEnabled)
        {
            _wheelTarget = TreeScroll.VerticalOffset;
        }
    }

    private void Cancel()
    {
        DialogResult = false;
        Close();
    }
}
