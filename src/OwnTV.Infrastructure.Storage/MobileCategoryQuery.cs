using OwnTV.Core.Domain;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="ICategoryQuery" />: LIVE categories only (the legacy categories table
/// held live categories; Room additionally stores MOVIE/SERIES categories, which
/// <see cref="MobileVodQuery" /> reads). Ordering by name preserves the Windows UI contract of
/// <c>SqliteCategoryQuery</c>; the Room provider <c>sortOrder</c> remains available through
/// <c>CategoryDao</c>. Visibility exclusion follows <see cref="MobileCategoryVisibility" />.
/// </summary>
public sealed class MobileCategoryQuery(MobileDatabase database) : ICategoryQuery
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<IReadOnlyList<Category>> ListAsync(long? sourceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await MobileCategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);
        var categories = await ReadAsync(connection, sourceId, ct).ConfigureAwait(false);
        return categories.Where(category => !excluded.Contains(category.Id)).ToList();
    }

    public Task<IReadOnlyList<Category>> ListAllAsync(long? sourceId, CancellationToken ct) =>
        ReadAsync(null, sourceId, ct);

    private async Task<IReadOnlyList<Category>> ReadAsync(
        Microsoft.Data.Sqlite.SqliteConnection? ownedConnection,
        long? sourceId,
        CancellationToken ct)
    {
        var connection = ownedConnection ?? await _database.OpenAsync(ct).ConfigureAwait(false);
        var ownsConnection = ownedConnection is null;
        try
        {
            var sql = sourceId is null
                ? "SELECT id, sourceId, name FROM categories WHERE mediaType = 'LIVE' ORDER BY name;"
                : "SELECT id, sourceId, name FROM categories WHERE mediaType = 'LIVE' AND sourceId = $source ORDER BY name;";
            await using var command = connection.Command(sql);
            if (sourceId is not null)
            {
                command.Parameters.AddWithValue("$source", sourceId.Value);
            }

            var categories = new List<Category>();
            await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                categories.Add(new Category(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetString(2)));
            }

            return categories;
        }
        finally
        {
            if (ownsConnection)
            {
                await connection.DisposeAsync().ConfigureAwait(false);
            }
        }
    }
}
