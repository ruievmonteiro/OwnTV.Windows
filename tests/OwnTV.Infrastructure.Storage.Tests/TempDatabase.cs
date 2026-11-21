using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>Creates a migrated SQLite file in the temp folder and deletes it afterwards.</summary>
internal sealed class TempDatabase : IDisposable
{
    private TempDatabase(string path)
    {
        Path = path;
        Database = new StorageDatabase(path);
    }

    internal string Path { get; }

    internal StorageDatabase Database { get; }

    internal static async Task<TempDatabase> CreateAsync()
    {
        var directory = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "owntv-tests");
        Directory.CreateDirectory(directory);

        var temp = new TempDatabase(System.IO.Path.Combine(directory, $"{Guid.NewGuid():N}.db"));
        await temp.Database.MigrateAsync();
        return temp;
    }

    public void Dispose()
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            SqliteConnection.ClearAllPools();

            try
            {
                foreach (var suffix in new[] { string.Empty, "-wal", "-shm" })
                {
                    var file = Path + suffix;
                    if (File.Exists(file))
                    {
                        File.Delete(file);
                    }
                }

                return;
            }
            catch (IOException)
            {
                Thread.Sleep(50);
            }
            catch (UnauthorizedAccessException)
            {
                Thread.Sleep(50);
            }
        }

        // A leftover temp file must never fail a test run.
    }
}
