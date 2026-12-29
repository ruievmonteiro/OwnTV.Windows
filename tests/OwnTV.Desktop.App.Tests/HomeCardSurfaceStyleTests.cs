using System;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using OwnTV.Core.Domain;
using OwnTV.Desktop.App.Presentation;
using OwnTV.Desktop.App.Views;
using Xunit;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Step 3B.6: Home card surface states (hover/focus parity with Android Stage cards).
/// Verifies the CardSurfaceStyle declaration deterministically without requiring a
/// real mouse/focus session.
/// </summary>
public sealed class HomeCardSurfaceStyleTests
{
    private static void RunSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
            finally
            {
                try
                {
                    var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
                    if (dispatcher is not null && !dispatcher.HasShutdownFinished)
                    {
                        dispatcher.InvokeShutdown();
                    }
                }
                catch (Exception ex)
                {
                    failure ??= ex;
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
        {
            ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }

    [Fact]
    public void CardSurfaceStyle_DeclaresHoverAndFocusTriggers() => RunSta(() =>
    {
        var view = new HomeView();
        var style = view.TryFindResource("CardSurfaceStyle") as Style;
        Assert.NotNull(style);
        Assert.Equal(typeof(Border), style.TargetType);

        var triggers = style.Triggers.OfType<Trigger>().ToList();
        Assert.Single(triggers);

        var hover = triggers.FirstOrDefault(t =>
            t.Property == UIElement.IsMouseOverProperty && Equals(t.Value, true));
        Assert.NotNull(hover);
        var hoverBackground = hover.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == Border.BackgroundProperty);
        Assert.NotNull(hoverBackground);
        Assert.NotNull(hoverBackground.Value);

        // The inner Border never holds keyboard focus (the HomeContentCard root does), so
        // the accent ring must bind to that ancestor's focus-within state, not to the
        // Border's own IsKeyboardFocused property trigger.
        var focusTrigger = Assert.Single(style.Triggers.OfType<DataTrigger>());
        Assert.True(Convert.ToBoolean(focusTrigger.Value));
        var focusBinding = Assert.IsType<Binding>(focusTrigger.Binding);
        Assert.Equal("IsKeyboardFocusWithin", focusBinding.Path?.Path);
        Assert.Equal(typeof(HomeContentCard), focusBinding.RelativeSource?.AncestorType);
        var focus = focusTrigger;
        var focusBorderBrush = focus.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == Border.BorderBrushProperty);
        var focusBorderThickness = focus.Setters.OfType<Setter>()
            .FirstOrDefault(s => s.Property == Border.BorderThicknessProperty);
        Assert.NotNull(focusBorderBrush);
        Assert.NotNull(focusBorderBrush.Value);
        Assert.NotNull(focusBorderThickness);
        var thickness = Assert.IsType<Thickness>(focusBorderThickness.Value);
        Assert.Equal(1d, thickness.Left);
        Assert.Equal(1d, thickness.Top);
        Assert.Equal(1d, thickness.Right);
        Assert.Equal(1d, thickness.Bottom);
    });

    private static HomeHeroItem Hero() =>
        new("E", "Hero", "M", "S", null, null, null, null,
            false, false, VodKind.Movie, 0, new VodKey(1, "hero-card-focus"));

    private static HomeContentItem Item(string nativeId) =>
        new(new VodKey(1, nativeId), "Item " + nativeId, "Sub", null, 0, 0,
            false, "", false, VodKind.Movie, false, null, null);

    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(DispatcherPriority.Loaded, () => { });

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed)
            {
                yield return typed;
            }

            foreach (var descendant in FindVisualChildren<T>(child))
            {
                yield return descendant;
            }
        }
    }

    /// <summary>
    /// Step 3B.6A: the card root (<see cref="HomeContentCard"/>, Focusable=True in every card
    /// template) is the real keyboard-focus owner, while <see cref="CardSurfaceStyle"/> is
    /// applied to its inner Border. Focusing the card must activate the accent border
    /// (BorderThickness 1) on that inner Border, and moving focus away must clear it.
    /// BorderThickness is the deterministic marker: it is a literal style value, unlike the
    /// BorderBrush, whose DynamicResource AccentBrush only resolves under the application.
    /// </summary>
    [Fact]
    public void CardFocus_ActivatesAccentBorderOnInternalBorder_AndClearsWhenFocusLeaves() => RunSta(() =>
    {
        var view = new HomeView { ShowMockChrome = false };
        view.Heroes = [Hero()];
        view.ContentRows = new HomeContentRows(
            [Item("kw-focus")],
            Array.Empty<HomeContentItem>(), Array.Empty<HomeContentItem>(),
            Array.Empty<HomeContentItem>(), Array.Empty<HomeContentItem>());
        var window = new Window
        {
            Content = view,
            Width = 520,
            Height = 420,
            Left = 10000,
            Top = 10000,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
        };
        window.Show();
        Pump();
        try
        {
            var card = FindVisualChildren<HomeContentCard>(view.KeepWatchingScrollViewer).Single();
            Assert.True(card.Focusable);
            Assert.Equal("kw-focus", ((HomeContentItem)card.Tag).ItemKey.NativeId);

            // First Border in DFS order is the template's surface Border (progress
            // track/fill Borders are nested inside it).
            var surface = FindVisualChildren<Border>(card).First();
            Assert.False(surface.Focusable);
            Assert.Equal(new Thickness(0), surface.BorderThickness);

            Assert.True(card.Focus());
            Pump();
            Assert.Same(card, Keyboard.FocusedElement);
            Assert.True(card.IsKeyboardFocused);
            Assert.False(surface.IsKeyboardFocused);
            Assert.Equal(new Thickness(1), surface.BorderThickness);

            Assert.True(view.HeroPlayButton.Focus());
            Pump();
            Assert.Same(view.HeroPlayButton, Keyboard.FocusedElement);
            Assert.False(card.IsKeyboardFocused);
            Assert.Equal(new Thickness(0), surface.BorderThickness);
        }
        finally { window.Close(); }
    });
}
