using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using OwnTV.Desktop.App.Presentation;

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Root of Home content cards. Identical layout/behavior to the stack panel it replaces;
/// the only addition is an individual <see cref="AutomationPeer"/> so external
/// UIAutomation clients can observe and set real keyboard focus on the card itself.
/// Card-section metadata is attached to each row ScrollViewer and resolved by walking
/// visual ancestors in the peer, so identity never depends on card index or binding timing.
/// </summary>
public sealed class HomeContentCard : StackPanel
{
    /// <summary>Content-section id (“KeepWatching”, “FavoriteMovies”, …) attached to a row ScrollViewer.</summary>
    public static readonly DependencyProperty CardSectionProperty = DependencyProperty.RegisterAttached(
        "CardSection", typeof(string), typeof(HomeContentCard),
        new FrameworkPropertyMetadata(null));

    public static string? GetCardSection(DependencyObject obj) => (string?)obj.GetValue(CardSectionProperty);

    public static void SetCardSection(DependencyObject obj, string? value) => obj.SetValue(CardSectionProperty, value);

    protected override AutomationPeer OnCreateAutomationPeer() => new HomeContentCardAutomationPeer(this);

    // After a data reload the ItemsControl regenerates containers and reuses its item
    // AutomationPeers, whose cached children can still reference card peers of the previous
    // generation (removed elements: empty bounds, not focusable). Resetting this card's item
    // peer cache (deferred to Background, after generation settles) makes the provider
    // re-create peers for the current visual children and raise structure-changed events.
    // Automation-only: no layout, visual, or input behavior is affected.
    private bool _automationRefreshQueued;

    protected override void OnVisualParentChanged(DependencyObject oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        QueueAutomationRefresh();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        // Recycled containers whose DataContext changed to a different item must refresh too.
        if (e.Property == FrameworkElement.DataContextProperty && e.NewValue is HomeContentItem)
        {
            QueueAutomationRefresh();
        }
    }

    private void QueueAutomationRefresh()
    {
        var dispatcher = Dispatcher;
        if (_automationRefreshQueued || dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return;
        }

        _automationRefreshQueued = true;
        dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _automationRefreshQueued = false;
            RefreshItemAutomationPeer();
        }));
    }

    private void RefreshItemAutomationPeer()
    {
        try
        {
            ContentPresenter? presenter = null;
            ItemsControl? itemsControl = null;
            for (var current = VisualTreeHelper.GetParent(this); current is not null; current = VisualTreeHelper.GetParent(current))
            {
                presenter ??= current as ContentPresenter;
                if (current is ItemsControl ic)
                {
                    itemsControl = ic;
                    break;
                }
            }

            if (itemsControl is null)
            {
                return;
            }

            var itemsPeer = UIElementAutomationPeer.FromElement(itemsControl);
            var itemPeers = itemsPeer?.GetChildren();
            if (itemPeers is null || itemPeers.Count == 0)
            {
                return;
            }

            var index = presenter is null ? -1 : itemsControl.ItemContainerGenerator.IndexFromContainer(presenter);
            if (index >= 0 && index < itemPeers.Count)
            {
                itemPeers[index].ResetChildrenCache();
            }
            else
            {
                foreach (var peer in itemPeers)
                {
                    peer.ResetChildrenCache();
                }
            }
        }
        catch
        {
            // Automation refresh must never affect the UI; a missed refresh only delays
            // UIA visibility until the next data/template change triggers it again.
        }
    }
}

/// <summary>
/// Minimal peer for <see cref="HomeContentCard"/>. Keyboard-focus and bounding-rectangle
/// semantics are inherited from <see cref="UIElementAutomationPeer"/> (IsKeyboardFocusable,
/// HasKeyboardFocus and SetFocus delegate to the real WPF focus APIs and are not overridden).
/// The accessible Name is inherited from <see cref="FrameworkElementAutomationPeer"/>, which
/// reads the AutomationProperties.Name set in the template. No UIA patterns are advertised.
/// </summary>
internal sealed class HomeContentCardAutomationPeer : FrameworkElementAutomationPeer
{
    public HomeContentCardAutomationPeer(HomeContentCard owner) : base(owner) { }

    protected override string GetClassNameCore() => nameof(HomeContentCard);

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;

    /// <summary>
    /// Stable identity: “HomeContentCard|{Section}|{SHA-256 hex of canonical VodKey}”.
    /// The VodKey is hashed because provider NativeIds are arbitrary playlist/EPG strings and
    /// cannot be ruled out as carriers of URLs or sensitive tokens; nothing raw is exposed.
    /// Returns empty (never a misleading valid id) when section or item data is missing.
    /// </summary>
    protected override string GetAutomationIdCore()
    {
        if (Owner is not HomeContentCard card || card.Tag is not HomeContentItem item)
        {
            return string.Empty;
        }

        var section = FindSection(card);
        var key = item.ItemKey;
        if (string.IsNullOrEmpty(section) || string.IsNullOrWhiteSpace(key.NativeId))
        {
            return string.Empty;
        }

        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key.Value)));
        return $"HomeContentCard|{section}|{hash}";
    }

    private static string? FindSection(DependencyObject start)
    {
        for (var current = VisualTreeHelper.GetParent(start); current is not null; current = VisualTreeHelper.GetParent(current))
        {
            if (HomeContentCard.GetCardSection(current) is { Length: > 0 } section)
            {
                return section;
            }
        }

        return null;
    }
}
