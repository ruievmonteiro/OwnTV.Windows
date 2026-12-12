using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using OwnTV.Desktop.App.Views;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Tests for the global mouse Back-button (XButton1) mechanism. WPF elements must be
/// created on an STA thread, so every test body runs through <see cref="RunSta{T}"/>.
/// A synthetic MouseButtonEventArgs cannot report ButtonState.Pressed (it reads the
/// physical OS state), so the press-recognition predicate is tested directly and the
/// class-handler path is tested with a Released synthetic press, which must be ignored.
/// </summary>
public sealed class BackNavigationTests
{
    [Theory]
    [InlineData(MouseButton.XButton1, MouseButtonState.Pressed, true)]
    [InlineData(MouseButton.XButton1, MouseButtonState.Released, false)]
    [InlineData(MouseButton.XButton2, MouseButtonState.Pressed, false)]
    [InlineData(MouseButton.XButton2, MouseButtonState.Released, false)]
    [InlineData(MouseButton.Left, MouseButtonState.Pressed, false)]
    [InlineData(MouseButton.Right, MouseButtonState.Pressed, false)]
    public void IsBackPress_OnlyPressedXButton1(
        MouseButton changedButton,
        MouseButtonState buttonState,
        bool expected) =>
        // Pure enum predicate; no STA thread needed.
        Assert.Equal(expected, BackNavigation.IsBackPress(changedButton, buttonState));

    [Fact]
    public void Press_ExecutesMarkedButtonOnce() =>
        RunSta(() =>
        {
            var clicks = 0;
            var button = BackButton(BackNavigation.SectionPriority, () => clicks++);
            var source = new TextBlock { Text = "content" };
            var root = RootWith(new StackPanel { Children = { button } }, source);

            var handled = BackNavigation.ProcessBackPress(
                root, source, MouseButton.XButton1, MouseButtonState.Pressed);

            Assert.True(handled);
            Assert.Equal(1, clicks);
        });

    [Fact]
    public void Press_FromNonRootSender_DoesNotExecuteAgain() =>
        RunSta(() =>
        {
            var clicks = 0;
            var button = BackButton(BackNavigation.SectionPriority, () => clicks++);
            var panel = new StackPanel { Children = { button } };
            var root = RootWith(panel);

            Assert.True(BackNavigation.ProcessBackPress(
                root, button, MouseButton.XButton1, MouseButtonState.Pressed));
            // The same press tunneling through inner elements must not re-execute.
            Assert.False(BackNavigation.ProcessBackPress(
                panel, button, MouseButton.XButton1, MouseButtonState.Pressed));
            Assert.Equal(1, clicks);
        });

    [Fact]
    public void XButton2AndLeftRight_Pressed_DoNotExecute() =>
        RunSta(() =>
        {
            var clicks = 0;
            var button = BackButton(BackNavigation.SectionPriority, () => clicks++);
            var root = RootWith(button);

            Assert.False(BackNavigation.ProcessBackPress(
                root, button, MouseButton.XButton2, MouseButtonState.Pressed));
            Assert.False(BackNavigation.ProcessBackPress(
                root, button, MouseButton.Left, MouseButtonState.Pressed));
            Assert.False(BackNavigation.ProcessBackPress(
                root, button, MouseButton.Right, MouseButtonState.Pressed));
            Assert.Equal(0, clicks);
        });

    [Fact]
    public void NoMarkedButton_NoExecution() =>
        RunSta(() =>
        {
            var clicks = 0;
            var plain = new Button();
            plain.Click += (_, _) => clicks++;
            var root = RootWith(plain);

            Assert.False(BackNavigation.ProcessBackPress(
                root, plain, MouseButton.XButton1, MouseButtonState.Pressed));
            Assert.Equal(0, clicks);
        });

    [Fact]
    public void CollapsedButton_Ignored_LowerPriorityVisibleButtonWins() =>
        RunSta(() =>
        {
            var overlayClicks = 0;
            var sectionClicks = 0;
            var overlay = BackButton(BackNavigation.OverlayPriority, () => overlayClicks++);
            overlay.Visibility = Visibility.Collapsed;
            var section = BackButton(BackNavigation.SectionPriority, () => sectionClicks++);
            var root = RootWith(overlay, section);

            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(0, overlayClicks);
            Assert.Equal(1, sectionClicks);
        });

    [Fact]
    public void HiddenButton_Ignored() =>
        RunSta(() =>
        {
            var clicks = 0;
            var hidden = BackButton(BackNavigation.OverlayPriority, () => clicks++);
            hidden.Visibility = Visibility.Hidden;
            var root = RootWith(hidden);

            Assert.False(BackNavigation.TryHandleBack(root));
            Assert.Equal(0, clicks);
        });

