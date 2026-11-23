namespace OwnTV.Application.Ports;

/// <summary>
/// Optional diagnostics sink for playback internals. Implementations must never throw:
/// logging is best-effort and must not change playback behaviour.
/// </summary>
public interface IPlaybackDiagnostics
{
    void Event(string name, string? detail = null);

    void Error(string name, Exception exception);
}
