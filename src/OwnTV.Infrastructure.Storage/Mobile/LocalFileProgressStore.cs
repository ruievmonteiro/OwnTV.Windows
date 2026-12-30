using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Resume position of a local file, per profile and file path (Core 1.0.73
/// <c>local_file_progress</c>, Room v58). <see cref="UpdatedAt"/> is epoch milliseconds.
/// </summary>
public sealed record LocalFileProgress(
    long ProfileId,
    string Path,
    long SizeBytes,
    long PositionMs,
    long DurationMs,
    long UpdatedAt);

/// <summary>
/// C# equivalent of Core's <c>LocalFileProgressStore</c>: observe (90-day retention window),
/// upsert with near-start/near-end deletions at the exact Core thresholds, delete, prune and
/// resume-position resolution. All operations are serialized through one gate, like the
/// Core mutex-backed store.
/// </summary>
public sealed class LocalFileProgressStore
{
    /// <summary>Retention window: 90 days in milliseconds (Core <c>TimeUnit.DAYS.toMillis(90)</c>).</summary>
    public const long RetentionMs = 90L * 24 * 60 * 60 * 1000;

    private const long PruneIntervalMs = 24L * 60 * 60 * 1000;

    private readonly MobileDatabase _database;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private long _lastPrunedMs;

    public LocalFileProgressStore(MobileDatabase database)
    {
        _database = database ?? throw new ArgumentNullException(nameof(database));
    }

    /// <summary>Live rows for one profile inside the retention window, keyed by file path.</summary>
    public async Task<IReadOnlyDictionary<string, LocalFileProgress>> ObserveAsync(
        long profileId, CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - RetentionMs;
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await using var command = connection.Command("""
            SELECT profileId, path, sizeBytes, positionMs, durationMs, updatedAt
            FROM local_file_progress
            WHERE profileId = $profileId AND updatedAt > $cutoff;
            """).Bind("$profileId", profileId).Bind("$cutoff", cutoff);

        var progress = new Dictionary<string, LocalFileProgress>(StringComparer.Ordinal);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = Read(reader);
            progress[row.Path] = row;
        }

        return progress;
    }

    /// <summary>
    /// Saves one progress sample with the Core rules: prune when due (by the sample's own
    /// timestamp), then delete instead of upsert when position is under 5 s or the remaining
    /// time is under 2 s.
    /// </summary>
    public async Task SaveAsync(LocalFileProgress progress, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrWhiteSpace(progress.Path);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                if (progress.UpdatedAt - _lastPrunedMs >= PruneIntervalMs)
                {
                    await ExecAsync(conn,
                        "DELETE FROM local_file_progress WHERE updatedAt <= $cutoff;",
                        token, ("$cutoff", progress.UpdatedAt - RetentionMs)).ConfigureAwait(false);
                    _lastPrunedMs = progress.UpdatedAt;
                }

                if (progress.PositionMs < 5_000 || progress.DurationMs - progress.PositionMs < 2_000)
                {
                    await ExecAsync(conn,
                        "DELETE FROM local_file_progress WHERE profileId = $profileId AND path = $path;",
                        token, ("$profileId", progress.ProfileId), ("$path", progress.Path)).ConfigureAwait(false);
                }
                else
                {
                    await using var command = conn.Command("""
                        INSERT INTO local_file_progress (profileId, path, sizeBytes, positionMs, durationMs, updatedAt)
                        VALUES ($profileId, $path, $sizeBytes, $positionMs, $durationMs, $updatedAt)
                        ON CONFLICT (profileId, path) DO UPDATE SET
                            sizeBytes = excluded.sizeBytes,
                            positionMs = excluded.positionMs,
                            durationMs = excluded.durationMs,
                            updatedAt = excluded.updatedAt;
                        """)
                        .Bind("$profileId", progress.ProfileId)
                        .Bind("$path", progress.Path)
                        .Bind("$sizeBytes", progress.SizeBytes)
                        .Bind("$positionMs", progress.PositionMs)
                        .Bind("$durationMs", progress.DurationMs)
                        .Bind("$updatedAt", progress.UpdatedAt);
                    await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Fire-and-forget save (Core <c>enqueue</c>): failures are swallowed after a debug log.</summary>
    public void Enqueue(LocalFileProgress progress)
    {
        ArgumentNullException.ThrowIfNull(progress);
        _ = SaveSwallowingAsync(progress);
    }

    private async Task SaveSwallowingAsync(LocalFileProgress progress)
    {
        try
        {
            await SaveAsync(progress, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"Local progress write failed: {ex.Message}");
        }
    }

    /// <summary>Deletes the progress of one file for one profile (Core <c>deleted</c>).</summary>
    public async Task DeletedAsync(long profileId, string path, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await ExecAsync(conn,
                    "DELETE FROM local_file_progress WHERE profileId = $profileId AND path = $path;",
                    token, ("$profileId", profileId), ("$path", path)).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Deletes every row at or past the retention cutoff (Core <c>prune</c>).</summary>
    public async Task PruneAsync(CancellationToken ct)
    {
        var cutoff = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - RetentionMs;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await ExecAsync(conn,
                    "DELETE FROM local_file_progress WHERE updatedAt <= $cutoff;",
                    token, ("$cutoff", cutoff)).ConfigureAwait(false);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Core <c>resumePosition</c> against an already-observed map: the entry must match the
    /// file's current size and be inside the retention window.
    /// </summary>
    public static long? ResumePosition(
        IReadOnlyDictionary<string, LocalFileProgress> progress, string path, long sizeBytes, long nowMs)
    {
        ArgumentNullException.ThrowIfNull(progress);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return progress.TryGetValue(path, out var entry)
            && entry.SizeBytes == sizeBytes
            && entry.UpdatedAt > nowMs - RetentionMs
            ? entry.PositionMs
            : null;
    }

    private static LocalFileProgress Read(SqliteDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetInt64(2),
        reader.GetInt64(3),
        reader.GetInt64(4),
        reader.GetInt64(5));

    private static async Task ExecAsync(
        SqliteConnection connection, string sql, CancellationToken ct,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }
}
