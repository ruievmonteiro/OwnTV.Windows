using System.Reflection;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;

[assembly: InternalsVisibleTo("OwnTV.Desktop.App.Tests")]

namespace OwnTV.Desktop.App.Views;

/// <summary>
/// Global mouse Back-button (XButton1) support: pressing XButton1 executes the currently
/// available, explicitly marked back button of the active visual context exactly as if that
/// button had been clicked. No second navigation implementation is introduced; the original
/// Click / ICommand pipeline of the chosen button runs once (see ExecuteButton).
///
/// A button opts in with the attached properties, never by caption, name or IsCancel:
///   BackNavigation.IsBackButton="True"  BackNavigation.Priority="90"
/// Buttons created in code call <see cref="SetIsBackButton"/> at construction.
///
/// Resolution is scoped to the visual tree that received the press (a Window, a Popup tree,
/// or a detached tree in tests), so a modal dialog's press can never reach the window below
/// it, and a Popup press (Player overlay) can never reach the shell below the Popup.
/// Inside the scope, only visible/enabled marked buttons compete; the winner is chosen by
/// explicit <see cref="PriorityProperty"/> first, then by depth in the tree, then by
/// deterministic tree order. Priorities used by the inventory:
///   100 overlay/dialog dismiss (Settings sheet, ChannelChoiceWindow close)
///    90 inner panel/sub-view return (Player panels, Guide details, Sports game/multiview,
///       Settings profile edit, Downloads overlay)
///    80 detail sub-view return (MovieDetail)
///    60 Player exit (also outranks shell buttons underneath the full-screen player)
///    50 section return (Settings leaf/group, More leaf, Local sync)
///    10 root return to the previous menu (Settings root -> More)
/// Several marked buttons may be visible at once only within one context (e.g. the Settings
/// leaf shows both its section back at 50 and the root back at 10); priority picks the
/// nearest simulated step back. Not marked, by design: Previous/Next, rewind, month
/// navigation, operation Cancel buttons, app/window close, and forward tree rows.
/// </summary>
public static class BackNavigation
{
    /// <summary>Overlay or dialog dismiss returning to the view underneath.</summary>
    public const int OverlayPriority = 100;

    /// <summary>Return from an inner panel or sub-view to its host view.</summary>
    public const int PanelPriority = 90;

    /// <summary>Return from a detail sub-view covering its list.</summary>
    public const int SubViewPriority = 80;

    /// <summary>Player exit back to the view playback was launched from.</summary>
    public const int PlayerPriority = 60;

    /// <summary>Return from a settings leaf/group or More leaf to its parent menu.</summary>
    public const int SectionPriority = 50;

    /// <summary>Return from a root page to the previous shell menu.</summary>
    public const int MenuPriority = 10;

    public static readonly DependencyProperty IsBackButtonProperty = DependencyProperty.RegisterAttached(
        "IsBackButton",
        typeof(bool),
        typeof(BackNavigation),
        new PropertyMetadata(false));

    public static readonly DependencyProperty PriorityProperty = DependencyProperty.RegisterAttached(
        "Priority",
        typeof(int),
        typeof(BackNavigation),
        new PropertyMetadata(SectionPriority));

    private static readonly object Gate = new();
    private static bool _registered;

    public static void SetIsBackButton(DependencyObject element, bool value) =>
        element.SetValue(IsBackButtonProperty, value);

    public static bool GetIsBackButton(DependencyObject element) =>
        element.GetValue(IsBackButtonProperty) is true;

    public static void SetPriority(DependencyObject element, int value) =>
        element.SetValue(PriorityProperty, value);

    public static int GetPriority(DependencyObject element) =>
        element.GetValue(PriorityProperty) is int priority ? priority : SectionPriority;

    /// <summary>
    /// Registers the single class handler for PreviewMouseDown on UIElement. A class handler
    /// applies to every Window (main, secondary and dialogs) and to every visual tree root,
    /// including Popup content trees, which are not visual descendants of their owner Window.
    /// Called once from application startup; safe to call again.
    /// </summary>
    public static void Register()
    {
        lock (Gate)
        {
            if (_registered)
            {
                return;
            }

            EventManager.RegisterClassHandler(
                typeof(UIElement),
                Mouse.PreviewMouseDownEvent,
                new MouseButtonEventHandler(OnPreviewMouseDown),
                handledEventsToo: true);
            _registered = true;
        }
    }

