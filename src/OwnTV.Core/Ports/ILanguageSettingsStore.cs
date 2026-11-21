namespace OwnTV.Core.Ports;

/// <summary>Persisted interface culture, e.g. <c>pt-PT</c> or <c>en-US</c>.</summary>
public sealed record LanguageSettings(string Culture);

public interface ILanguageSettingsStore
{
    Task<LanguageSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(LanguageSettings settings, CancellationToken ct = default);
}
