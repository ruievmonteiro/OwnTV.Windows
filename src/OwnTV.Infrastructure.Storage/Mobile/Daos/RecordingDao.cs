using Microsoft.Data.Sqlite;

namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>
/// Mobile <c>RecordingDao</c>: live recordings and the standing rules that create them, per profile.
/// Flow-returning Room methods are exposed as snapshot reads here: WPF has no Room <c>Flow</c>, so
/// observing is a consumer concern while the SQL and projection stay identical.
/// </summary>
public static class RecordingDao
{
    private const string RecordingColumns =
        "`id`, `profileId`, `sourceId`, `channelId`, `channelName`, `channelIconUrl`, `epgChannelId`, " +
        "`streamUrl`, `httpHeaders`, `title`, `description`, `programmeStartMs`, `programmeStopMs`, " +
        "`startMs`, `stopMs`, `status`, `failure`, `filePath`, `bytes`, `startedAt`, `endedAt`, `ruleId`, " +
        "`createdAt`, `updatedAt`";

    private const string RuleColumns =
        "`id`, `profileId`, `sourceId`, `channelId`, `channelName`, `epgChannelId`, `title`, `titleKey`, " +
        "`enabled`, `createdAt`";

    public static async Task<long> UpsertAsync(SqliteConnection connection, RecordingEntity recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO recordings ({RecordingColumns}) VALUES ($id, $profileId, $sourceId, $channelId, $channelName, $channelIconUrl, $epgChannelId, $streamUrl, $httpHeaders, $title, $description, $programmeStartMs, $programmeStopMs, $startMs, $stopMs, $status, $failure, $filePath, $bytes, $startedAt, $endedAt, $ruleId, $createdAt, $updatedAt)")
            .Bind("$id", recording.Id == 0 ? null : recording.Id)
            .Bind("$profileId", recording.ProfileId)
            .Bind("$sourceId", recording.SourceId)
            .Bind("$channelId", recording.ChannelId)
            .Bind("$channelName", recording.ChannelName)
            .Bind("$channelIconUrl", recording.ChannelIconUrl)
            .Bind("$epgChannelId", recording.EpgChannelId)
            .Bind("$streamUrl", recording.StreamUrl)
            .Bind("$httpHeaders", recording.HttpHeaders)
            .Bind("$title", recording.Title)
            .Bind("$description", recording.Description)
            .Bind("$programmeStartMs", recording.ProgrammeStartMs)
            .Bind("$programmeStopMs", recording.ProgrammeStopMs)
            .Bind("$startMs", recording.StartMs)
            .Bind("$stopMs", recording.StopMs)
            .Bind("$status", MobileConverters.ToDb(recording.Status))
            .Bind("$failure", MobileConverters.ToDb(recording.Failure))
            .Bind("$filePath", recording.FilePath)
            .Bind("$bytes", recording.Bytes)
            .Bind("$startedAt", recording.StartedAt)
            .Bind("$endedAt", recording.EndedAt)
            .Bind("$ruleId", recording.RuleId)
            .Bind("$createdAt", recording.CreatedAt)
            .Bind("$updatedAt", recording.UpdatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task UpdateAsync(SqliteConnection connection, RecordingEntity recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var command = connection
            .Command("""
                UPDATE recordings SET `profileId` = $profileId, `sourceId` = $sourceId, `channelId` = $channelId,
                    `channelName` = $channelName, `channelIconUrl` = $channelIconUrl, `epgChannelId` = $epgChannelId,
                    `streamUrl` = $streamUrl, `httpHeaders` = $httpHeaders, `title` = $title,
                    `description` = $description, `programmeStartMs` = $programmeStartMs,
                    `programmeStopMs` = $programmeStopMs, `startMs` = $startMs, `stopMs` = $stopMs,
                    `status` = $status, `failure` = $failure, `filePath` = $filePath, `bytes` = $bytes,
                    `startedAt` = $startedAt, `endedAt` = $endedAt, `ruleId` = $ruleId,
                    `createdAt` = $createdAt, `updatedAt` = $updatedAt
                WHERE id = $id
                """)
            .Bind("$profileId", recording.ProfileId)
            .Bind("$sourceId", recording.SourceId)
            .Bind("$channelId", recording.ChannelId)
            .Bind("$channelName", recording.ChannelName)
            .Bind("$channelIconUrl", recording.ChannelIconUrl)
            .Bind("$epgChannelId", recording.EpgChannelId)
            .Bind("$streamUrl", recording.StreamUrl)
            .Bind("$httpHeaders", recording.HttpHeaders)
            .Bind("$title", recording.Title)
            .Bind("$description", recording.Description)
            .Bind("$programmeStartMs", recording.ProgrammeStartMs)
            .Bind("$programmeStopMs", recording.ProgrammeStopMs)
            .Bind("$startMs", recording.StartMs)
            .Bind("$stopMs", recording.StopMs)
            .Bind("$status", MobileConverters.ToDb(recording.Status))
            .Bind("$failure", MobileConverters.ToDb(recording.Failure))
            .Bind("$filePath", recording.FilePath)
            .Bind("$bytes", recording.Bytes)
            .Bind("$startedAt", recording.StartedAt)
            .Bind("$endedAt", recording.EndedAt)
            .Bind("$ruleId", recording.RuleId)
            .Bind("$createdAt", recording.CreatedAt)
            .Bind("$updatedAt", recording.UpdatedAt)
            .Bind("$id", recording.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteAsync(SqliteConnection connection, RecordingEntity recording, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(recording);
        await using var command = connection.Command("DELETE FROM recordings WHERE id = $id").Bind("$id", recording.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<RecordingEntity?> GetByIdAsync(SqliteConnection connection, long id, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM recordings WHERE id = $id").Bind("$id", id);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapRecording(reader) : null;
    }

    public static async Task<List<RecordingEntity>> ObserveForProfileAsync(
        SqliteConnection connection,
        long profileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM recordings WHERE profileId = $profileId ORDER BY startMs DESC")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecording(reader));
        }

        return rows;
    }

    public static Task<List<RecordingEntity>> ObserveRunningAsync(SqliteConnection connection, CancellationToken ct = default) =>
        RunningAsync(connection, ct);

    public static async Task<List<RecordingEntity>> RunningAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM recordings WHERE status = 'RECORDING' ORDER BY startMs ASC");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecording(reader));
        }

        return rows;
    }

    public static async Task<List<RecordingEntity>> ScheduledAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM recordings WHERE status = 'SCHEDULED' ORDER BY startMs ASC");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecording(reader));
        }

        return rows;
    }

    public static async Task<List<RecordingEntity>> DueAtAsync(SqliteConnection connection, long now, CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM recordings WHERE status IN ('SCHEDULED', 'RECORDING') AND startMs <= $now AND stopMs > $now ORDER BY startMs ASC")
            .Bind("$now", now);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecording(reader));
        }

