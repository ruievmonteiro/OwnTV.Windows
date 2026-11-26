using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using OwnTV.Core;
using OwnTV.Core.Domain;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Panel = System.Windows.Controls.Panel;
using Path = System.Windows.Shapes.Path;
using UserControl = System.Windows.Controls.UserControl;
using VerticalAlignment = System.Windows.VerticalAlignment;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Full-window Live TV catalog: sources → categories → channels with a breadcrumb that
/// collapses or expands everything up to the selected level. Categories start collapsed and
/// channel logos are loaded when their category opens. Clicking a channel starts playback.
/// </summary>
public sealed partial class LiveView : UserControl
{
    private sealed class LiveBranch
    {
        public required Button Header { get; init; }
        public required Path Chevron { get; init; }
        public required FrameworkElement Host { get; init; }
        public required int Level { get; init; }

        private List<(Image Image, LogoRequest Request)> Logos { get; } = [];
        private bool _logosEnabled = true;
        private bool _logosLoaded;

        public void AddLogo(Image image, LogoRequest request)
        {
            image.Visibility = _logosEnabled ? Visibility.Visible : Visibility.Collapsed;
            Logos.Add((image, request));
        }

        // A logo is only requested when its category is first opened, so the collapsed
        // default view does not start one download per channel in the catalog.
        public void LoadLogos()
        {
            if (!_logosEnabled || _logosLoaded || Logos.Count == 0)
            {
                return;
            }

            foreach (var (image, request) in Logos)
            {
                ChannelLogo.SetRequest(image, request);
                LoadedImages.Add(image);
            }

            _logosLoaded = true;
            Logos.Clear();
        }

        public void SetLogosEnabled(bool enabled)
        {
            _logosEnabled = enabled;
            foreach (var (image, _) in Logos)
            {
                image.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
            }

            if (_logosLoaded)
            {
                foreach (var image in LoadedImages)
                {
                    image.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                }
            }
            else if (enabled && Host.Visibility == Visibility.Visible)
            {
                LoadLogos();
            }
        }

        private List<Image> LoadedImages { get; } = [];
    }

    public event EventHandler<Channel>? ChannelRequested;

    private readonly List<LiveBranch> _branches = [];
    private IReadOnlyList<long> _categoryOrder = [];
    private bool _logosEnabled = true;
    private int _depth = 2;

    public LiveView()
    {
        InitializeComponent();
        SetDepth(_depth);
    }

    /// <summary>Rebuilds the tree from the catalog hierarchy loaded by the shell.</summary>
    public void SetProviders(IReadOnlyList<ProviderNode> providers, IReadOnlyList<long>? categoryOrder = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _categoryOrder = categoryOrder ?? [];
        _branches.Clear();
        TreeHost.Children.Clear();

        var categories = providers.Sum(provider => provider.Categories.Count);
        var channels = providers.Sum(provider => provider.ChannelCount);
        SubtitleText.Text = string.Format(
            CultureInfo.CurrentCulture,
            "Seleção de canais · {0} canais em {1} fontes",
            channels,
            providers.Count);
        SourceCount.Text = providers.Count.ToString(CultureInfo.CurrentCulture);
        CategoryCount.Text = categories.ToString(CultureInfo.CurrentCulture);
        ChannelCount.Text = channels.ToString(CultureInfo.CurrentCulture);

        foreach (var provider in providers.OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            AddSource(provider);
        }

        SetDepth(_depth);
    }

    /// <summary>Applies the channel-logo preference to every branch already built.</summary>
    public void SetLogosEnabled(bool enabled)
    {
        _logosEnabled = enabled;
        foreach (var branch in _branches)
        {
            branch.SetLogosEnabled(enabled);
        }
    }

    private void AddSource(ProviderNode provider)
    {
        var (button, chevron) = CreateBranchRow(
            left: 10.4,
            label: provider.Name,
            count: provider.ChannelCount,
            fontSize: 10.4,
            labelBrush: (Brush)FindResource("TextBrush"),
            chevronBrush: (Brush)FindResource("AccentBrush"));

        var host = CreateIndentedHost(out var content);
        foreach (var category in provider.Categories
            .OrderBy(item => CategoryRank(item.Id))
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            AddCategory(content, category);
        }

        var branch = new LiveBranch { Header = button, Chevron = chevron, Host = host, Level = 1 };
        button.Click += (_, _) => Toggle(branch);
        TreeHost.Children.Add(button);
        TreeHost.Children.Add(host);
        _branches.Add(branch);
    }

    private int CategoryRank(long id)
    {
        for (var index = 0; index < _categoryOrder.Count; index++)
        {
            if (_categoryOrder[index] == id)
            {
                return index;
            }
        }

        return int.MaxValue;
    }

    private void AddCategory(Panel parent, CategoryNode category)
    {
        var (button, chevron) = CreateBranchRow(
            left: 31.1,
            label: category.Name,
            count: category.Channels.Count,
            fontSize: 8.9,
            labelBrush: (Brush)FindResource("MutedTextBrush"),
            chevronBrush: (Brush)FindResource("DimTextBrush"));

        var host = CreateIndentedHost(out var content);
        var branch = new LiveBranch { Header = button, Chevron = chevron, Host = host, Level = 2 };

        // Channels stay in the order supplied by the provider, not alphabetically sorted.
        foreach (var channel in category.Channels)
        {
            AddChannel(content, channel, branch);
        }

        button.Click += (_, _) => Toggle(branch);
        parent.Children.Add(button);
        parent.Children.Add(host);
        _branches.Add(branch);
    }

