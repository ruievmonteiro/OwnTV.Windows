using System.Text;
using System.Text.Json;
using OwnTV.Backup.Own;
using OwnTV.Core.Ports;

namespace OwnTV.Backup.Own.Tests;

/// <summary>
/// The Core 1.0.72 backup.json (v28) carries whole blocks that this client does not interpret yet.
/// They must survive a Windows round trip untouched rather than being dropped by a partial mapper.
/// </summary>
public sealed class CoreBackupJsonTests
{
    private const string SampleJson = """
        {
          "version": 28,
          "sections": ["SOURCES", "CUSTOMIZE", "FAVORITES", "HISTORY", "RESUME", "MANUAL_REORDER", "SETTINGS"],
          "activeProfileId": 7,
          "profiles": [{"id":7,"name":"Principal","pinHash":{"iv":"AA==","ct":"AQ=="}}],
          "sources": [{"id":3,"name":"IPTV","url":"http://example.test/playlist.m3u"}],
          "links": [{"profileId":7,"sourceId":3}],
          "settings": {"ui_zoom_percent":100,"pref_audio_lang":"por"},
          "customizations": {"cust_7_CATEGORY":"{\"hidden\":[]}"},
          "userData": [
            {"p":7,"kind":"fav","t":"MOVIE","rid":"42","name":"Filme","at":1700},
            {"p":7,"kind":"his","t":"MOVIE","rid":"43","name":"Filme 2","at":1800},
            {"p":7,"kind":"order","t":"MOVIE","rid":"44","ctx":"FAV","pos":2,"at":1900}
          ],
          "tombstones": [{"p":7,"kind":"fav","t":"MOVIE","rid":"41","name":"Antigo","at":1600}],
          "futureBlock": {"nested":{"flag":true}}
        }
        """;

    [Fact]
    public void CoreShapeIsDetectedAndMappedToSections()
    {
        var bytes = Encoding.UTF8.GetBytes(SampleJson);
        Assert.True(CoreBackupJson.IsCoreShape(bytes));
        Assert.False(CoreBackupJson.IsCoreShape(Encoding.UTF8.GetBytes("{\"schemaVersion\":1,\"sections\":{}}")));

        var payload = CoreBackupJson.FromJson(bytes);

        Assert.Equal(28, payload.SchemaVersion);
        Assert.Equal(2, payload.Sections[BackupSection.Favorites].Facts.Count);
        Assert.Single(payload.Sections[BackupSection.History].Facts);
        Assert.Single(payload.Sections[BackupSection.ManualReorder].Facts);
        Assert.Single(payload.Sections[BackupSection.Playlists].Facts, fact => fact.EntityKey.StartsWith("core:block:sources:", StringComparison.Ordinal));
        Assert.Contains(payload.Sections[BackupSection.Settings].Facts, fact => fact.EntityKey == "core:block:futureBlock:nested");
    }

    [Fact]
    public void TombstonesBecomeDeletedFacts()
    {
        var payload = CoreBackupJson.FromJson(Encoding.UTF8.GetBytes(SampleJson));

        var tombstone = Assert.Single(payload.Sections[BackupSection.Favorites].Facts, fact => fact.Deleted);
        Assert.StartsWith("core:tomb:fav:", tombstone.EntityKey, StringComparison.Ordinal);
        Assert.Equal(1600, tombstone.UpdatedAtUtcMs);
        Assert.Contains("\"rid\":\"41\"", tombstone.Json, StringComparison.Ordinal);
    }

    [Fact]
    public void CoreBlocksSurviveRoundTrip()
    {
        var payload = CoreBackupJson.FromJson(Encoding.UTF8.GetBytes(SampleJson));
        var bytes = CoreBackupJson.ToJson(payload);

        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        Assert.Equal(28, root.GetProperty("version").GetInt32());
        Assert.Contains("SOURCES", root.GetProperty("sections").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(3, root.GetProperty("userData").GetArrayLength());
        Assert.Equal(1, root.GetProperty("tombstones").GetArrayLength());
        Assert.Equal(7, root.GetProperty("activeProfileId").GetInt32());
        Assert.Equal("http://example.test/playlist.m3u", root.GetProperty("sources")[0].GetProperty("url").GetString());
        Assert.True(root.GetProperty("futureBlock").GetProperty("nested").GetProperty("flag").GetBoolean());
    }

    [Fact]
    public void EmptyCoreBlocksSurviveRoundTrip()
    {
        var original = Encoding.UTF8.GetBytes("""
            {"version":28,"sections":["SETTINGS"],"sources":[],"settings":{},"links":[{"a":1}]}
            """);

        var payload = CoreBackupJson.FromJson(original);
        using var document = JsonDocument.Parse(CoreBackupJson.ToJson(payload));
        var root = document.RootElement;

        Assert.Empty(root.GetProperty("sources").EnumerateArray());
        Assert.Empty(root.GetProperty("settings").EnumerateObject());
        Assert.Equal(1, root.GetProperty("links").GetArrayLength());
    }

    [Fact]
    public async Task CodecWritesAndReadsCoreShapedContainerWithAssets()
    {
        var payload = CoreBackupJson.FromJson(Encoding.UTF8.GetBytes(SampleJson));
        var withAssets = payload with
        {
            Assets = new Dictionary<string, byte[]> { ["wallpaper/bg.jpg"] = [0xFF, 0xD8, 0x01] }
        };
        var codec = new OwnBackupPayloadCodec();
        using var stream = new MemoryStream();

        await codec.WriteAsync(withAssets, stream, password: "core", CancellationToken.None);
        stream.Position = 0;
        var decoded = await codec.ReadAsync(stream, "core", CancellationToken.None);

        Assert.Equal(28, decoded.SchemaVersion);
        Assert.Equal(new byte[] { 0xFF, 0xD8, 0x01 }, decoded.Assets["wallpaper/bg.jpg"]);
        Assert.Equal(2, decoded.Sections[BackupSection.Favorites].Facts.Count);
        Assert.Contains(decoded.Sections[BackupSection.Settings].Facts, fact => fact.EntityKey == "core:block:settings:pref_audio_lang");
    }
}
