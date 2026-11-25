namespace OwnTV.Application.Vod;

/// <summary>Playback position reported by the player while a VOD item is open.</summary>
public sealed record VodPlaybackSnapshot(
    long PositionMs,
    long DurationMs,
    bool EndReached);
