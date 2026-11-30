using OwnTV.Core.Ports;

namespace OwnTV.Sync.Local.Tests;

public sealed class SyncProtocolTests
{
    [Theory]
    [InlineData("SOURCES", BackupSection.Playlists)]
    [InlineData("PLAYLISTS", BackupSection.Playlists)]
    [InlineData("MANUAL_REORDER", BackupSection.ManualReorder)]
    [InlineData("MANUALREORDER", BackupSection.ManualReorder)]
    [InlineData("FAVORITES", BackupSection.Favorites)]
    [InlineData("settings", BackupSection.Settings)]
    public void TryParseSectionAcceptsBothGenerations(string name, BackupSection expected)
    {
        Assert.True(SyncProtocol.TryParseSection(name, out var parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData(BackupSection.Playlists, "SOURCES")]
    [InlineData(BackupSection.ManualReorder, "MANUAL_REORDER")]
    [InlineData(BackupSection.Favorites, "FAVORITES")]
    public void ToCoreSectionNameUsesCanonicalWireNames(BackupSection section, string expected) =>
        Assert.Equal(expected, SyncProtocol.ToCoreSectionName(section));
}
