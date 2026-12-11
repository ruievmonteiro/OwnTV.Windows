using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Nested-savepoint semantics matching Room's <c>@Transaction</c> contract: inner transactions can
/// roll back independently while the outer one continues, and an uncaught inner failure fails the
/// outer one.
/// </summary>
public sealed class MobileTransactionsTests
{
    [Fact]
    public async Task SuccessfulTransaction_Commits()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await InsertProfileAsync(conn, "One", token);
            await InsertProfileAsync(conn, "Two", token);
        });

        Assert.Equal(2L, await ScalarAsync(connection, "SELECT COUNT(*) FROM profiles"));
    }

    [Fact]
    public async Task FailedTransaction_RollsBackEverything()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await InsertProfileAsync(conn, "One", token);
                throw new InvalidOperationException("fail");
            }));

        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM profiles"));
    }

    [Fact]
    public async Task NestedTransaction_InnerRollbackDoesNotTakeOuter()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await InsertProfileAsync(conn, "Outer1", token);

            try
            {
                await MobileTransactions.RunAsync(conn, async (inner, innerToken) =>
                {
                    await InsertProfileAsync(inner, "Inner", innerToken);
                    throw new InvalidOperationException("inner failure");
                }, token);
            }
            catch (InvalidOperationException)
            {
                // The inner unit failed; the outer one keeps going.
            }

            await InsertProfileAsync(conn, "Outer2", token);
        });

        var names = await NamesAsync(connection);
        Assert.Equal(["Outer1", "Outer2"], names);
    }

    [Fact]
    public async Task NestedTransaction_UncaughtInnerFailureRollsBackOuterToo()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                await InsertProfileAsync(conn, "Outer", token);
                await MobileTransactions.RunAsync(conn, async (inner, innerToken) =>
                {
                    await InsertProfileAsync(inner, "Inner", innerToken);
                    throw new InvalidOperationException("inner failure");
                }, token);
            }));

        Assert.Equal(0L, await ScalarAsync(connection, "SELECT COUNT(*) FROM profiles"));
    }

    [Fact]
    public async Task DaoTransactionMethods_NestInsideAnOuterTransaction()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        await MobileTransactions.RunAsync(connection, async (conn, token) =>
        {
            await InsertProfileAsync(conn, "Owner", token);
            var profileId = await ScalarAsync(conn, "SELECT id FROM profiles WHERE name = 'Owner'");

            await ContentOrderDao.ReplaceContextAsync(
                conn,
                profileId,
                MediaType.Movie,
                "context",
                [
                    new ContentOrderEntity { ProfileId = profileId, MediaType = MediaType.Movie, ContextKey = "context", ItemId = 3, Position = 0 },
                ],
                token);
        });

        Assert.Equal(1L, await ScalarAsync(connection, "SELECT COUNT(*) FROM content_order"));
    }

    private static async Task InsertProfileAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string name, CancellationToken ct)
    {
        await using var command = connection.Command("""
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES ($name, 0, 0, 0, 1)
            """).Bind("$name", name);
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<long> ScalarAsync(Microsoft.Data.Sqlite.SqliteConnection connection, string sql)
    {
        await using var command = connection.Command(sql);
        var value = await command.ExecuteScalarAsync();
        return Convert.ToInt64(value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private static async Task<List<string>> NamesAsync(Microsoft.Data.Sqlite.SqliteConnection connection)
    {
        await using var command = connection.Command("SELECT name FROM profiles ORDER BY name");
        await using var reader = await command.ExecuteReaderAsync();
        var names = new List<string>();
        while (await reader.ReadAsync())
        {
            names.Add(reader.GetString(0));
        }

        return names;
    }
}
