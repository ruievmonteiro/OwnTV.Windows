using OwnTV.Application.Ports;

namespace OwnTV.Desktop.App;

/// <summary>Routes playback internals to the existing bounded application log.</summary>
internal sealed class PlayerDiagnostics : IPlaybackDiagnostics
{
    public void Event(string name, string? detail = null) =>
        AppLogger.Log(string.IsNullOrWhiteSpace(detail)
            ? $"player/{name}"
            : $"player/{name} | {detail}");

    public void Error(string name, Exception exception) =>
        AppLogger.Log($"player/{name}", exception);
}
