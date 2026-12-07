using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Keyset-paginated channel reader. Ordering is (sort_key, source_id, native_id),
/// so <see cref="ChannelFilter.AfterKey"/> can resume exactly where the previous page stopped.
/// </summary>
public sealed class SqliteChannelQuery(StorageDatabase database) : IChannelQuery
{
    private const char CursorSeparator = '\u001F';

    private readonly StorageDatabase _database = database;

    public async IAsyncEnumerable<Channel> StreamAsync(
        ChannelFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var pageSize = Math.Clamp(filter.PageSize, 1, 10_000);
        var search = CatalogText.LikePattern(filter.Search);
        var after = Cursor.TryDecode(filter.AfterKey);

        while (true)
        {
            var (rows, next) = await ReadPageAsync(filter, search, after, pageSize, ct).ConfigureAwait(false);
            foreach (var row in rows)
            {
                yield return row.Channel;
            }

            if (next is null)
            {
                yield break;
            }

            after = next;
        }
    }

    public Task<IReadOnlyList<string>> ListEpgKeysAsync(CancellationToken ct = default) =>
        ListEpgKeysCoreAsync(null, ct);

    public Task<IReadOnlyList<string>> ListEpgKeysAsync(long sourceId, CancellationToken ct = default) =>
        ListEpgKeysCoreAsync(sourceId, ct);

    private async Task<IReadOnlyList<string>> ListEpgKeysCoreAsync(long? sourceId, CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await CategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        var sql = new StringBuilder("""
            SELECT DISTINCT CASE
                WHEN instr(native_id, '#') > 0 THEN substr(native_id, 1, instr(native_id, '#') - 1)
                ELSE native_id
            END AS epg_key
            FROM channels
            JOIN sources src ON src.id = source_id
            WHERE deleted = 0
              AND src.sync_live = 1
              AND instr(native_id, '#') > 0
            """);
        if (sourceId is not null)
        {
            sql.Append("\n  AND source_id = $source");
            command.Parameters.AddWithValue("$source", sourceId.Value);
        }

        CategoryVisibility.AppendExclusion(sql, command, excluded);
        sql.Append("\nORDER BY epg_key;");
        command.CommandText = sql.ToString();

        var keys = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            keys.Add(reader.GetString(0));
        }