        return rows;
    }

    public static async Task<List<RecordingEntity>> OverlappingAsync(
        SqliteConnection connection,
        long sourceId,
        long startMs,
        long stopMs,
        long excludeId = 0,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM recordings WHERE sourceId = $sourceId AND id != $excludeId AND status IN ('SCHEDULED', 'RECORDING') AND startMs < $stopMs AND stopMs > $startMs ORDER BY startMs ASC")
            .Bind("$sourceId", sourceId)
            .Bind("$excludeId", excludeId)
            .Bind("$stopMs", stopMs)
            .Bind("$startMs", startMs);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecording(reader));
        }

        return rows;
    }

    public static async Task<RecordingEntity?> ForProgrammeAsync(
        SqliteConnection connection,
        long profileId,
        long channelId,
        long programmeStartMs,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM recordings WHERE profileId = $profileId AND channelId = $channelId AND programmeStartMs = $programmeStartMs")
            .Bind("$profileId", profileId)
            .Bind("$channelId", channelId)
            .Bind("$programmeStartMs", programmeStartMs);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapRecording(reader) : null;
    }

    public static async Task UpdateProgressAsync(
        SqliteConnection connection,
        long id,
        RecordingStatus status,
        RecordingFailure failure,
        long bytes,
        string? filePath,
        long? startedAt,
        long? endedAt,
        long timestamp,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("UPDATE recordings SET status = $status, failure = $failure, bytes = $bytes, filePath = $filePath, startedAt = $startedAt, endedAt = $endedAt, updatedAt = $timestamp WHERE id = $id")
            .Bind("$status", MobileConverters.ToDb(status))
            .Bind("$failure", MobileConverters.ToDb(failure))
            .Bind("$bytes", bytes)
            .Bind("$filePath", filePath)
            .Bind("$startedAt", startedAt)
            .Bind("$endedAt", endedAt)
            .Bind("$timestamp", timestamp)
            .Bind("$id", id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<long> UpsertRuleAsync(
        SqliteConnection connection,
        RecordingRuleEntity rule,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        await using var command = connection
            .Command($"INSERT OR REPLACE INTO recording_rules ({RuleColumns}) VALUES ($id, $profileId, $sourceId, $channelId, $channelName, $epgChannelId, $title, $titleKey, $enabled, $createdAt)")
            .Bind("$id", rule.Id == 0 ? null : rule.Id)
            .Bind("$profileId", rule.ProfileId)
            .Bind("$sourceId", rule.SourceId)
            .Bind("$channelId", rule.ChannelId)
            .Bind("$channelName", rule.ChannelName)
            .Bind("$epgChannelId", rule.EpgChannelId)
            .Bind("$title", rule.Title)
            .Bind("$titleKey", rule.TitleKey)
            .Bind("$enabled", rule.Enabled)
            .Bind("$createdAt", rule.CreatedAt);
        return await command.ExecuteInsertAsync(ct).ConfigureAwait(false);
    }

    public static async Task DeleteRuleAsync(SqliteConnection connection, RecordingRuleEntity rule, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(rule);
        await using var command = connection.Command("DELETE FROM recording_rules WHERE id = $id").Bind("$id", rule.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    public static async Task<List<RecordingRuleEntity>> ObserveRulesAsync(
        SqliteConnection connection,
        long profileId,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM recording_rules WHERE profileId = $profileId ORDER BY title ASC")
            .Bind("$profileId", profileId);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingRuleEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecordingRule(reader));
        }

        return rows;
    }

    public static async Task<List<RecordingRuleEntity>> EnabledRulesAsync(SqliteConnection connection, CancellationToken ct = default)
    {
        await using var command = connection.Command("SELECT * FROM recording_rules WHERE enabled = 1");
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<RecordingRuleEntity>();
        while (await reader.ReadAsync(ct).ConfigureAwait(false))
        {
            rows.Add(MobileMappers.MapRecordingRule(reader));
        }

        return rows;
    }

    public static async Task<RecordingRuleEntity?> FindRuleAsync(
        SqliteConnection connection,
        long profileId,
        long channelId,
        string titleKey,
        CancellationToken ct = default)
    {
        await using var command = connection
            .Command("SELECT * FROM recording_rules WHERE profileId = $profileId AND channelId = $channelId AND titleKey = $titleKey")
            .Bind("$profileId", profileId)
            .Bind("$channelId", channelId)
            .Bind("$titleKey", titleKey);
        await using var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
        return await reader.ReadAsync(ct).ConfigureAwait(false) ? MobileMappers.MapRecordingRule(reader) : null;
    }
}
