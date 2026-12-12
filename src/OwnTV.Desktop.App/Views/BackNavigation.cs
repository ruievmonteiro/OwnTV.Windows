using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using Visual3D = System.Windows.Media.Media3D.Visual3D;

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
///
/// Presses over non-WPF surfaces of this process (the Player video HWND, and transparent
/// Popup pixels that fall through to it) never raise PreviewMouseDown, so a low-level
/// mouse hook additionally offers XButton1 presses there to
/// <see cref="NonVisualSurfacePressHandler"/> (registered by the shell for the Player).
/// A handled press is swallowed so the WPF route cannot execute it a second time;
/// anything else passes through untouched to the class handler above.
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

    private const int WhMouseLl = 14;
    private const int WmXButtonDown = 0x020B;
    private const int WmXButtonUp = 0x020C;

    private static readonly object Gate = new();
    private static readonly LowLevelMouseProc MouseProcInstance = MouseHookProc;
    private static bool _registered;
    private static IntPtr _mouseHook;
    private static bool _swallowedUpPending;

    /// <summary>
    /// Handles XButton1 presses over non-WPF surfaces of this process (Player video),
    /// returning true when the press was consumed as a back navigation. Set by the shell;
    /// null means such presses pass through to the normal WPF route.
    /// </summary>
    internal static Func<bool>? NonVisualSurfacePressHandler { get; set; }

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

            // The hook must be installed on a thread that keeps pumping messages for the
            // process lifetime (the UI thread in the app) and only sees XButton1 downs
            // over this process's surfaces; everything else passes through untouched.
            _mouseHook = SetWindowsHookEx(WhMouseLl, MouseProcInstance, GetModuleHandle(null), 0);
            if (_mouseHook == IntPtr.Zero)
            {
                Debug.WriteLine("BackNavigation: mouse hook failed; WPF route only.");
            }
        }
    }

    /// <summary>Removes the low-level mouse hook installed by <see cref="Register"/>.</summary>
    public static void Unregister()
    {
        lock (Gate)
        {
            if (_mouseHook != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_mouseHook);
                _mouseHook = IntPtr.Zero;
            }

            _registered = false;
            _swallowedUpPending = false;
        }
    }

    /// <summary>True when the hook should offer a press to the surface handler at all.</summary>
    internal static bool ShouldInterceptSurfacePress(
        bool isXButton1Down,
        bool overOwnProcessWindow,
        bool overSecondaryWindow) =>
        isXButton1Down && overOwnProcessWindow && !overSecondaryWindow;

    /// <summary>True when an X-button mouseData value identifies XButton1 (high word).</summary>
    internal static bool IsXButton1(uint mouseData) => (mouseData >> 16) == 1;

    private delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct HookPoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MsLlHookStruct
    {
        public HookPoint Pt;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public UIntPtr DwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(
        int idHook, LowLevelMouseProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(HookPoint pt);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    private static IntPtr MouseHookProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (wParam.ToInt32())
            {
                case WmXButtonDown when nCode >= 0:
                    var down = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                    if (TryHandleSurfacePress(down.Pt, IsXButton1(down.MouseData)))
                    {
                        _swallowedUpPending = true;
                        return new IntPtr(1);
                    }

                    break;
                case WmXButtonUp when nCode >= 0 && _swallowedUpPending:
                    var up = Marshal.PtrToStructure<MsLlHookStruct>(lParam);
                    if (IsXButton1(up.MouseData))
                    {
                        _swallowedUpPending = false;
                        return new IntPtr(1);
                    }

                    break;
            }
        }
        catch (Exception ex)
        {
            // A hook proc must never throw or block mouse input system-wide.
            Debug.WriteLine("BackNavigation mouse hook: " + ex.Message);
        }

        // Pass through to the next hook and the target window. CallNextHookProc is no
        // longer exported by user32 on current Windows, and for low-level hooks
        // returning 0 is the pass-through signal.
        return IntPtr.Zero;
    }

    private static bool TryHandleSurfacePress(HookPoint pt, bool isXButton1Down)
    {
        var hwnd = WindowFromPoint(pt);
        var overOwn = hwnd != IntPtr.Zero;
        if (overOwn)
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            overOwn = pid == (uint)Environment.ProcessId;
        }

        return ShouldInterceptSurfacePress(
                isXButton1Down,
                overOwn,
                overOwn && IsSecondaryWindow(hwnd))
            && NonVisualSurfacePressHandler?.Invoke() == true;
    }

    /// <summary>
    /// True when the point is over a secondary (dialog/modeless) window of this app, whose
    /// presses must keep flowing through the normal WPF route. Popup and video surfaces
    /// have no Window ancestor and therefore return false here.
    /// </summary>
    private static bool IsSecondaryWindow(IntPtr hwnd)
    {
        var source = HwndSource.FromHwnd(hwnd);
        if (source?.RootVisual is not DependencyObject rootVisual)
        {
            return false;
        }

        var window = Window.GetWindow(rootVisual);
        return window is not null && !ReferenceEquals(window, System.Windows.Application.Current?.MainWindow);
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
        // The button and every ancestor up to the searched root must be Visible and enabled,
        // and the ancestor walk must actually reach that root (a candidate from a foreign
        // visual tree, e.g. inside a Popup enumerated from the owner window, never does).
        // The whole chain is checked (not only IsVisible) so detached trees and collapsed
        // shell panels behave the same as presented trees.
        var reachedRoot = false;
        for (DependencyObject? current = button; current is not null; current = GetParent(current))
        {
            if (current is UIElement element &&
                (element.Visibility != Visibility.Visible || !element.IsEnabled))
            {
                return false;
            }

            if (ReferenceEquals(current, root))
            {
                reachedRoot = true;
                break;
            }
        }

        return reachedRoot;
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
        var treeRoot = VisualRootOf(root);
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
            // VisualTreeHelper only accepts Visual/Visual3D and throws otherwise
            // (InvalidOperationException, e.g. for a ColumnDefinition logical child of Grid).
            if (current is Visual or Visual3D)
            {
                try
                {
                    var visualCount = VisualTreeHelper.GetChildrenCount(current);
                    for (var i = 0; i < visualCount; i++)
                    {
                        children.Add(VisualTreeHelper.GetChild(current, i));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    // Exotic visual node; logical children below still apply.
                }
            }

            if (current is FrameworkElement or FrameworkContentElement)
            {
                try
                {
                    foreach (var child in LogicalTreeHelper.GetChildren(current).OfType<DependencyObject>())
                    {
                        // Prune logical-only leaves (ColumnDefinition, RowDefinition, ...)
                        // that can never contain a button; every path to a button goes
                        // through visuals or content elements. A logical Visual child whose
                        // visual root is a different tree (e.g. Popup content linked from
                        // its owner) is likewise pruned: enumeration never crosses a
                        // visual-tree boundary into a Popup, window or dialog.
                        var sameTree = child is not (Visual or Visual3D)
                            || ReferenceEquals(VisualRootOf(child), treeRoot);
                        if (child is Visual or Visual3D or ContentElement && sameTree && !children.Contains(child))
                        {
                            children.Add(child);
                        }
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    // Element type has no logical tree (e.g. a plain Visual leaf).
                }
            }

            // Push reversed so enumeration follows document order deterministically.
            for (var i = children.Count - 1; i >= 0; i--)
            {
                pending.Push(children[i]);
            }
        }
    }

    /// <summary>Topmost visual ancestor of an element, or null for non-visual objects.</summary>
    private static DependencyObject? VisualRootOf(DependencyObject element)
    {
        if (element is not (Visual or Visual3D))
        {
            return null;
        }

        var current = element;
        DependencyObject? parent;
        while ((parent = VisualTreeHelper.GetParent(current)) is not null)
        {
            current = parent;
        }

        return current;
    }

    private static DependencyObject? GetParent(DependencyObject element)
    {
        // Visual parents are authoritative: a Visual with no visual parent is the root of
        // its own tree (a Window, a PopupRoot, or a detached root) and the walk stops there.
        // Falling back to the logical parent at that point would cross visual-tree
        // boundaries (e.g. from Popup content into its owner window).
        // VisualTreeHelper.GetParent only accepts Visual/Visual3D and throws
        // InvalidOperationException for other DependencyObjects (e.g. ColumnDefinition,
        // whose logical parent is its Grid).
        if (element is Visual or Visual3D)
        {
            return VisualTreeHelper.GetParent(element);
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
