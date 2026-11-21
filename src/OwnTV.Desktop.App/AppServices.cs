using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Catalog;
using OwnTV.Infrastructure.Storage;

namespace OwnTV.Desktop.App;

/// <summary>
/// Composition root for the desktop app. Handlers are wired here and nowhere else,
/// so view models never construct infrastructure types.
/// </summary>
public sealed class AppServices
{
    public AppServices(StorageDatabase database)
    {
        Database = database;
        Channels = new SqliteChannelQuery(database);
        Categories = new SqliteCategoryQuery(database);
        Sources = new SqliteSourceRepository(database);
        Stats = new SqliteCatalogStats(database);
        Importer = new M3uPlaylistImporter(database);
    }

    public StorageDatabase Database { get; }

    public IChannelQuery Channels { get; }

    public ICategoryQuery Categories { get; }

    public ISourceRepository Sources { get; }

    public ICatalogStats Stats { get; }

    public IPlaylistImporter Importer { get; }
}
