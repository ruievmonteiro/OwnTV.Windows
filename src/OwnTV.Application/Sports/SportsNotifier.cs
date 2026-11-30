using OwnTV.Core.Sports;

namespace OwnTV.Application.Sports;

/// <summary>Hands match alerts to the shell without tying the application layer to WPF.</summary>
public sealed class SportsNotifier : ISportsNotifier
{
    public event EventHandler<MatchAlert>? Alerted;

    public void Notify(MatchAlert alert) => Alerted?.Invoke(this, alert);
}
