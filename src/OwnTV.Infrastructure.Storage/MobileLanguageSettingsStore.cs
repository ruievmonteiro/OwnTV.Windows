using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>MobileDatabase language-settings store (`app.language` in `windows_meta`); legacy semantics preserved verbatim.</summary>
public sealed class MobileLanguageSettingsStore(MobileDatabase database) : ILanguageSettingsStore
{
    public const string DefaultCulture = "en-US";
    private const string Key = "app.language";

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<LanguageSettings> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT `value` FROM windows_meta WHERE `key` = $key;
            """).Bind("$key", Key);

        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return new LanguageSettings(value as string is { Length: > 0 } culture ? culture : DefaultCulture);
    }

    public async Task SaveAsync(LanguageSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """).Bind("$key", Key).Bind("$value", settings.Culture);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
