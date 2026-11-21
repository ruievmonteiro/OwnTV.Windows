using Microsoft.Data.Sqlite;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class SqliteUpdateSettingsTests
{
    [Fact]
    public async Task LoadAsync_ReturnsDefaultsForFreshDatabase()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteUpdateSettings(temp.Database);

        Assert.Equal(UpdateSettings.Default, await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task SaveAsync_RoundTripsPreferences()
    {
        using var temp = await TempDatabase.CreateAsync();
        var store = new SqliteUpdateSettings(temp.Database);
        var expected = new UpdateSettings(false, 1_764_000_000_000L, "0.3.0");

        await store.SaveAsync(expected, CancellationToken.None);

        Assert.Equal(expected, await store.LoadAsync(CancellationToken.None));
    }

    [Fact]
    public async Task LoadAsync_FallsBackWhenStoredValuesAreInvalid()
    {
        using var temp = await TempDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync(CancellationToken.None);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO settings (key, value) VALUES
                ('update.autoCheckEnabled', 'maybe'),
                ('update.lastCheckUtcMs', 'not-a-number'),
                ('update.skippedVersion', '   ');
            """;
        await command.ExecuteNonQueryAsync(CancellationToken.None);

        var store = new SqliteUpdateSettings(temp.Database);
        Assert.Equal(UpdateSettings.Default, await store.LoadAsync(CancellationToken.None));
    }
}
