using System.Runtime.CompilerServices;
using System.Text;
using Microsoft.Data.Sqlite;
using OwnTV.Core;
using OwnTV.Core.Domain;
using OwnTV.Core.Playback;
using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// MobileDatabase <see cref="IChannelQuery" />, preserving the legacy consumer contract of
/// <c>SqliteChannelQuery</c>: keyset pagination ordered by (sort_key, source_id, native_id) over
/// the Windows extension sort key, EPG keys derived from the remote-id prefix before '#',
/// <c>syncLive</c> gating and regex visibility exclusion. Global search goes through the Room
/// FTS4 index (<c>channels_fts MATCH</c>, see <see cref="FtsQuery.Build"/>) with the folded
/// <c>nameSearch</c> LIKE kept as fallback when no tokenizable term remains. Deleted channels
/// (<c>windows_channel_extensions.deleted</c>) are hidden.
/// </summary>
public sealed class MobileChannelQuery(MobileDatabase database) : IChannelQuery
{
    private const char CursorSeparator = '\u001F';

    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async IAsyncEnumerable<Channel> StreamAsync(
        ChannelFilter filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(filter);

        var pageSize = Math.Clamp(filter.PageSize, 1, 10_000);
        var search = CatalogText.LikePattern(filter.Search);
        var fts = string.IsNullOrEmpty(filter.Search) ? null : FtsQuery.Build(filter.Search);
        var after = Cursor.TryDecode(filter.AfterKey);

        while (true)
        {
            var (rows, next) = await ReadPageAsync(filter, search, fts, after, pageSize, ct).ConfigureAwait(false);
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
        var excluded = await MobileCategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.Command("");
        var sql = new StringBuilder("""
            SELECT DISTINCT CASE
                WHEN instr(c.remoteId, '#') > 0 THEN substr(c.remoteId, 1, instr(c.remoteId, '#') - 1)
                ELSE c.remoteId
            END AS epg_key
            FROM channels c
            JOIN sources src ON src.id = c.sourceId
            LEFT JOIN windows_channel_extensions w ON w.channelId = c.id
            WHERE COALESCE(w.deleted, 0) = 0
              AND src.syncLive = 1
              AND instr(c.remoteId, '#') > 0
            """);
        if (sourceId is not null)
        {
            sql.Append("\n  AND c.sourceId = $source");
            command.Parameters.AddWithValue("$source", sourceId.Value);
        }

        MobileCategoryVisibility.AppendExclusion(sql, command, excluded, "c");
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
        var excluded = await MobileCategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.Command("");
        var sql = new StringBuilder("""
            SELECT c.sourceId, c.remoteId, c.name, COALESCE(c.categoryId, 0), c.logoUrl, c.streamUrl,
                   COALESCE(w.isRadio, 0), COALESCE(s.name, ''), COALESCE(cat.name, ''), w.drmScheme
            FROM channels c
            LEFT JOIN sources s ON s.id = c.sourceId
            LEFT JOIN categories cat ON cat.id = c.categoryId
            LEFT JOIN windows_channel_extensions w ON w.channelId = c.id
            WHERE COALESCE(w.deleted, 0) = 0
              AND s.syncLive = 1
              AND instr(c.remoteId, '#') > 0
            """);
        MobileCategoryVisibility.AppendExclusion(sql, command, excluded, "c");

        if (categoryId is not null)
        {
            sql.Append("\n  AND c.categoryId = $category");
            command.Parameters.AddWithValue("$category", categoryId.Value);
        }

        if (search is not null)
        {
            sql.Append("\n  AND COALESCE(w.nameSearch, '') LIKE $search ESCAPE '\\'");
            command.Parameters.AddWithValue("$search", CatalogText.LikePattern(search));
        }

        sql.Append("\nORDER BY COALESCE(w.sortKey, ''), c.sourceId, c.remoteId;");
        command.CommandText = sql.ToString();

        var channels = new List<GuideChannel>();
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var remoteId = reader.GetString(1);
            var marker = remoteId.IndexOf('#');
            if (marker <= 0)
            {
                continue;
            }

            channels.Add(new GuideChannel(
                new ChannelId(reader.GetInt64(0), remoteId),
                reader.GetString(2),
                remoteId[..marker],
                reader.GetInt64(3),
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetString(5),
                reader.GetInt32(6) != 0,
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
        var excluded = await MobileCategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);

        await using var command = connection.Command("").Bind("$source", sourceId);
        var sql = new StringBuilder("""
            SELECT c.remoteId, c.streamUrl
            FROM channels c
            JOIN sources src ON src.id = c.sourceId
            LEFT JOIN windows_channel_extensions w ON w.channelId = c.id
            WHERE COALESCE(w.deleted, 0) = 0
              AND src.syncLive = 1
              AND c.sourceId = $source
              AND instr(c.remoteId, '#') > 0
              AND instr(c.streamUrl, 'stalker:') = 1
            """);
        MobileCategoryVisibility.AppendExclusion(sql, command, excluded, "c");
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

            var remoteId = reader.GetString(0);
            var marker = remoteId.IndexOf('#');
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
                ids[id] = remoteId[..marker];
            }
        }

        return ids;
    }

