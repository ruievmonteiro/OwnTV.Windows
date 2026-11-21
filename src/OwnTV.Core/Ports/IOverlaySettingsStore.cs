namespace OwnTV.Core.Ports;

/// <summary>Preferences for the player overlay, persisted in the settings table.</summary>
public sealed record OverlayPreferences(
    bool ClockEnabled,
    int ClockFontSize)
{
    public const int MinClockFontSize = 18;
    public const int MaxClockFontSize = 56;

    public static OverlayPreferences Default { get; } = new(
        ClockEnabled: true,
        ClockFontSize: 36);
}

public interface IOverlaySettingsStore
{
    Task<OverlayPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(OverlayPreferences preferences, CancellationToken ct = default);
}
