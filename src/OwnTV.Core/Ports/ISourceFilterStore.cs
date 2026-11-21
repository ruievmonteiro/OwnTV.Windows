namespace OwnTV.Core.Ports;

/// <summary>Global visibility preference for regex-hidden categories.</summary>
public sealed record SourceFilterPreferences(bool ShowHiddenCategories = false);

public interface ISourceFilterStore
{
    Task<SourceFilterPreferences> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(SourceFilterPreferences preferences, CancellationToken ct = default);
}