    private async Task<(List<ChannelRow> Rows, Cursor? Next)> ReadPageAsync(
        ChannelFilter filter,
        string? search,
        string? fts,
        Cursor? after,
        int pageSize,
        CancellationToken ct)
    {
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var excluded = await MobileCategoryVisibility.ExcludedIdsAsync(connection, ct).ConfigureAwait(false);
        await using var command = connection.Command("");

        var sql = new StringBuilder("""
            SELECT c.sourceId, COALESCE(c.remoteId, ''), c.name, COALESCE(c.categoryId, 0), c.streamUrl, c.logoUrl,
                   COALESCE(w.isRadio, 0), COALESCE(w.sortKey, ''),
                   c.catchup, c.catchupDays, c.catchupSource, c.catchupType,
                   c.catchupCorrectionMin, c.epgChannelId, c.directSource, w.drmScheme, c.httpHeaders
            FROM channels c
            JOIN sources src ON src.id = c.sourceId
            LEFT JOIN windows_channel_extensions w ON w.channelId = c.id
            WHERE COALESCE(w.deleted, 0) = 0
              AND src.syncLive = 1
            """);
        MobileCategoryVisibility.AppendExclusion(sql, command, excluded, "c");

        if (filter.SourceId is not null)
        {
            sql.Append("\n  AND c.sourceId = $source");
            command.Parameters.AddWithValue("$source", filter.SourceId.Value);
        }

        if (filter.CategoryId is not null)
        {
            sql.Append("\n  AND c.categoryId = $category");
            command.Parameters.AddWithValue("$category", filter.CategoryId.Value);
        }

        if (fts is not null)
        {
            sql.Append("\n  AND c.id IN (SELECT rowid FROM channels_fts WHERE channels_fts MATCH $fts)");
            command.Parameters.AddWithValue("$fts", fts);
        }
        else if (search is not null)
        {
            sql.Append("\n  AND COALESCE(w.nameSearch, '') LIKE $search ESCAPE '\\'");
            command.Parameters.AddWithValue("$search", search);
        }

        if (after is { } cursor)
        {
            sql.Append("\n  AND (COALESCE(w.sortKey, ''), c.sourceId, COALESCE(c.remoteId, '')) > ($sort, $cursorSource, $cursorNative)");
            command.Parameters.AddWithValue("$sort", cursor.SortKey);
            command.Parameters.AddWithValue("$cursorSource", cursor.SourceId);
            command.Parameters.AddWithValue("$cursorNative", cursor.NativeId);
        }

        sql.Append("\nORDER BY COALESCE(w.sortKey, ''), c.sourceId, COALESCE(c.remoteId, '')\nLIMIT $limit;");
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
                        reader.GetInt32(6) != 0,
                        reader.GetInt32(8) != 0,
                        Math.Clamp(reader.GetInt32(9), 0, 30),
                        reader.IsDBNull(10) ? null : reader.GetString(10),
                        reader.IsDBNull(11) ? null : reader.GetString(11),
                        reader.GetInt32(12),
                        reader.IsDBNull(13) ? null : reader.GetString(13),
                        reader.IsDBNull(14) ? null : reader.GetString(14),
                        reader.IsDBNull(15) ? null : DrmPolicy.ParseScheme(reader.GetString(15)),
                        reader.IsDBNull(16) ? null : reader.GetString(16)),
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