        return keys;
    }

    public async Task<IReadOnlyList<GuideChannel>> ListGuideChannelsAsync(
        long? categoryId,
        string? search,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await CategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        var sql = new StringBuilder("""
            SELECT c.source_id, c.native_id, c.name, c.category_id, c.logo_url, c.stream_url, c.is_radio,
                   COALESCE(s.name, ''), COALESCE(cat.name, ''), c.drm_scheme
            FROM channels c
            LEFT JOIN sources s ON s.id = c.source_id
            LEFT JOIN categories cat ON cat.id = c.category_id
            WHERE c.deleted = 0
              AND s.sync_live = 1
              AND instr(c.native_id, '#') > 0
            """);
        CategoryVisibility.AppendExclusion(sql, command, excluded, "c");

        if (categoryId is not null)
        {
            sql.Append("\n  AND c.category_id = $category");
            command.Parameters.AddWithValue("$category", categoryId.Value);
        }

        if (search is not null)
        {
            sql.Append("\n  AND c.name_search LIKE $search ESCAPE '\\'");
            command.Parameters.AddWithValue("$search", CatalogText.LikePattern(search));
        }

        sql.Append("\nORDER BY c.sort_key, c.source_id, c.native_id;");
        command.CommandText = sql.ToString();

        var channels = new List<GuideChannel>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var nativeId = reader.GetString(1);
            var marker = nativeId.IndexOf('#');
            if (marker <= 0)
            {
                continue;
            }

            channels.Add(new GuideChannel(
                new ChannelId(reader.GetInt64(0), nativeId),
                reader.GetString(2),
                nativeId[..marker],
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetInt64(6) != 0,
                reader.GetString(7),
                reader.GetString(8),
                reader.IsDBNull(9) ? null : reader.GetString(9)));
        }

        return channels;
    }

    public async Task<IReadOnlyDictionary<string, string>> ListStalkerChannelIdsAsync(
        long sourceId,
        CancellationToken ct = default)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await CategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.CreateCommand();
        var sql = new StringBuilder("""
            SELECT native_id, stream_url
            FROM channels
            JOIN sources src ON src.id = source_id
            WHERE deleted = 0
              AND src.sync_live = 1
              AND source_id = $source
              AND instr(native_id, '#') > 0
              AND instr(stream_url, 'stalker:') = 1
            """);
        command.Parameters.AddWithValue("$source", sourceId);
        CategoryVisibility.AppendExclusion(sql, command, excluded);
        sql.Append(';');
        command.CommandText = sql.ToString();

        var ids = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1))
            {
                continue;
            }

            var nativeId = reader.GetString(0);
            var marker = nativeId.IndexOf('#');
            if (marker <= 0)
            {
                continue;
            }

            var streamUrl = reader.GetString(1);
            var newline = streamUrl.IndexOf('\n');
            var firstLine = (newline < 0 ? streamUrl : streamUrl[..newline]).Trim();
            const string prefix = "stalker:";
            if (!firstLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var id = firstLine[prefix.Length..].Trim();
            if (id.Length > 0)
            {
                ids[id] = nativeId[..marker];
            }
        }

        return ids;
    }

    private async Task<(List<ChannelRow> Rows, Cursor? Next)> ReadPageAsync(
        ChannelFilter filter,
        string? search,
        Cursor? after,
        int pageSize,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await CategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);
        await using var command = connection.CreateCommand();

        var sql = new StringBuilder("""
            SELECT c.source_id, c.native_id, c.name, c.category_id, c.stream_url, c.logo_url, c.is_radio, c.sort_key,
                   c.catchup, c.catchup_days, c.catchup_source, c.catchup_type,
                   c.catchup_correction_min, c.epg_channel_id, c.direct_source, c.drm_scheme
            FROM channels c
            JOIN sources src ON src.id = c.source_id
            WHERE c.deleted = 0
              AND src.sync_live = 1
            """);
        CategoryVisibility.AppendExclusion(sql, command, excluded, "c");

        if (filter.SourceId is not null)
        {
            sql.Append("\n  AND c.source_id = $source");
            command.Parameters.AddWithValue("$source", filter.SourceId.Value);
        }

        if (filter.CategoryId is not null)
        {
            sql.Append("\n  AND c.category_id = $category");
            command.Parameters.AddWithValue("$category", filter.CategoryId.Value);
        }

        if (search is not null)
        {
            sql.Append("\n  AND c.name_search LIKE $search ESCAPE '\\'");
            command.Parameters.AddWithValue("$search", search);
        }

        if (after is { } cursor)
        {
            sql.Append("\n  AND (c.sort_key, c.source_id, c.native_id) > ($sort, $cursorSource, $cursorNative)");
            command.Parameters.AddWithValue("$sort", cursor.SortKey);
            command.Parameters.AddWithValue("$cursorSource", cursor.SourceId);
            command.Parameters.AddWithValue("$cursorNative", cursor.NativeId);
        }

        sql.Append("\nORDER BY c.sort_key, c.source_id, c.native_id\nLIMIT $limit;");
        command.CommandText = sql.ToString();
        command.Parameters.AddWithValue("$limit", pageSize + 1);

        var rows = new List<ChannelRow>(pageSize + 1);
        await using (var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                rows.Add(new ChannelRow(
                    new Channel(
                        new ChannelId(reader.GetInt64(0), reader.GetString(1)),
                        reader.GetString(2),
                        reader.GetInt64(3),
                        reader.GetString(4),
                        reader.IsDBNull(5) ? null : reader.GetString(5),
                        reader.GetInt64(6) != 0,
                        reader.GetInt32(8) != 0,
                        Math.Clamp(reader.GetInt32(9), 0, 30),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.IsDBNull(11) ? null : reader.GetString(11),
                        reader.GetInt32(12),
                        reader.IsDBNull(13) ? null : reader.GetString(13),
                        reader.IsDBNull(14) ? null : reader.GetString(14),
                        reader.IsDBNull(15) ? null : DrmPolicy.ParseScheme(reader.GetString(15))),
                    reader.GetString(7)));
            }
        }

        Cursor? next = null;
        if (rows.Count > pageSize)
        {
            rows.RemoveAt(pageSize);
            var last = rows[^1];
            next = new Cursor(last.SortKey, last.Channel.Id.SourceId, last.Channel.Id.NativeId);
        }

        return (rows, next);
    }

    private sealed record ChannelRow(Channel Channel, string SortKey);

    private readonly record struct Cursor(string SortKey, long SourceId, string NativeId)
    {
        internal string Encode()
        {
            var raw = string.Concat(SortKey, CursorSeparator, SourceId.ToString(System.Globalization.CultureInfo.InvariantCulture), CursorSeparator, NativeId);
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(raw));
        }

        internal static Cursor? TryDecode(string? token)
        {
            if (string.IsNullOrEmpty(token))
            {
                return null;
            }

            try
            {
                var raw = Encoding.UTF8.GetString(Convert.FromBase64String(token));
                var parts = raw.Split(CursorSeparator);
                if (parts.Length != 3)
                {
                    return null;
                }

                return new Cursor(parts[0], long.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture), parts[2]);
            }
            catch (FormatException)
            {
                return null;
            }
            catch (OverflowException)
            {
                return null;
            }
        }
    }
}
