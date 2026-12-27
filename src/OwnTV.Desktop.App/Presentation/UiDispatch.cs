using System.Windows.Threading;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Minimal WPF dispatcher marshalling for view event handlers. Runs inline when already on
/// the owning Dispatcher thread and otherwise queues without blocking the caller. Callbacks
/// scheduled against a shutting-down Dispatcher are dropped; callback exceptions are never
/// swallowed.
/// </summary>
internal static class UiDispatch
{
    public static void Post(Dispatcher dispatcher, Action action)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentNullException.ThrowIfNull(action);

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return;
        }

        try
        {
            // Same overload/priority as the previous MainWindow.OnUiThread implementation.
            dispatcher.BeginInvoke(action);
        }
        catch (InvalidOperationException) when (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            // Shutdown began between the state check and BeginInvoke; nothing can run anymore.
        }
    }
}
