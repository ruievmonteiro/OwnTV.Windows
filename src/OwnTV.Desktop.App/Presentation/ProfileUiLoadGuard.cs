using OwnTV.Application.Vod;

namespace OwnTV.Desktop.App.Presentation;

/// <summary>
/// Guards one asynchronous profile UI load against stale publication. Every operation begun
/// through this instance gets a fresh monotonic generation and captures the effective profile
/// context; only the latest operation may publish, and only while the window is open, the
/// lifetime token is not cancelled, and the captured context still matches the current one.
/// Success and failure are both rejected when stale. Each unrelated load owns its own guard.
/// </summary>
internal sealed class ProfileUiLoadGuard
{
    private long _generation;

    public async Task RunAsync<T>(
        Func<ProfileContext> captureContext,
        Func<ProfileContext, CancellationToken, Task<T>> loadAsync,
        Func<T, bool> isConsistent,
        Action<T> publish,
        Action publishFallback,
        Func<bool> isClosed,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(captureContext);
        ArgumentNullException.ThrowIfNull(loadAsync);
        ArgumentNullException.ThrowIfNull(isConsistent);
        ArgumentNullException.ThrowIfNull(publish);
        ArgumentNullException.ThrowIfNull(publishFallback);
        ArgumentNullException.ThrowIfNull(isClosed);

        var generation = Interlocked.Increment(ref _generation);
        var context = captureContext();

        T result;
        try
        {
            result = await loadAsync(context, cancellationToken).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception)
        {
            if (IsCurrent(generation, context, captureContext, isClosed, cancellationToken))
            {
                publishFallback();
            }

            return;
        }

        if (!IsCurrent(generation, context, captureContext, isClosed, cancellationToken))
        {
            return;
        }

        if (!isConsistent(result))
        {
            return;
        }

        publish(result);
    }

    private bool IsCurrent(
        long generation,
        ProfileContext context,
        Func<ProfileContext> captureContext,
        Func<bool> isClosed,
        CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested
        && !isClosed()
        && Interlocked.Read(ref _generation) == generation
        && captureContext() == context;
}
