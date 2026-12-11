using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>BulkInsertHelper</c>: while a table is empty, the first eligible bulk writer drops its
/// non-unique indexes (and the FTS content-sync trigger) so thousands of inserts do not maintain them
/// row by row; the last writer restores the canonical set and rebuilds the FTS index.
/// </summary>
public static partial class MobileBulkInsert
{
    public const int Chunk = 5_000;
    public const int ChunkFresh = 10_000;

    private const string AnalyzeExtraTables = "categories,epg_channels";

    private static readonly SemaphoreSlim StateLock = new(1, 1);
    private static readonly Dictionary<string, TableBulkState> TableStates = new(StringComparer.Ordinal);

    /// <summary>Canonical non-unique indexes per table, derived from the generated Room DDL.</summary>
    private static readonly IReadOnlyDictionary<string, string[]> CanonicalIndexes = BuildCanonicalIndexes();

    /// <summary>
    /// Mobile pins the bulk-eligible FTS tables to these three. <c>episodes_fts</c> is deliberately
    /// absent there and the same restriction is kept here for behavioural parity.
    /// </summary>
    private static readonly HashSet<string> KnownFtsTables = new(StringComparer.Ordinal)
    {
        "channels_fts",
        "movies_fts",
        "series_fts",
    };

    public static async Task<T> WithOptimizedBulkInsertAsync<T>(
        SqliteConnection connection,
        string table,
        string? ftsTable,
        bool eligible,
        Func<Task<T>> body,
        bool ftsOnly = false,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(body);
        RequireKnownTable(table);
        if (ftsTable is not null)
        {
            RequireKnownFtsTable(ftsTable);
        }

        await StateLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!TableStates.TryGetValue(table, out var state))
            {
                state = new TableBulkState();
                TableStates[table] = state;
            }

            if (eligible && state.Dropped is null && await TableIsEmptyAsync(connection, table, ct).ConfigureAwait(false))
            {
                state.Dropped = await DropIndexesForBulkInsertAsync(connection, table, ftsTable, ct).ConfigureAwait(false);
                state.FtsOnly = ftsOnly;
            }