    [Fact]
    public void DisabledButton_Ignored() =>
        RunSta(() =>
        {
            var clicks = 0;
            var disabled = BackButton(BackNavigation.OverlayPriority, () => clicks++);
            disabled.IsEnabled = false;
            var root = RootWith(disabled);

            Assert.False(BackNavigation.TryHandleBack(root));
            Assert.Equal(0, clicks);
        });

    [Fact]
    public void AncestorCollapsedOrDisabled_Ignored() =>
        RunSta(() =>
        {
            var clicks = 0;
            var inCollapsed = BackButton(BackNavigation.OverlayPriority, () => clicks++);
            var collapsedPanel = new StackPanel
            {
                Children = { inCollapsed },
                Visibility = Visibility.Collapsed,
            };
            var inDisabled = BackButton(BackNavigation.OverlayPriority, () => clicks++);
            var disabledPanel = new StackPanel
            {
                Children = { inDisabled },
                IsEnabled = false,
            };
            var root = RootWith(collapsedPanel, disabledPanel);

            Assert.False(BackNavigation.TryHandleBack(root));
            Assert.Equal(0, clicks);
        });

    [Fact]
    public void SeparateTrees_NeverCrossResolve() =>
        RunSta(() =>
        {
            // Simulates a modal dialog (or Popup) tree over the main window tree: a press
            // sourced in the top tree must never resolve to the tree underneath.
            var mainClicks = 0;
            var mainButton = BackButton(BackNavigation.OverlayPriority, () => mainClicks++);
            var mainRoot = RootWith(mainButton);

            var dialogClicks = 0;
            var dialogButton = BackButton(BackNavigation.MenuPriority, () => dialogClicks++);
            var dialogRoot = RootWith(dialogButton);

            Assert.Same(dialogButton, BackNavigation.ResolveBackButton(dialogButton));
            Assert.Same(mainButton, BackNavigation.ResolveBackButton(mainButton));
            Assert.True(BackNavigation.TryHandleBack(dialogButton));
            Assert.Equal(1, dialogClicks);
            Assert.Equal(0, mainClicks);
        });

    [Fact]
    public void ClickAndCommand_BothExecuteOnce_WithParameter() =>
        RunSta(() =>
        {
            var clicks = 0;
            var command = new RecordingCommand(canExecute: true);
            var button = BackButton(
                BackNavigation.SectionPriority,
                () => clicks++,
                command,
                "parameter-42");
            var root = RootWith(button);

            Assert.True(BackNavigation.TryHandleBack(root));

            Assert.Equal(1, clicks);
            Assert.Equal(1, command.ExecuteCount);
            Assert.Equal("parameter-42", command.LastParameter);
        });

    [Fact]
    public void CommandThatCannotExecute_NoExecution() =>
        RunSta(() =>
        {
            var clicks = 0;
            var command = new RecordingCommand(canExecute: false);
            var button = BackButton(
                BackNavigation.SectionPriority,
                () => clicks++,
                command);
            var root = RootWith(button);

            // A button whose command cannot execute is disabled, exactly as for a
            // physical click, so it is not an eligible back target at all.
            Assert.False(BackNavigation.TryHandleBack(root));
            Assert.Equal(0, command.ExecuteCount);
            Assert.Equal(0, clicks);
        });

    [Fact]
    public void OverlayBeatsSectionBeatsMenu() =>
        RunSta(() =>
        {
            var overlayClicks = 0;
            var sectionClicks = 0;
            var menuClicks = 0;
            var overlay = BackButton(BackNavigation.OverlayPriority, () => overlayClicks++);
            var section = BackButton(BackNavigation.SectionPriority, () => sectionClicks++);
            var menu = BackButton(BackNavigation.MenuPriority, () => menuClicks++);
            var root = RootWith(section, menu, new Grid { Children = { overlay } });

            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(1, overlayClicks);
            Assert.Equal(0, sectionClicks);
            Assert.Equal(0, menuClicks);

            overlay.Visibility = Visibility.Collapsed;
            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(1, sectionClicks);
            Assert.Equal(0, menuClicks);
        });

