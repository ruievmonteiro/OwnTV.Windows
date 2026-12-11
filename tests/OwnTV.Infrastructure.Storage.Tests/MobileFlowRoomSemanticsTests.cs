using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Deep Room-invalidation equivalence checks for <see cref="MobileFlow"/> beyond the basic tests:
/// WITHOUT ROWID, ON CONFLICT REPLACE, truncate DELETE, nested SAVEPOINTs, committed changes,
/// rollback scope, multiple connections, native callback lifetime.
/// </summary>
public sealed class MobileFlowRoomSemanticsTests
{
    [Fact]
    public async Task WithoutRowidTable_InvalidatesOnInsertUpdateDelete()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        const string key = "test_without_rowid";

        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var updated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var observer = new Observer<string?>(value =>
        {
            if (value == "a")
            {
                inserted.TrySetResult();
            }
            else if (value == "b")
            {
                updated.TrySetResult();
            }
            else if (value is null && inserted.Task.IsCompleted)
            {
                deleted.TrySetResult();
            }
        });

        // windows_meta is WITHOUT ROWID. Query only this key.
        using var subscription = temp.Database
            .Observe(async (connection, ct) =>
            {
                await using var command = connection.Command("SELECT `value` FROM windows_meta WHERE `key` = $key").Bind("$key", key);
                var value = await command.ExecuteScalarAsync(ct);
                return value is null or DBNull ? null : (string)value;
            }, "windows_meta")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await MobileFlowTestSupport.WriteAsync(temp.Database, $"INSERT INTO windows_meta (`key`, `value`) VALUES ('{key}', 'a')");
        await MobileFlowTestSupport.AwaitAsync(inserted.Task);

        await MobileFlowTestSupport.WriteAsync(temp.Database, $"UPDATE windows_meta SET `value` = 'b' WHERE `key` = '{key}'");
        await MobileFlowTestSupport.AwaitAsync(updated.Task);

