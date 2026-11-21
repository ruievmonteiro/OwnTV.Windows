namespace OwnTV.Core.Ports;

/// <summary>Global visibility preferences for regex-hidden categories.</summary>
public sealed record SourceFilterPreferences(
    string CategoryRegex = "",
    bool ShowHiddenCategories = false);

public interface ISourceFilterStore
{
    Task<SourceFilterPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(SourceFilterPreferences preferences, CancellationToken ct = default);
}