    [Fact]
    public void PanelBeatsPlayerBack_AndSubViewBeatsSection() =>
        RunSta(() =>
        {
            var panelClicks = 0;
            var panelClose = BackButton(BackNavigation.PanelPriority, () => panelClicks++);
            var playerBack = BackButton(BackNavigation.PlayerPriority, () => panelClicks += 100);
            var root = RootWith(playerBack, new StackPanel { Children = { panelClose } });

            Assert.Same(panelClose, BackNavigation.ResolveBackButton(root));
            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(1, panelClicks);

            var subViewClicks = 0;
            var subView = BackButton(BackNavigation.SubViewPriority, () => subViewClicks++);
            var section = BackButton(BackNavigation.SectionPriority, () => subViewClicks += 100);
            var root2 = RootWith(section, subView);

            Assert.Same(subView, BackNavigation.ResolveBackButton(root2));
        });

    [Fact]
    public void SamePriority_DeeperButtonWins() =>
        RunSta(() =>
        {
            var shallow = BackButton(BackNavigation.SectionPriority);
            var deep = BackButton(BackNavigation.SectionPriority);
            var root = RootWith(shallow, new StackPanel { Children = { new StackPanel { Children = { deep } } } });

            Assert.Same(deep, BackNavigation.ResolveBackButton(root));
        });

    [Fact]
    public void SportsPanels_OnlyVisiblePanelResolves() =>
        RunSta(() =>
        {
            var gameClicks = 0;
            var multiviewClicks = 0;
            var gameBack = BackButton(BackNavigation.PanelPriority, () => gameClicks++);
            var multiviewBack = BackButton(BackNavigation.PanelPriority, () => multiviewClicks++);
            var gamePanel = new StackPanel { Children = { gameBack } };
            var multiviewPanel = new StackPanel
            {
                Children = { multiviewBack },
                Visibility = Visibility.Collapsed,
            };
            var root = RootWith(gamePanel, multiviewPanel);

            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(1, gameClicks);
            Assert.Equal(0, multiviewClicks);

            gamePanel.Visibility = Visibility.Collapsed;
            multiviewPanel.Visibility = Visibility.Visible;
            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(1, multiviewClicks);
        });

    [Fact]
    public void RaisedPreviewMouseDown_ReleasedSyntheticPress_IsIgnored() =>
        RunSta(() =>
        {
            BackNavigation.Register();
            var clicks = 0;
            var button = BackButton(BackNavigation.SectionPriority, () => clicks++);
            var source = new TextBlock { Text = "content" };
            _ = RootWith(button, source);

            // ButtonState reads the physical OS state (Released here), so the real class
            // handler must ignore this synthetic press and not mark it handled.
            var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.XButton1)
            {
                RoutedEvent = Mouse.PreviewMouseDownEvent,
            };
            source.RaiseEvent(args);

            Assert.Equal(0, clicks);
            Assert.False(args.Handled);
        });

    [Fact]
    public void DynamicallyCreatedButton_IsRecognized() =>
        RunSta(() =>
        {
            // Mirrors the C# construction pattern used for runtime-created buttons
            // (e.g. the Settings profile editor back button).
            var clicks = 0;
            var panel = new StackPanel();
            var button = new Button { Height = 34, MinWidth = 170 };
            BackNavigation.SetIsBackButton(button, true);
            BackNavigation.SetPriority(button, BackNavigation.PanelPriority);
            button.Click += (_, _) => clicks++;
            panel.Children.Add(button);
            var root = RootWith(panel);

            Assert.True(BackNavigation.TryHandleBack(root));
            Assert.Equal(1, clicks);
        });

    private static Button BackButton(
        int priority,
        Action? onClick = null,
        ICommand? command = null,
        object? commandParameter = null)
    {
        var button = new Button { Content = "Back" };
        BackNavigation.SetIsBackButton(button, true);
        BackNavigation.SetPriority(button, priority);
        if (onClick is not null)
        {
            button.Click += (_, _) => onClick();
        }

        if (command is not null)
        {
            button.Command = command;
            button.CommandParameter = commandParameter;
        }

        return button;
    }

    private static Grid RootWith(params UIElement[] children)
    {
        var root = new Grid();
        foreach (var child in children)
        {
            root.Children.Add(child);
        }

        return root;
    }

    private static void RunSta(Action action) =>
        RunSta(() =>
        {
            action();
            return true;
        });

    private static T RunSta<T>(Func<T> action)
    {
        T? result = default;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }

        return result!;
    }

    private sealed class RecordingCommand(bool canExecute) : ICommand
    {
        public int ExecuteCount { get; private set; }

        public object? LastParameter { get; private set; }

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => canExecute;

        public void Execute(object? parameter)
        {
            ExecuteCount++;
            LastParameter = parameter;
        }
    }
}