        await MobileFlowTestSupport.WriteAsync(temp.Database, $"DELETE FROM windows_meta WHERE `key` = '{key}'");
        await MobileFlowTestSupport.AwaitAsync(deleted.Task);
    }

    [Fact]
    public async Task OnConflictReplace_InvalidatesConflictingDeleteAndInsert()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);

        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replaced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var observer = new Observer<string?>(value =>
        {
            if (value == "Original")
            {
                inserted.TrySetResult();
            }
            else if (value == "Replacement")
            {
                replaced.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(async (connection, ct) =>
            {
                await using var command = connection.Command("SELECT name FROM categories WHERE remoteId = 'r'");
                var value = await command.ExecuteScalarAsync(ct);
                return value is null or DBNull ? null : (string)value;
            }, "categories")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await MobileFlowTestSupport.WriteAsync(temp.Database, $"""
            INSERT INTO categories (`sourceId`, `mediaType`, `name`, `remoteId`, `sortOrder`)
            VALUES ({sourceId}, 'MOVIE', 'Original', 'r', 0)
            """);
        await MobileFlowTestSupport.AwaitAsync(inserted.Task);

        // UNIQUE(sourceId, mediaType, remoteId); OR REPLACE removes conflicting row + inserts new.
        await MobileFlowTestSupport.WriteAsync(temp.Database, $"""
            INSERT OR REPLACE INTO categories (`sourceId`, `mediaType`, `name`, `remoteId`, `sortOrder`)
            VALUES ({sourceId}, 'MOVIE', 'Replacement', 'r', 1)
            """);
        await MobileFlowTestSupport.AwaitAsync(replaced.Task);
    }

    [Fact]
    public async Task DeleteWithoutWhere_InvalidatesEvenWithTruncateOptimizationAvailable()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);

        var inserted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var emptied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var insertedSeen = 0;

        var observer = new Observer<int>(value =>
        {
            if (value == 2)
            {
                Interlocked.Exchange(ref insertedSeen, 1);
                inserted.TrySetResult();
            }
            else if (value == 0 && Volatile.Read(ref insertedSeen) == 1)
            {
                emptied.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(async (connection, ct) =>
            {
                await using var command = connection.Command("SELECT COUNT(*) FROM categories");
                var value = await command.ExecuteScalarAsync(ct);
                return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
            }, "categories")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await MobileFlowTestSupport.WriteAsync(temp.Database, $"""
            INSERT INTO categories (`sourceId`, `mediaType`, `name`, `remoteId`, `sortOrder`)
            VALUES ({sourceId}, 'MOVIE', 'A', 'a', 0), ({sourceId}, 'MOVIE', 'B', 'b', 1)
            """);
        await MobileFlowTestSupport.AwaitAsync(inserted.Task);

        await MobileFlowTestSupport.WriteAsync(temp.Database, "DELETE FROM categories;"); // no WHERE: truncate optimization
        await MobileFlowTestSupport.AwaitAsync(emptied.Task);
    }

    [Fact]
    public async Task Savepoint_RollbackTo_NeverExposesRevertedContent_AndOuterReleaseCommits()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawRolledBack = 0;

        var observer = new Observer<List<string>>(value =>
        {
            if (value.Contains("RolledBack"))
            {
                Interlocked.Exchange(ref sawRolledBack, 1);
            }

            if (value.Count == 1 && value[0] == "Before")
            {
                committed.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(ListProfilesQueryAsync, "profiles")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await using (var connection = await temp.Database.OpenAsync())
        {
            await ExecuteAsync(connection, "SAVEPOINT outer");
            await ExecuteAsync(connection, InsertProfileSql("Before"));
            await ExecuteAsync(connection, "SAVEPOINT inner");
            await ExecuteAsync(connection, InsertProfileSql("RolledBack"));
            await ExecuteAsync(connection, "ROLLBACK TO inner");
            await ExecuteAsync(connection, "RELEASE inner"); // inner rolled back; still inside outer
            await ExecuteAsync(connection, "RELEASE outer"); // commit outer

            // No emission while the transaction is open.
            Assert.False(committed.Task.IsCompleted);
        }

        await MobileFlowTestSupport.AwaitAsync(committed.Task);
        Assert.Equal(0, Volatile.Read(ref sawRolledBack));
    }

    [Fact]
    public async Task Savepoint_NestedReleases_EmitOnlyAfterOuterCommit()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        var sawOne = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var observer = new Observer<int>(value =>
        {
            if (value == 1)
            {
                sawOne.TrySetResult();
            }

            if (value == 2)
            {
                committed.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(async (connection, ct) =>
            {
                await using var command = connection.Command("SELECT COUNT(*) FROM profiles");
                var value = await command.ExecuteScalarAsync(ct);
                return Convert.ToInt32(value, System.Globalization.CultureInfo.InvariantCulture);
            }, "profiles")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await using (var connection = await temp.Database.OpenAsync())
        {
            await ExecuteAsync(connection, "SAVEPOINT outer");
            await ExecuteAsync(connection, InsertProfileSql("Outer"));
            await ExecuteAsync(connection, "SAVEPOINT inner");
            await ExecuteAsync(connection, InsertProfileSql("Inner"));
            await ExecuteAsync(connection, "RELEASE inner"); // inner RELEASE is not a commit
            Assert.False(sawOne.Task.IsCompleted);
            Assert.False(committed.Task.IsCompleted);
            await ExecuteAsync(connection, "RELEASE outer"); // commit outer
        }

        await MobileFlowTestSupport.AwaitAsync(committed.Task);
    }

    [Fact]
    public async Task OuterTransactionRollback_EmitsOnlyRevertedState_NeverTransientContent()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        var reRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawLost = 0;
        var emissions = 0;

        var observer = new Observer<List<string>>(value =>
        {
            if (value.Contains("Lost"))
            {
                Interlocked.Exchange(ref sawLost, 1);
            }

            if (value.Count == 0 && Interlocked.Increment(ref emissions) >= 2)
            {
                reRead.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(ListProfilesQueryAsync, "profiles")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await using (var connection = await temp.Database.OpenAsync())
        {
            await ExecuteAsync(connection, "SAVEPOINT outer");
            await ExecuteAsync(connection, InsertProfileSql("Lost"));
            await ExecuteAsync(connection, "ROLLBACK"); // roll back outer + savepoint
        }

        await MobileFlowTestSupport.AwaitAsync(reRead.Task);
        Assert.Equal(0, Volatile.Read(ref sawLost));
    }

    [Fact]
    public async Task MultipleConnections_OnSameDatabase_ShareCommittedInvalidation()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        var created = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var renamed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var observer = new Observer<string?>(value =>
        {
            if (value == "Created")
            {
                created.TrySetResult();
            }
            else if (value == "Renamed")
            {
                renamed.TrySetResult();
            }
        });

        using var subscription = temp.Database
            .Observe(async (connection, ct) =>
            {
                await using var command = connection.Command("SELECT name FROM profiles WHERE id = 1");
                var value = await command.ExecuteScalarAsync(ct);
                return value is null or DBNull ? null : (string)value;
            }, "profiles")
            .Subscribe(observer);

        await MobileFlowTestSupport.AwaitAsync(observer.Initial.Task);

        await using (var connectionA = await temp.Database.OpenAsync())
        {
            await ExecuteAsync(connectionA, InsertProfileSql("Created"));
        }

        await MobileFlowTestSupport.AwaitAsync(created.Task);

        await using (var connectionB = await temp.Database.OpenAsync())
        {
            await ExecuteAsync(connectionB, "UPDATE profiles SET name = 'Renamed' WHERE id = 1;");
        }

        await MobileFlowTestSupport.AwaitAsync(renamed.Task);
    }

    [Fact]
    public async Task NativeCallbacks_SurviveManyConnectionsAndAreReleasedWithDisposal()
    {
        using var temp = await TempMobileDatabase.CreateAsync();

        for (var i = 0; i < 50; i++)
        {
            await using var connection = await temp.Database.OpenAsync();
            await using var command = connection.Command(InsertProfileSql($"P{i}"));
            await command.ExecuteNonQueryAsync();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        await using (var connection = await temp.Database.OpenAsync())
        {
            await ExecuteAsync(connection, InsertProfileSql("AfterGc"));
        }

        Assert.Equal(51L, await CountProfilesAsync(temp.Database));
    }

    private static async Task<List<string>> ListProfilesQueryAsync(Microsoft.Data.Sqlite.SqliteConnection connection, CancellationToken ct)
    {
        await using var command = connection.Command("SELECT name FROM profiles ORDER BY name");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await reader.ReadAsync(ct))
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }

    private static string InsertProfileSql(string name)
    {
        var escaped = name.Replace("'", "''", StringComparison.Ordinal);
        return $"""
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES ('{escaped}', 0, 0, 0, 1)
            """;
    }

    private static async Task ExecuteAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<long> CountProfilesAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("SELECT COUNT(*) FROM profiles");
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<long> SeedSourceAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO sources (`name`, `type`, `url`, `syncLive`, `syncMovies`, `syncSeries`, `hlsSupported`, `preferHls`,
                `livePrerollSecs`, `liveLatencyCustomSecs`, `maxConnections`, `maxConnectionsProbedAt`, `createdAt`)
            VALUES ('Playlist', 'M3U', 'http://example.test/list.m3u', 1, 1, 1, 0, 0, -1, -1, 0, 0, 1)
            RETURNING id
            """);
        var id = await command.ExecuteScalarAsync();
        return Convert.ToInt64(id, System.Globalization.CultureInfo.InvariantCulture);
    }
}

internal sealed class Observer<T>(Action<T> onNext) : IObserver<T>
{
    public TaskCompletionSource Initial { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void OnCompleted()
    {
    }

    public void OnError(Exception error)
    {
    }

    public void OnNext(T value)
    {
        Initial.TrySetResult();
        onNext(value);
    }
}

internal static class MobileFlowTestSupport
{
    public static async Task AwaitAsync(Task task)
    {
        var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(10)));
        Assert.True(ReferenceEquals(task, completed), "Timed out.");
        await task;
    }

    public static async Task WriteAsync(MobileDatabase database, string sql)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command(sql);
        await command.ExecuteNonQueryAsync();
    }
}
