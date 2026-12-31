using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Media;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Desktop.App.Theming;
using OwnTV.Desktop.App.Views;
using WpfApplication = System.Windows.Application;

namespace OwnTV.Desktop.App.Tests;

/// <summary>
/// Regression test for the buffering-spinner storyboard (found at the 19.8 real-HWND
/// picker gate): the <c>DoubleAnimation</c> inside the spinner's Loaded EventTrigger
/// targeted property "Angle" without a TargetName, so beginning the storyboard threw
/// <see cref="InvalidOperationException"/> ("Cannot resolve all property references in
/// the property path 'Angle'") on every real window load and the spinner never rotated.
/// Raising Loaded on the spinner path must begin the storyboard without throwing.
/// </summary>
public sealed class PlayerSpinnerStoryboardTests
{
    [Fact]
    public void BufferingSpinner_Loaded_BeginsStoryboardWithoutThrowing() => RunSta(() =>
    {
        EnsureApplicationResources();
        UiThemeService.Apply(new GeneralSettings());

        var view = new PlayerView(CreateServicesShell());
        var popup = Assert.IsType<System.Windows.Controls.Primitives.Popup>(view.FindName("PlayerOverlay"));
        var spinnerPath = FindVisualChildren<System.Windows.Shapes.Path>(popup.Child!)
            .First(p => p.RenderTransform is RotateTransform);

        // The Loaded EventTrigger lives on this Path; raising Loaded must begin
        // its storyboard (targeting the RotateTransform) without throwing.
        spinnerPath.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

        var spin = Assert.IsType<RotateTransform>(spinnerPath.RenderTransform);
        Assert.NotNull(spin.GetAnimationBaseValue(RotateTransform.AngleProperty));
    });

    private static AppServices CreateServicesShell()
    {
        var services = (AppServices)RuntimeHelpers.GetUninitializedObject(typeof(AppServices));
        typeof(AppServices).GetProperty(nameof(AppServices.GeneralSettings))!
            .SetValue(services, new GeneralSettings());
        return services;
    }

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

    private static WpfApplication? _application;

    private static void EnsureApplicationResources()
    {
        if (WpfApplication.Current is not null)
        {
            return;
        }

        var app = new OwnTV.Desktop.App.App();
        _application = app;
        app.InitializeComponent();
    }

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
                    var dispatcher = System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread);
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
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
    }
}