    private void AddChannel(Panel parent, ChannelNode node, LiveBranch branch)
    {
        var button = new Button
        {
            Style = (Style)FindResource("SheetTreeButton"),
            Padding = new Thickness(51.9, 0, 7.4, 0),
            Tag = node.Channel,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var logo = new Image
        {
            Width = 16.3,
            Height = 11.9,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(logo, 0);
        branch.AddLogo(logo, node.Logo);

        var label = new TextBlock
        {
            Text = ChannelDisplayName.Clean(node.Name),
            FontSize = 8.9,
            Foreground = (Brush)FindResource("SoftTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(7.4, 0, 0, 0),
        };
        Grid.SetColumn(label, 1);

        var chevron = CreateIcon(
            OwnTVIcons.ChevronRight,
            (Brush)FindResource("DimTextBrush"));
        chevron.Margin = new Thickness(4.4, 0, 0, 0);
        Grid.SetColumn(chevron, 2);

        grid.Children.Add(logo);
        grid.Children.Add(label);
        grid.Children.Add(chevron);
        button.Content = grid;
        button.Click += OnChannelClicked;
        parent.Children.Add(button);
    }

    private (Button Button, Path Chevron) CreateBranchRow(
        double left,
        string label,
        int count,
        double fontSize,
        Brush labelBrush,
        Brush chevronBrush)
    {
        var button = new Button
        {
            Style = (Style)FindResource("SheetTreeButton"),
            Padding = new Thickness(left, 0, 7.4, 0),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var chevron = CreateIcon(OwnTVIcons.ChevronDown, chevronBrush);
        chevron.Margin = new Thickness(0, 0, 5.9, 0);
        Grid.SetColumn(chevron, 0);

        var text = new TextBlock
        {
            Text = label,
            FontSize = fontSize,
            FontWeight = fontSize > 10 ? FontWeights.SemiBold : FontWeights.Normal,
            Foreground = labelBrush,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(text, 1);

        var countText = new TextBlock
        {
            Text = count.ToString(CultureInfo.CurrentCulture),
            FontSize = 8.1,
            Foreground = (Brush)FindResource("DimTextBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(countText, 2);

        grid.Children.Add(chevron);
        grid.Children.Add(text);
        grid.Children.Add(countText);
        button.Content = grid;
        return (button, chevron);
    }

    private Grid CreateIndentedHost(out StackPanel content)
    {
        var host = new Grid();
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(14.8) });
        host.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var guide = new Border
        {
            Width = 0.74,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Stretch,
            Margin = new Thickness(0, 1.5, 0, 1.5),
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
        Style = (Style)global::System.Windows.Application.Current.Resources["SheetActionIcon"],
        Width = 8.9,
        Height = 8.9,
        Stroke = stroke,
        HorizontalAlignment = HorizontalAlignment.Center,
    };

    private void OnChannelClicked(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is Channel channel)
        {
            ChannelRequested?.Invoke(this, channel);
        }
    }

    private void OnSourceCrumbClick(object sender, RoutedEventArgs e) => SetDepth(1);

    private void OnCategoryCrumbClick(object sender, RoutedEventArgs e) => SetDepth(2);

    private void OnChannelCrumbClick(object sender, RoutedEventArgs e) => SetDepth(3);

    /// <summary>Collapses or expands only the clicked source/category row.</summary>
    private void Toggle(LiveBranch branch)
    {
        var expanded = branch.Host.Visibility == Visibility.Visible;
        branch.Host.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        branch.Chevron.Data = expanded ? OwnTVIcons.ChevronRight : OwnTVIcons.ChevronDown;
        if (!expanded)
        {
            branch.LoadLogos();
        }

        UpdateCrumbChevrons();
    }

    /// <summary>1 = sources only, 2 = categories visible, 3 = channels visible.</summary>
    private void SetDepth(int depth)
    {
        _depth = Math.Clamp(depth, 1, 3);
        foreach (var branch in _branches)
        {
            var expanded = _depth > branch.Level;
            branch.Host.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            branch.Chevron.Data = expanded ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
            if (expanded)
            {
                branch.LoadLogos();
            }
        }

        UpdateCrumbChevrons();
    }

    private void UpdateCrumbChevrons()
    {
        var sourcesExpanded = _branches.Where(branch => branch.Level == 1)
            .All(branch => branch.Host.Visibility == Visibility.Visible);
        var categoriesExpanded = _branches.Where(branch => branch.Level == 2)
            .All(branch => branch.Host.Visibility == Visibility.Visible);

        SourceChevron.Data = sourcesExpanded ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
        CategoryChevron.Data = categoriesExpanded ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
        ChannelChevron.Data = sourcesExpanded && categoriesExpanded
            ? OwnTVIcons.ChevronDown
            : OwnTVIcons.ChevronRight;
    }
}
