using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Global source-filter preferences on MobileDatabase (<c>windows_meta</c>, same keys as the legacy
/// settings table). Read side: <see cref="MobileCategoryVisibility" />.
/// </summary>
public sealed class MobileSourceFilterStore(MobileDatabase database) : ISourceFilterStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<SourceFilterPreferences> LoadAsync(CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var (pattern, showAll) = await MobileCategoryVisibility.ReadPreferencesAsync(connection, ct)
            .ConfigureAwait(false);
        return new SourceFilterPreferences(pattern ?? string.Empty, showAll);
    }

    public async Task SaveAsync(SourceFilterPreferences preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await UpsertAsync(conn, MobileCategoryVisibility.RegexKey, preferences.CategoryRegex, token)
                .ConfigureAwait(false);
            await UpsertAsync(conn, MobileCategoryVisibility.ShowHiddenKey,
                preferences.ShowHiddenCategories.ToString(), token).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
    }

    private static async Task UpsertAsync(
        Microsoft.Data.Sqlite.SqliteConnection connection,
        string key,
        string value,
        CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO windows_meta (`key`, `value`) VALUES ($key, $value)
            ON CONFLICT (`key`) DO UPDATE SET `value` = excluded.`value`;
            """).Bind("$key", key).Bind("$value", value);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