            state.Writers++;
        }
        finally
        {
            StateLock.Release();
        }

        try
        {
            return await body().ConfigureAwait(false);
        }
        finally
        {
            // Cancellation must still restore the indexes: otherwise the table stays index-less until
            // the next app open heals it.
            await StateLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var state = TableStates[table];
                state.Writers--;
                if (state.Writers == 0 && state.Dropped is not null)
                {
                    var dropped = state.Dropped;
                    state.Dropped = null;
                    await RestoreIndexesAsync(connection, dropped, state.FtsOnly, CancellationToken.None).ConfigureAwait(false);
                }
            }
            finally
            {
                StateLock.Release();
            }
        }
    }

    public static async Task AnalyzeTablesAsync(SqliteConnection connection, CancellationToken ct = default, params string[] tables)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tables);

        var known = new HashSet<string>(CanonicalIndexes.Keys, StringComparer.Ordinal);
        foreach (var table in AnalyzeExtraTables.Split(','))
        {
            known.Add(table);
        }

        foreach (var table in tables)
        {
            if (!known.Contains(table))
            {
                throw new ArgumentException($"Unknown table: {table}", nameof(tables));
            }

            await using var command = connection.Command($"ANALYZE `{table}`");
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public static async Task<bool> TableIsEmptyAsync(SqliteConnection connection, string table, CancellationToken ct = default)
    {
        RequireKnownTable(table);
        await using var command = connection.Command($"SELECT COUNT(*) FROM `{table}`");
        var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture) == 0;
    }

    /// <summary>
    /// Writes only <c>streamUrl</c> for a batch of (remoteId → url) rows of one playlist, through one
    /// prepared statement in one transaction.
    /// </summary>
    public static async Task UpdateChannelStreamUrlsAsync(
        SqliteConnection connection,
        long sourceId,
        IReadOnlyDictionary<string, string> urls,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(urls);
        if (urls.Count == 0)
        {
            return;
        }

        await MobileTransactions.RunAsync(
            connection,
            async (conn, token) =>
            {
                await using var command = conn.Command("""
                    UPDATE `channels` SET `streamUrl` = $url
                    WHERE `sourceId` = $sourceId AND `remoteId` = $remoteId AND `streamUrl` != $url
                    """);
                var url = command.Parameters.Add("$url", SqliteType.Text);
                var source = command.Parameters.Add("$sourceId", SqliteType.Integer);
                var remoteId = command.Parameters.Add("$remoteId", SqliteType.Text);
                source.Value = sourceId;

                foreach (var pair in urls)
                {
                    url.Value = pair.Value;
                    remoteId.Value = pair.Key;
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            },
            ct).ConfigureAwait(false);
    }

    private static async Task<BulkIndexState> DropIndexesForBulkInsertAsync(
        SqliteConnection connection,
        string table,
        string? ftsTable,
        CancellationToken ct)
    {
        var indexSqls = new List<string>();
        string? triggerSql = null;

        // Collect first, drop second: reading sqlite_master while DDL mutates it is unsafe.
        var doomed = new List<(string Name, string Sql)>();
        await using (var read = connection.Command("""
            SELECT name, sql FROM sqlite_master
            WHERE type = 'index' AND tbl_name = $table AND sql IS NOT NULL
            """).Bind("$table", table))
        await using (var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(ct).ConfigureAwait(false))
            {
                var sql = reader.GetString(1);
                if (!sql.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
                {
                    doomed.Add((reader.GetString(0), sql));
                }
            }
        }

        foreach (var (name, sql) in doomed)
        {
            indexSqls.Add(sql);
            await using var drop = connection.Command($"DROP INDEX IF EXISTS `{name}`");
            await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var triggerName = ftsTable is null ? null : $"room_fts_content_sync_{ftsTable}_AFTER_INSERT";
        if (triggerName is not null)
        {
            await using (var read = connection.Command("""
                SELECT sql FROM sqlite_master WHERE type = 'trigger' AND name = $name
                """).Bind("$name", triggerName))
            {
                var value = await read.ExecuteScalarAsync(ct).ConfigureAwait(false);
                triggerSql = value is null or DBNull ? null : (string)value;
            }

            if (triggerSql is not null)
            {
                await using var drop = connection.Command($"DROP TRIGGER IF EXISTS `{triggerName}`");
                await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        return new BulkIndexState(table, ftsTable, indexSqls, triggerSql);
    }

    private static async Task RestoreIndexesAsync(
        SqliteConnection connection,
        BulkIndexState state,
        bool ftsOnly,
        CancellationToken ct)
    {
        // Restore the canonical Room set, not the pre-drop snapshot: a snapshot taken on a drifted
        // database would preserve the drift.
        var canonical = CanonicalIndexes[state.Table];
        if (!ftsOnly)
        {
            foreach (var sql in canonical)
            {
                await using var command = connection.Command(sql);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        if (state.FtsTable is not null)
        {
            await using var rebuild = connection.Command($"INSERT INTO `{state.FtsTable}`(`{state.FtsTable}`) VALUES('rebuild')");
            await rebuild.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        if (state.TriggerSql is not null)
        {
            await using var trigger = connection.Command(state.TriggerSql);
            await trigger.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static IReadOnlyDictionary<string, string[]> BuildCanonicalIndexes()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var sql in MobileSchema57.Indices)
        {
            if (sql.Contains("UNIQUE", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = TableNamePattern().Match(sql);
            if (!match.Success)
            {
                continue;
            }

            var table = match.Groups[1].Value;
            if (!map.TryGetValue(table, out var list))
            {
                list = [];
                map[table] = list;
            }

            list.Add(sql);
        }

        return map.ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
    }

    private static void RequireKnownTable(string table)
    {
        if (!CanonicalIndexes.ContainsKey(table))
        {
            throw new ArgumentException($"Unknown table: {table}", nameof(table));
        }
    }

    private static void RequireKnownFtsTable(string ftsTable)
    {
        if (!KnownFtsTables.Contains(ftsTable))
        {
            throw new ArgumentException($"Unknown FTS table: {ftsTable}", nameof(ftsTable));
        }
    }

    [GeneratedRegex("ON `([^`]+)`", RegexOptions.CultureInvariant)]
    private static partial Regex TableNamePattern();

    private sealed class TableBulkState
    {
        public int Writers { get; set; }

        public BulkIndexState? Dropped { get; set; }

        public bool FtsOnly { get; set; }
    }

    private sealed record BulkIndexState(
        string Table,
        string? FtsTable,
        IReadOnlyList<string> IndexCreateSqls,
        string? TriggerSql);
}
