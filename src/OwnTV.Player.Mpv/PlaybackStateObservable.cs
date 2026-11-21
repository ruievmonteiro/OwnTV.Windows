using OwnTV.Application.Ports;

namespace OwnTV.Player.Mpv;

internal sealed class PlaybackStateObservable : IObservable<PlaybackState>
{
    private readonly object _gate = new();
    private readonly List<IObserver<PlaybackState>> _observers = new();

    public IDisposable Subscribe(IObserver<PlaybackState> observer)
    {
        ArgumentNullException.ThrowIfNull(observer);

        lock (_gate)
        {
            _observers.Add(observer);
        }

        return new Subscription(this, observer);
    }

    internal void Publish(PlaybackState state)
    {
        IObserver<PlaybackState>[] observers;
        lock (_gate)
        {
            observers = _observers.ToArray();
        }

        foreach (var observer in observers)
        {
            observer.OnNext(state);
        }
    }

    private sealed class Subscription(PlaybackStateObservable owner, IObserver<PlaybackState> observer) : IDisposable
    {
        public void Dispose()
        {
            lock (owner._gate)
            {
                owner._observers.Remove(observer);
            }
        }
    }
}