    private static void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || e.Source is not DependencyObject source)
        {
            return;
        }

        if (ProcessBackPress(sender, source, e.ChangedButton, e.ButtonState))
        {
            e.Handled = true;
        }
    }

    /// <summary>Only a pressed XButton1 is a back press; XButton2 and other buttons never are.</summary>
    internal static bool IsBackPress(MouseButton changedButton, MouseButtonState buttonState) =>
        changedButton == MouseButton.XButton1 && buttonState == MouseButtonState.Pressed;

    /// <summary>
    /// Shared entry point for the class handler and for tests (a synthetic MouseButtonEventArgs
    /// cannot report Pressed, because ButtonState reads the physical OS button state).
    /// The tunneling route visits every ancestor; only the highest UIElement of the route
    /// (the tree root) resolves, so one press is resolved and executed exactly once.
    /// </summary>
    internal static bool ProcessBackPress(
        object sender,
        DependencyObject source,
        MouseButton changedButton,
        MouseButtonState buttonState)
    {
        if (!IsBackPress(changedButton, buttonState))
        {
            return false;
        }

        if (!ReferenceEquals(sender, HighestUiElement(source)))
        {
            return false;
        }

        return TryHandleBack(source);
    }

    /// <summary>
    /// Resolves the back button for the context containing <paramref name="source"/> and
    /// executes it once through its original pipeline. Returns false (and changes nothing)
    /// when the context has no eligible marked button.
    /// </summary>
    public static bool TryHandleBack(DependencyObject source)
    {
        var button = ResolveBackButton(source);
        if (button is null)
        {
            return false;
        }

        ExecuteButton(button);
        return true;
    }

    /// <summary>
    /// Finds the winning marked button in the same visual tree as <paramref name="source"/>:
    /// visible and enabled through its whole ancestor chain, highest priority, then deepest.
    /// </summary>
    public static ButtonBase? ResolveBackButton(DependencyObject source)
    {
        var root = GetRoot(source);
        if (root is null)
        {
            return null;
        }

        ButtonBase? best = null;
        var bestPriority = int.MinValue;
        var bestDepth = -1;
        foreach (var candidate in EnumerateTree(root))
        {
            if (candidate is not ButtonBase button || !GetIsBackButton(button))
            {
                continue;
            }

            if (!IsEligible(button, root))
            {
                continue;
            }

            var priority = GetPriority(button);
            var depth = DepthOf(button, root);
            if (priority > bestPriority || (priority == bestPriority && depth > bestDepth))
            {
                best = button;
                bestPriority = priority;
                bestDepth = depth;
            }
        }

        return best;
    }

    /// <summary>
    /// Executes the button's real click pipeline (Click handlers and ICommand with its
    /// CommandParameter and CanExecute check) exactly once.
    /// </summary>
    public static void ExecuteButton(ButtonBase button)
    {
        // ButtonBase.OnClick is the single native pipeline behind both a physical click and
        // ButtonAutomationPeer.InvokeCore: it raises Click and then executes the command
        // exactly once. The peer's IInvokeProvider type lives in UIAutomationProvider, which
        // this SDK-style project does not reference at compile time, so the same pipeline is
        // entered directly instead of raising Click and invoking the command separately.
        var onClick = typeof(ButtonBase).GetMethod(
            "OnClick",
            BindingFlags.Instance | BindingFlags.NonPublic);
        onClick?.Invoke(button, null);
    }

    private static bool IsEligible(ButtonBase button, DependencyObject root)
    {
        // The button and every ancestor up to the searched root must be Visible and enabled.
        // The whole chain is checked (not only IsVisible) so detached trees and collapsed
        // shell panels behave the same as presented trees.
        for (DependencyObject? current = button; current is not null; current = GetParent(current))
        {
            if (current is UIElement element &&
                (element.Visibility != Visibility.Visible || !element.IsEnabled))
            {
                return false;
            }

            if (ReferenceEquals(current, root))
            {
                break;
            }
        }

        return true;
    }

    private static DependencyObject? GetRoot(DependencyObject source)
    {
        DependencyObject? root = source;
        DependencyObject? parent;
        while ((parent = GetParent(root!)) is not null)
        {
            root = parent;
        }

        return root;
    }

    private static DependencyObject? HighestUiElement(DependencyObject source)
    {
        DependencyObject? highest = source is UIElement ? source : null;
        for (DependencyObject? current = GetParent(source); current is not null; current = GetParent(current))
        {
            if (current is UIElement)
            {
                highest = current;
            }
        }

        return highest;
    }

    private static int DepthOf(DependencyObject element, DependencyObject root)
    {
        var depth = 0;
        for (DependencyObject? current = element;
             current is not null && !ReferenceEquals(current, root);
             current = GetParent(current))
        {
            depth++;
        }

        return depth;
    }

    private static IEnumerable<DependencyObject> EnumerateTree(DependencyObject root)
    {
        var seen = new HashSet<DependencyObject>();
        var pending = new Stack<DependencyObject>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            yield return current;

            var children = new List<DependencyObject>();
            try
            {
                var visualCount = VisualTreeHelper.GetChildrenCount(current);
                for (var i = 0; i < visualCount; i++)
                {
                    children.Add(VisualTreeHelper.GetChild(current, i));
                }
            }
            catch (ArgumentException)
            {
                // Not a Visual/Visual3D node (e.g. a ContentElement); logical children below still apply.
            }

            try
            {
                foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
                {
                    if (!children.Contains(child))
                    {
                        children.Add(child);
                    }
                }
            }
            catch (InvalidOperationException)
            {
                // Element type has no logical tree (e.g. a plain Visual leaf).
            }

            // Push reversed so enumeration follows document order deterministically.
            for (var i = children.Count - 1; i >= 0; i--)
            {
                pending.Push(children[i]);
            }
        }
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        var visualParent = VisualTreeHelper.GetParent(element);
        if (visualParent is not null)
        {
            return visualParent;
        }

        try
        {
            return LogicalTreeHelper.GetParent(element);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }
}
