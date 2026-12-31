using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Localization;
using OwnTV.Desktop.App.Theming;
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using Brush = System.Windows.Media.Brush;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Image = System.Windows.Controls.Image;
using Panel = System.Windows.Controls.Panel;
using ProgressBar = System.Windows.Controls.ProgressBar;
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
        public required Panel ContentPanel { get; init; }
        public required int Level { get; init; }
        public LiveBranch? Parent { get; init; }
        public List<Button> ChannelButtons { get; } = [];
        public bool SearchHasMatches { get; set; }

        // Lazy channel materialization: ordered nodes are kept as data; Buttons are built
        // only when the category is first expanded (or matched by search).
        public List<ChannelNode> OrderedChannels { get; init; } = [];
        public List<ChannelNode>? SearchMatches { get; set; }
        public bool ChannelsMaterialized { get; set; }
        public bool MaterializationComplete { get; set; }
        public bool MaterializedMatchesOnly { get; set; }
        public int MaterializeGeneration { get; set; }
        public List<TextBlock> NumberBlocks { get; } = [];
        public List<(Path Star, Channel Channel)> FavoriteStars { get; } = [];

        public void ResetLogos()
        {
            Logos.Clear();
            LoadedImages.Clear();
            _logosLoaded = false;
        }

        private List<(Image Image, LogoRequest Request)> Logos { get; } = [];
        private bool _logosEnabled = true;
        private bool _logosLoaded;

        public void AddLogo(Image image, LogoRequest request)
        {
            image.Visibility = _logosEnabled ? Visibility.Visible : Visibility.Collapsed;
            if (_logosLoaded)
            {
                // Chunked materialization: logos for later chunks load immediately instead of
                // waiting for a LoadLogos call that already ran for the first chunk.
                ChannelLogo.SetRequest(image, request);
                LoadedImages.Add(image);
                return;
            }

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

    /// <summary>Raised by the guide tool button; the shell navigates to the guide.</summary>
    public event EventHandler? GuideRequested;

    /// <summary>
    /// Optional favourite state, wired by the shell with the same delegates the player uses
    /// (backed by the existing channel-favourite store). Null in isolated hosts/tests: rows
    /// then show no star and carry no context menu, exactly as before.
    /// </summary>
    public Func<Channel, bool>? IsFavorite { get; set; }

    /// <summary>Raised (via the shell delegate) when the user toggles a channel favourite.</summary>
    public Action<Channel, bool>? FavoriteChanged { get; set; }

    /// <summary>
    /// Optional EPG now/next lookup, wired by the shell to the existing programme query
    /// (the same source the player header uses). Null in isolated hosts/tests: the preview
    /// keeps its previous presentation without programme lines.
    /// </summary>
    public Func<Channel, CancellationToken, Task<(Programme? Now, Programme? Next)>>? EpgNowNextProvider { get; set; }

    /// <summary>
    /// Optional batched "what is on now" lookup for materialized channel rows
    /// (Mobile <c>loadNowPlaying(visible)</c> equivalent), wired by the shell to
    /// <see cref="AppServices.NowProgrammesAsync"/>. One call per materialized
    /// batch — never a per-row query. Null in isolated hosts/tests: rows keep the
    /// plain name-only presentation.
    /// </summary>
    public Func<IReadOnlyList<Channel>, CancellationToken, Task<IReadOnlyDictionary<ChannelId, Programme>>>? EpgNowProgrammesProvider { get; set; }

    private int _previewGeneration;
    private CancellationTokenSource? _previewEpgCts;

    // Per-row current-programme lines (Mobile LiveChannelRow): programme text +
    // thin progress per materialized row, fed in batches by
    // EpgNowProgrammesProvider. Channels absent from the map keep the plain row.
    private readonly List<Channel> _rowChannels = [];
    private readonly Dictionary<ChannelId, (TextBlock Text, ProgressBar Bar)> _rowProgrammeViews = [];
    private readonly Dictionary<ChannelId, Programme> _nowProgrammes = [];
    private int _rowEpgGeneration;
    private readonly DispatcherTimer _rowEpgTimer = new() { Interval = TimeSpan.FromSeconds(60) };

    private static TranslationSource T => TranslationSource.Instance;

    private readonly List<LiveBranch> _branches = [];
    private readonly List<(TextBlock Block, bool HasNumber)> _numberBlocks = [];
    private readonly List<(Path Star, Channel Channel)> _favoriteStars = [];
    private IReadOnlyList<long> _categoryOrder = [];
    private bool _logosEnabled = true;
    private bool _channelNumbersEnabled = true;
    private bool _sortAlpha;
    private IReadOnlyList<ProviderNode>? _lastProviders;
    private IReadOnlyList<long> _lastOrder = [];
    private int _depth = 2;

    public LiveView()
    {
        InitializeComponent();
        _rowEpgTimer.Tick += OnRowEpgTimerTick;
        _rowEpgTimer.Start();
        Unloaded += (_, _) =>
        {
            _previewEpgCts?.Cancel();
            _rowEpgTimer.Stop();
            _rowEpgGeneration++;
        };
        Loaded += (_, _) => _rowEpgTimer.Start();
        SetDepth(_depth);
    }

    /// <summary>Rebuilds the tree from the catalog hierarchy loaded by the shell.</summary>
    public void SetProviders(IReadOnlyList<ProviderNode> providers, IReadOnlyList<long>? categoryOrder = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        _lastProviders = providers;
        _lastOrder = categoryOrder ?? [];
        _categoryOrder = categoryOrder ?? [];
        _branches.Clear();
        _numberBlocks.Clear();
        _favoriteStars.Clear();
        _rowChannels.Clear();
        _rowProgrammeViews.Clear();
        _nowProgrammes.Clear();
        _rowEpgGeneration++;
        TreeHost.Children.Clear();
        PreviewPlaceholder.Visibility = Visibility.Visible;
        PreviewPanel.Visibility = Visibility.Collapsed;
        _previewGeneration++;
        _previewEpgCts?.Cancel();
        PreviewEpg.Text = string.Empty;
        PreviewEpg.Visibility = Visibility.Collapsed;
        PreviewEpgProgress.Visibility = Visibility.Collapsed;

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
        ApplySearch(LiveSearchBox.Text);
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

    /// <summary>Applies the channel-numbers preference to every row already built.</summary>
    public void SetChannelNumbersEnabled(bool enabled)
    {
        _channelNumbersEnabled = enabled;
        foreach (var (block, _) in _numberBlocks)
        {
            block.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    /// <summary>The provider's own channel number, from the native id prefix before '#'
    /// (the same source the player header uses). Null when the id carries no number.</summary>
    private static string? ChannelNumberOf(Channel channel)
    {
        var prefix = channel.Id.NativeId.Split('#')[0].Trim();
        return long.TryParse(prefix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number > 0
            ? prefix
            : null;
    }

    /// <summary>The stream URI scheme from the channel's own URL, upper-cased for the tag.
    /// Null when the stored URL carries no scheme — never invented.</summary>
    private static string? SchemeOf(Channel channel) =>
        Uri.TryCreate(channel.StreamUrl.Split('\n')[0], UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Scheme)
            ? uri.Scheme.ToUpperInvariant()
            : null;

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
        var branch = new LiveBranch { Header = button, Chevron = chevron, Host = host, ContentPanel = content, Level = 1 };
        foreach (var category in provider.Categories
            .OrderBy(item => CategoryRank(item.Id))
            .ThenBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            AddCategory(content, category, branch);
        }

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

    private void AddCategory(Panel parent, CategoryNode category, LiveBranch parentBranch)
    {
        var (button, chevron) = CreateBranchRow(
            left: 31.1,
            label: category.Name,
            count: category.Channels.Count,
            fontSize: 8.9,
            labelBrush: (Brush)FindResource("MutedTextBrush"),
            chevronBrush: (Brush)FindResource("DimTextBrush"));

        var host = CreateIndentedHost(out var content);

        // Provider order by default (Android's sort state); A–Z only when the tool asks for it.
        // Channels stay as data here; their Buttons are materialized lazily on first expansion
        // (or when matched by search), so SetProviders never builds one Button per channel.
        var orderedChannels = _sortAlpha
            ? category.Channels.OrderBy(channel => channel.Name, StringComparer.CurrentCultureIgnoreCase).ToList()
            : category.Channels.ToList();
        var branch = new LiveBranch
        {
            Header = button,
            Chevron = chevron,
            Host = host,
            ContentPanel = content,
            Level = 2,
            Parent = parentBranch,
            OrderedChannels = orderedChannels,
        };

        button.Click += (_, _) => Toggle(branch);
        parent.Children.Add(button);
        parent.Children.Add(host);
        _branches.Add(branch);
    }

    private void AddChannel(Panel parent, ChannelNode node, LiveBranch branch)
    {
        // Android LiveChannelRow (.chrow, 66dp): number (28dp min, 13/600 dim), logo tile,
        // name (14.5/700), then right-aligned tags: protocol tag and catch-up marker.
        var button = new Button
        {
            Style = (Style)FindResource("SheetTreeButton"),
            // 66dp row (LiveScreen.kt:536). MinHeight, not fixed: with a current
            // programme the two extra lines at desktop font metrics need a few DIP
            // more than 66dp*0.6; without EPG the row stays at the 66dp height.
            MinHeight = StageMetrics.LiveRowHeightDip,
            Padding = new Thickness(51.9, 0, StageMetrics.Dp(12), 0),
            Tag = node.Channel,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var numberText = ChannelNumberOf(node.Channel);
        var number = new TextBlock
        {
            Text = numberText ?? string.Empty,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)FindResource("DimTextBrush"),
            TextAlignment = TextAlignment.Right,
            // At least the 28dp token; desktop digits at 13pt run wider than dp digits, so
            // floor at 30 DIP keeps tiles aligned across numbered/unnumbered rows.
            MinWidth = Math.Max(StageMetrics.LiveNumberMinWidthDip, 30),
            VerticalAlignment = VerticalAlignment.Center,
            // Keep the min-width column even without a number (Android does the same), so the
            // logo tile does not jump sideways between numbered and unnumbered channels.
            Visibility = _channelNumbersEnabled ? Visibility.Visible : Visibility.Collapsed,
        };
        _numberBlocks.Add((number, numberText is not null));
        branch.NumberBlocks.Add(number);
        Grid.SetColumn(number, 0);

        var logo = new Image
        {
            Width = StageMetrics.LiveLogoTileWDip,
            Height = StageMetrics.LiveLogoTileHDip,
            Stretch = Stretch.UniformToFill,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var tile = new Border
        {
            Width = StageMetrics.LiveLogoTileWDip,
            Height = StageMetrics.LiveLogoTileHDip,
            CornerRadius = StageMetrics.LiveLogoRadius,
            ClipToBounds = true,
            Margin = new Thickness(StageMetrics.Dp(StageMetrics.LiveRowGapDp), 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = logo,
        };
        Grid.SetColumn(tile, 1);
        branch.AddLogo(logo, node.Logo);

        var label = new TextBlock
        {
            Text = ChannelDisplayName.Clean(node.Name),
            FontSize = 14.5,
            FontWeight = FontWeights.Bold,
            Foreground = (Brush)FindResource("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        // Current-programme line + thin progress (Mobile LiveChannelRow
        // LiveScreen.kt:559-575: 12 muted, top 1dp; StageProgress thin at 70%
        // width, top 6dp, 3dp high). Collapsed until a batched now-programme
        // lands for this channel; absent EPG keeps the plain name-only row.
        var programmeText = new TextBlock
        {
            FontSize = 12,
            Foreground = (Brush)FindResource("MutedTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, StageMetrics.Dp(1), 0, 0),
            Visibility = Visibility.Collapsed,
        };
        var programmeBar = new ProgressBar
        {
            Height = StageMetrics.Dp(3),
            Maximum = 100,
            Foreground = (Brush)FindResource("AccentBrush"),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0),
            Visibility = Visibility.Collapsed,
        };
        var programmeBarGrid = new Grid { Margin = new Thickness(0, StageMetrics.Dp(6), 0, 0) };
        programmeBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(7, GridUnitType.Star) });
        programmeBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        programmeBarGrid.Children.Add(programmeBar);

        var labelStack = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(StageMetrics.Dp(StageMetrics.LiveRowGapDp), 0, 0, 0),
        };
        labelStack.Children.Add(label);
        labelStack.Children.Add(programmeText);
        labelStack.Children.Add(programmeBarGrid);
        _rowProgrammeViews[node.Channel.Id] = (programmeText, programmeBar);
        _rowChannels.Add(node.Channel);
        Grid.SetColumn(labelStack, 2);

        var trailing = new StackPanel
        {
            Orientation = System.Windows.Controls.Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var trailingGap = StageMetrics.Dp(StageMetrics.LiveTrailingGapDp);
        if (node.Channel.Catchup)
        {
            var catchup = CreateIcon(
                OwnTVIcons.Catchup,
                (Brush)FindResource("DimTextBrush"));
            catchup.Width = StageMetrics.LiveCatchupGlyphDip;
            catchup.Height = StageMetrics.LiveCatchupGlyphDip;
            trailing.Children.Add(catchup);
        }

        var scheme = SchemeOf(node.Channel);
        if (scheme is not null)
        {
            if (trailing.Children.Count > 0)
            {
                ((FrameworkElement)trailing.Children[0]).Margin = new Thickness(0, 0, trailingGap, 0);
            }

            trailing.Children.Add(new Border
            {
                BorderBrush = (Brush)FindResource("AccentBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = StageMetrics.LiveTagRadius,
                Padding = new Thickness(StageMetrics.Dp(5), StageMetrics.Dp(2), StageMetrics.Dp(5), StageMetrics.Dp(2)),
                Child = new TextBlock
                {
                    Text = scheme,
                    FontSize = 9.5,
                    FontWeight = FontWeights.ExtraBold,
                    Foreground = (Brush)FindResource("AccentBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }

        // Android `.chrow` trailing order ends with the favourite mark (accent, after the
        // catch-up glyph and tags). Shown only when the shell supplies favourite state.
        if (IsFavorite is not null)
        {
            var accentBrush = (Brush)FindResource("AccentBrush");
            var star = CreateIcon(OwnTVIcons.FavoriteFilled, accentBrush);
            star.Width = StageMetrics.LiveCatchupGlyphDip;
            star.Height = StageMetrics.LiveCatchupGlyphDip;
            star.Fill = accentBrush;
            star.Stroke = System.Windows.Media.Brushes.Transparent;
            // Decorative favourite indicator only: keep it out of the spoken name.
            System.Windows.Automation.AutomationProperties.SetName(star, string.Empty);
            star.Visibility = IsFavorite(node.Channel) ? Visibility.Visible : Visibility.Collapsed;
            if (trailing.Children.Count > 0)
            {
                ((FrameworkElement)trailing.Children[^1]).Margin = new Thickness(0, 0, trailingGap, 0);
            }

            trailing.Children.Add(star);
            _favoriteStars.Add((star, node.Channel));
            branch.FavoriteStars.Add((star, node.Channel));
        }

        Grid.SetColumn(trailing, 3);

        grid.Children.Add(number);
        grid.Children.Add(tile);
        grid.Children.Add(labelStack);
        grid.Children.Add(trailing);
        button.Content = grid;
        System.Windows.Automation.AutomationProperties.SetName(button, label.Text);
        button.Click += OnChannelClicked;
        // Presentation only: hover/focus shows the channel in the preview pane. Activation
        // (click) is unchanged — it still plays via ChannelRequested.
        button.MouseEnter += (_, _) => ShowPreview(node);
        button.GotKeyboardFocus += (_, _) => ShowPreview(node);
        button.KeyDown += OnChannelKeyDown;
        if (FavoriteChanged is not null)
        {
            // Android's long-press actions include the favourite toggle; on desktop the
            // equivalent is the right-click / Menu-key context menu (single item).
            var menu = new System.Windows.Controls.ContextMenu();
            var item = new System.Windows.Controls.MenuItem();
            item.Click += (_, _) => ToggleFavorite(node.Channel);
            button.ContextMenuOpening += (_, _) => item.Header = T.Get(
                IsFavoriteChannel(node.Channel) ? "Movies.RemoveFavorite" : "Movies.Favorite");
            menu.Items.Add(item);
            button.ContextMenu = menu;
        }
        branch.ChannelButtons.Add(button);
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

    /// <summary>Presents a channel in the preview pane (logo/name/meta only — no playback;
    /// Android's wide pane shows video there, which on Windows belongs to the player).</summary>
    private void ShowPreview(ChannelNode node)
    {
        PreviewPlaceholder.Visibility = Visibility.Collapsed;
        PreviewPanel.Visibility = Visibility.Visible;
        ChannelLogo.SetRequest(PreviewLogo, node.Logo);

        var number = ChannelNumberOf(node.Channel);
        PreviewNumber.Text = number ?? string.Empty;
        PreviewNumber.Visibility = number is not null && _channelNumbersEnabled
            ? Visibility.Visible
            : Visibility.Collapsed;
        PreviewName.Text = ChannelDisplayName.Clean(node.Name);

        var meta = new List<string> { node.Category };
        var scheme = SchemeOf(node.Channel);
        if (scheme is not null)
        {
            meta.Add(scheme);
        }

        if (node.Channel.Catchup)
        {
            meta.Add(T.Get("Guide.Catchup"));
        }

        PreviewMeta.Text = string.Join(" · ", meta);

        // EPG now/next for the previewed channel (Android row line). A new preview always
        // supersedes the previous one: generation guard + cleared line, so a slow answer
        // for an earlier channel can never land on the current preview.
        var generation = ++_previewGeneration;
        PreviewEpg.Text = string.Empty;
        PreviewEpg.Visibility = Visibility.Collapsed;
        PreviewEpgProgress.Visibility = Visibility.Collapsed;
        if (EpgNowNextProvider is not null)
        {
            _previewEpgCts?.Cancel();
            _previewEpgCts = new CancellationTokenSource();
            _ = LoadPreviewEpgAsync(node.Channel, generation, _previewEpgCts.Token);
        }
    }

    private async Task LoadPreviewEpgAsync(Channel channel, int generation, CancellationToken ct)
    {
        (Programme? Now, Programme? Next) result;
        try
        {
            result = await EpgNowNextProvider!(channel, ct);
        }
        catch (OperationCanceledException)
        {
            return; // superseded by a newer preview (or the view unloaded): stay silent
        }
        catch (Exception ex)
        {
            // Missing/failed EPG leaves the plain preview untouched (no error surface here).
            AppLogger.Log("Failed to load Live preview EPG.", ex);
            return;
        }

        if (generation != _previewGeneration)
        {
            return;
        }

        void Apply()
        {
            if (generation != _previewGeneration || result.Now is null)
            {
                return;
            }

            var now = result.Now;
            var text = T.Get("Live.EpgNow", now.Title,
                now.StartUtc.LocalDateTime.ToString("HH:mm", CultureInfo.CurrentCulture),
                now.EndUtc.LocalDateTime.ToString("HH:mm", CultureInfo.CurrentCulture));
            if (result.Next is { } next)
            {
                text += $" · {next.Title}";
            }

            PreviewEpg.Text = text;
            PreviewEpg.Visibility = Visibility.Visible;
            var spanMinutes = Math.Max(1d, (now.EndUtc - now.StartUtc).TotalMinutes);
            var elapsedMinutes = (DateTimeOffset.UtcNow - now.StartUtc).TotalMinutes;
            PreviewEpgProgress.Value = Math.Clamp(elapsedMinutes / spanMinutes * 100, 0, 100);
            PreviewEpgProgress.Visibility = Visibility.Visible;
        }

        if (Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            await Dispatcher.InvokeAsync(Apply);
        }
    }

    /// <summary>
    /// Batched current-programme load for one materialized batch of rows (Mobile
    /// <c>loadNowPlaying(visible)</c>): a single provider call for the batch,
    /// merged into the row map. Generation-guarded against SetProviders/unload.
    /// </summary>
    private void RequestRowProgrammes(IReadOnlyList<Channel> channels)
    {
        if (EpgNowProgrammesProvider is null || channels.Count == 0)
        {
            return;
        }

        var generation = _rowEpgGeneration;
        _ = LoadRowProgrammesAsync(channels, generation);
    }

    private async Task LoadRowProgrammesAsync(IReadOnlyList<Channel> channels, int generation)
    {
        IReadOnlyDictionary<ChannelId, Programme> found;
        try
        {
            found = await EpgNowProgrammesProvider!(channels, CancellationToken.None);
        }
        catch (Exception ex)
        {
            // Missing/failed EPG leaves the plain rows untouched, as in the preview.
            AppLogger.Log("Failed to load Live row EPG.", ex);
            return;
        }

        if (generation != _rowEpgGeneration)
        {
            return;
        }

        void Apply()
        {
            if (generation != _rowEpgGeneration)
            {
                return;
            }

            foreach (var channel in channels)
            {
                if (found.TryGetValue(channel.Id, out var programme))
                {
                    _nowProgrammes[channel.Id] = programme;
                }
                else
                {
                    _nowProgrammes.Remove(channel.Id);
                }
            }

            RefreshRowProgrammeTexts(DateTimeOffset.UtcNow);
        }

        if (Dispatcher.CheckAccess())
        {
            Apply();
        }
        else
        {
            await Dispatcher.InvokeAsync(Apply);
        }
    }

    private void OnRowEpgTimerTick(object? sender, EventArgs e)
    {
        if (_nowProgrammes.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_nowProgrammes.Values.Any(programme => programme.EndUtc <= now))
        {
            // A programme ended: re-read the batch (Mobile re-reads ended rows on tick).
            RequestRowProgrammes(_rowChannels.ToList());
            return;
        }

        RefreshRowProgrammeTexts(now);
    }

    private void RefreshRowProgrammeTexts(DateTimeOffset now)
    {
        foreach (var (id, (text, bar)) in _rowProgrammeViews)
        {
            if (!_nowProgrammes.TryGetValue(id, out var programme) || programme.EndUtc <= programme.StartUtc)
            {
                text.Visibility = Visibility.Collapsed;
                bar.Visibility = Visibility.Collapsed;
                continue;
            }

            text.Text = FormatRowProgramme(programme, now);
            text.Visibility = Visibility.Visible;
            var span = Math.Max(1d, (programme.EndUtc - programme.StartUtc).TotalMinutes);
            bar.Value = Math.Clamp((now - programme.StartUtc).TotalMinutes / span * 100, 0, 100);
            bar.Visibility = Visibility.Visible;
        }
    }

    /// <summary>"{title} · {duration} left" (Mobile LiveChannelRow now-line):
    /// remaining minutes are ceiling-rounded, duration as "34 min" / "1 h 05 min".</summary>
    private static string FormatRowProgramme(Programme programme, DateTimeOffset now)
    {
        var leftMs = Math.Max(0, (programme.EndUtc - now).TotalMilliseconds);
        var minutes = (long)((leftMs + 59_999) / 60_000);
        var duration = minutes >= 60
            ? string.Create(CultureInfo.InvariantCulture, $"{minutes / 60} h {minutes % 60:00} min")
            : string.Create(CultureInfo.InvariantCulture, $"{minutes} min");
        return $"{programme.Title} · {T.Get("Live.TimeLeft", duration)}";
    }

    // Arrow keys move between the visible channel rows in display order (the same
    // list-mode pattern as MoviesView.OnCardKeyDown); focusing the target presents it
    // in the preview pane via the existing GotKeyboardFocus handler. Tab order,
    // Enter/Space activation and the ChannelRequested contract are unchanged.
    private void OnChannelKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var delta = e.Key switch
        {
            Key.Up or Key.Left => -1,
            Key.Down or Key.Right => 1,
            _ => 0,
        };
        if (delta == 0 || sender is not Button current)
        {
            return;
        }

        var visible = _branches.Where(branch => branch.Level == 2)
            .SelectMany(branch => branch.ChannelButtons)
            .Where(button => button.IsVisible)
            .ToList();
        var index = visible.IndexOf(current);
        var target = index + delta;
        if (index < 0 || target < 0 || target >= visible.Count)
        {
            return;
        }

        e.Handled = true;
        var next = visible[target];
        next.BringIntoView();
        next.Focus();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        LiveSearchPlaceholder.Visibility = string.IsNullOrEmpty(LiveSearchBox.Text)
            ? Visibility.Visible
            : Visibility.Collapsed;
        ApplySearch(LiveSearchBox.Text);
    }

    /// <summary>Filters the already-built tree by channel name/number. Clearing the query
    /// restores the depth-driven expansion via SetDepth.</summary>
    private void ApplySearch(string? query)
    {
        var searching = !string.IsNullOrWhiteSpace(query);
        var needle = query?.Trim() ?? string.Empty;
        foreach (var branch in _branches.Where(branch => branch.Level == 2))
        {
            if (searching)
            {
                var matches = branch.OrderedChannels.Where(channel =>
                    channel.Name.Contains(needle, StringComparison.OrdinalIgnoreCase)
                    || ChannelNumberOf(channel.Channel)?.Contains(needle, StringComparison.OrdinalIgnoreCase) == true)
                    .ToList();
                branch.SearchMatches = matches;
                var any = matches.Count > 0;
                branch.SearchHasMatches = any;
                branch.Header.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                branch.Host.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                branch.Chevron.Data = any ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
                if (any)
                {
                    if (branch.ChannelsMaterialized && !branch.MaterializedMatchesOnly)
                    {
                        // Full set already built: reuse it and just filter visibility.
                        var matchSet = new HashSet<Channel>(matches.Select(node => node.Channel));
                        foreach (var button in branch.ChannelButtons)
                        {
                            button.Visibility = matchSet.Contains((Channel)button.Tag)
                                ? Visibility.Visible
                                : Visibility.Collapsed;
                        }
                    }
                    else
                    {
                        // Matches-only materialization (rebuilt per query change).
                        RequestMaterialization(branch, force: branch.ChannelsMaterialized);
                        branch.LoadLogos();
                    }
                }
            }
            else
            {
                branch.SearchMatches = null;
                branch.SearchHasMatches = branch.OrderedChannels.Count > 0;
                branch.Header.Visibility = Visibility.Visible;
                if (branch.MaterializedMatchesOnly)
                {
                    if (branch.ChannelsMaterialized && branch.Host.Visibility == Visibility.Visible)
                    {
                        // Was expanded under search: rebuild the full set for the depth pass below.
                        RequestMaterialization(branch, force: true);
                    }
                    else if (branch.ChannelsMaterialized)
                    {
                        ClearBranchChannels(branch);
                    }
                }
                else if (branch.ChannelsMaterialized)
                {
                    foreach (var button in branch.ChannelButtons)
                    {
                        button.Visibility = Visibility.Visible;
                    }
                }
            }
        }

        foreach (var source in _branches.Where(branch => branch.Level == 1))
        {
            var anyChild = _branches.Any(branch =>
                branch.Level == 2 && ReferenceEquals(branch.Parent, source) && branch.SearchHasMatches);
            source.Header.Visibility = !searching || anyChild ? Visibility.Visible : Visibility.Collapsed;
            if (searching)
            {
                source.Host.Visibility = anyChild ? Visibility.Visible : Visibility.Collapsed;
                source.Chevron.Data = anyChild ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
            }
        }

        if (!searching)
        {
            SetDepth(_depth);
        }
        else
        {
            UpdateCrumbChevrons();
        }
    }

    private void OnSortClick(object sender, RoutedEventArgs e)
    {
        _sortAlpha = !_sortAlpha;
        SortLabel.Text = T.Get(_sortAlpha ? "Live.SortAlpha" : "Live.SortProvider");
        if (_lastProviders is not null)
        {
            SetProviders(_lastProviders, _lastOrder);
        }
    }

    private void OnGuideClick(object sender, RoutedEventArgs e) => GuideRequested?.Invoke(this, EventArgs.Empty);

    private bool IsFavoriteChannel(Channel channel) =>
        IsFavorite?.Invoke(channel) == true;

    /// <summary>Re-reads the shell favourite set (published after the tree may already exist).</summary>
    public void RefreshFavoriteStars()
    {
        foreach (var (star, channel) in _favoriteStars)
        {
            star.Visibility = IsFavoriteChannel(channel) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ToggleFavorite(Channel channel)
    {
        if (FavoriteChanged is null)
        {
            return;
        }

        var favorite = !IsFavoriteChannel(channel);
        FavoriteChanged(channel, favorite);
        foreach (var (star, starred) in _favoriteStars)
        {
            if (ReferenceEquals(starred, channel) || starred.Id == channel.Id)
            {
                star.Visibility = favorite ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    private void OnChannelClicked(object sender, RoutedEventArgs e)
    {
        if (((Button)sender).Tag is Channel channel)
        {
            ChannelRequested?.Invoke(this, channel);
        }
    }

    private bool IsSearching() => !string.IsNullOrWhiteSpace(LiveSearchBox.Text);

    private (IReadOnlyList<ChannelNode> Sequence, bool MatchesOnly) CurrentSequence(LiveBranch branch) =>
        IsSearching() && branch.SearchMatches is not null
            ? (branch.SearchMatches, true)
            : (branch.OrderedChannels, false);

    private void ClearBranchChannels(LiveBranch branch)
    {
        branch.MaterializeGeneration++;
        foreach (var button in branch.ChannelButtons)
        {
            branch.ContentPanel.Children.Remove(button);
            if (button.Tag is Channel channel)
            {
                _rowProgrammeViews.Remove(channel.Id);
                _rowChannels.RemoveAll(item => item.Id == channel.Id);
                _nowProgrammes.Remove(channel.Id);
            }
        }

        foreach (var number in branch.NumberBlocks)
        {
            _numberBlocks.RemoveAll(entry => ReferenceEquals(entry.Block, number));
        }

        foreach (var (star, _) in branch.FavoriteStars)
        {
            _favoriteStars.RemoveAll(entry => ReferenceEquals(entry.Star, star));
        }

        branch.ChannelButtons.Clear();
        branch.NumberBlocks.Clear();
        branch.FavoriteStars.Clear();
        branch.ResetLogos();
        branch.ChannelsMaterialized = false;
        branch.MaterializationComplete = false;
        branch.MaterializedMatchesOnly = false;
    }

    /// <summary>
    /// Builds the channel Buttons of one category, in Dispatcher chunks for large categories so
    /// expansion never freezes the UI for the whole build. Small sequences finish synchronously.
    /// A generation counter abandons superseded/cleared materializations.
    /// </summary>
    private async Task MaterializeChannelsAsync(
        LiveBranch branch, IReadOnlyList<ChannelNode> sequence, bool matchesOnly, bool force = false)
    {
        if (branch.ChannelsMaterialized && branch.MaterializationComplete && !force)
        {
            return;
        }

        if (branch.ChannelsMaterialized)
        {
            ClearBranchChannels(branch);
        }

        var generation = ++branch.MaterializeGeneration;
        branch.ChannelsMaterialized = true;
        branch.MaterializationComplete = false;
        branch.MaterializedMatchesOnly = matchesOnly;

        const int chunkSize = 100;
        for (var start = 0; start < sequence.Count; start += chunkSize)
        {
            if (generation != branch.MaterializeGeneration)
            {
                return;
            }

            var end = Math.Min(start + chunkSize, sequence.Count);
            for (var index = start; index < end; index++)
            {
                AddChannel(branch.ContentPanel, sequence[index], branch);
            }

            if (end < sequence.Count)
            {
                await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
            }
        }

        if (generation == branch.MaterializeGeneration)
        {
            branch.MaterializationComplete = true;
            branch.LoadLogos();
            RequestRowProgrammes(sequence.Select(node => node.Channel).ToList());
        }
    }

    private void RequestMaterialization(LiveBranch branch, bool force = false)
    {
        if (branch.Level != 2)
        {
            return;
        }

        var (sequence, matchesOnly) = CurrentSequence(branch);
        _ = MaterializeChannelsAsync(branch, sequence, matchesOnly, force);
    }

    private void OnSourceCrumbClick(object sender, RoutedEventArgs e) => SetDepth(1);

    private void OnCategoryCrumbClick(object sender, RoutedEventArgs e) => SetDepth(2);

    private void OnChannelCrumbClick(object sender, RoutedEventArgs e) => SetDepth(3);

    /// <summary>Collapses or expands only the clicked source/category row.</summary>
    private void Toggle(LiveBranch branch)
    {
        var expanded = branch.Host.Visibility == Visibility.Visible;
        if (expanded && branch.Level == 2)
        {
            // Stop any in-flight chunked materialization of the category being collapsed.
            branch.MaterializeGeneration++;
        }

        branch.Host.Visibility = expanded ? Visibility.Collapsed : Visibility.Visible;
        branch.Chevron.Data = expanded ? OwnTVIcons.ChevronRight : OwnTVIcons.ChevronDown;
        if (!expanded)
        {
            if (branch.Level == 2)
            {
                RequestMaterialization(branch);
            }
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
            if (!expanded && branch.Level == 2)
            {
                branch.MaterializeGeneration++;
            }

            branch.Host.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
            branch.Chevron.Data = expanded ? OwnTVIcons.ChevronDown : OwnTVIcons.ChevronRight;
            if (expanded)
            {
                if (branch.Level == 2)
                {
                    RequestMaterialization(branch);
                }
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
