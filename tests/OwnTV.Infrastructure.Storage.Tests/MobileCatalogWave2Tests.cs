using OwnTV.Core.Domain;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class MobileCatalogWave2Tests
{
    [Fact]
    public async Task Source_ProviderConfigExtensionsAndProfileLink_RoundTrip()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = new MobileCatalogSource(temp.Database);
        var profileId = await SeedProfileAsync(temp.Database);

        var created = await source.EnsureSourceWithStatusAsync(new CatalogSourceDescriptor(
            Name: "Playlist",
            Kind: "m3u",
            Url: "https://example.test/list.m3u",
            ImportOrigin: "https://example.test/list.m3u",
            Username: "user",
            Password: "secret",
            UserAgent: "Agent",
            Referer: "https://example.test/",
            PreferHls: true,
            CatchupDays: 12,
            CatchupPreferHls: true,
            ServerTimeZone: "Europe/Lisbon",
            GiveUpMs: 1500));

        Assert.True(created.Created);
        var sourceId = created.Source.Id;
        await source.LinkProfileAsync(profileId, sourceId);

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("""
                SELECT type, url, username, password, userAgent, httpReferer, preferHls, catchupPreferHls,
                    serverTimeZone, liveTuneTimeoutSecs, syncLive, syncMovies, syncSeries
                FROM sources WHERE id = $id
                """).Bind("$id", sourceId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal("M3U", reader.GetString(0));
            Assert.Equal("https://example.test/list.m3u", reader.GetString(1));
            Assert.Equal("user", reader.GetString(2));
            Assert.Equal("secret", reader.GetString(3));
            Assert.Equal("Agent", reader.GetString(4));
            Assert.Equal("https://example.test/", reader.GetString(5));
            Assert.Equal(1L, reader.GetInt64(6));
            Assert.Equal(1L, reader.GetInt64(7));
            Assert.Equal("Europe/Lisbon", reader.GetString(8));
            Assert.Equal(2L, reader.GetInt64(9)); // 1500ms → ceil 2s; original 1500ms retained separately.
            Assert.Equal(1L, reader.GetInt64(10));
            Assert.Equal(1L, reader.GetInt64(11));
            Assert.Equal(1L, reader.GetInt64(12));
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("""
                SELECT catchupDays, originalGiveUpMs, importOrigin FROM windows_source_extensions WHERE sourceId = $id
                """).Bind("$id", sourceId);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(12L, reader.GetInt64(0));
            Assert.Equal(1500L, reader.GetInt64(1));
            Assert.Equal("https://example.test/list.m3u", reader.GetString(2));
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("SELECT COUNT(*) FROM profile_source WHERE profileId = $p AND sourceId = $s")
                .Bind("$p", profileId).Bind("$s", sourceId);
            Assert.Equal(1L, Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task ReImport_PreserveProviderConfig_KeepsProviderAndCatchupButRenames()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = new MobileCatalogSource(temp.Database);
        var descriptor = new CatalogSourceDescriptor(
            "Old", "m3u", "https://old", PreferHls: true, CatchupDays: 12, GiveUpMs: 1500, Username: "u", Password: "p", UserAgent: "Agent", Referer: "R", ServerTimeZone: "Zone", CatchupPreferHls: true, PreserveProviderConfig: false);
        var created = await source.EnsureSourceWithStatusAsync(descriptor);
        var sourceId = created.Source.Id;

        await source.EnsureSourceWithStatusAsync(
            descriptor with { Name = "Renamed", PreserveProviderConfig = true },
            CancellationToken.None);

        await using var connection = await temp.Database.OpenAsync();
        await using var command = connection.Command("""
            SELECT name, url, preferHls, username, password, userAgent, httpReferer, catchupPreferHls, serverTimeZone, liveTuneTimeoutSecs
            FROM sources WHERE id = $id
            """).Bind("$id", sourceId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal("Renamed", reader.GetString(0));
        Assert.Equal("https://old", reader.GetString(1));
        Assert.Equal(1L, reader.GetInt64(2)); // preserve provider config
        Assert.Equal("u", reader.GetString(3));
        Assert.Equal("p", reader.GetString(4));
        Assert.Equal("Agent", reader.GetString(5));
        Assert.Equal("R", reader.GetString(6));
        Assert.Equal(1L, reader.GetInt64(7));
        Assert.Equal("Zone", reader.GetString(8));
        Assert.Equal(2L, reader.GetInt64(9)); // 1500ms → ceil 2s.
    }

    [Fact]
    public async Task Channels_Categories_Extras_Upsert_Replace_Ordering_Fts()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var sourceId = await SeedSourceAsync(temp.Database);

        long firstId;
        await using (var connection = await temp.Database.OpenAsync())
        {
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                var session = new MobileCatalogImportSession(conn, sourceId, versionMs: 100);
                Assert.True(await session.AddAsync(new CatalogChannelDraft(
                    NativeId: "channel-1",
                    Name: "Ação",
                    CategoryName: "News",
                    StreamUrl: "http://example.test/old",
                    LogoUrl: "logo",
                    IsRadio: true,
                    Catchup: true,
                    CatchupDays: 7,
                    EpgChannelId: "news",
                    DrmScheme: "Widevine"), token));
                Assert.Equal(1, session.ChannelsWritten);
                Assert.Equal(1, session.CategoriesWritten);
            });

            await using var idCommand = connection.Command("SELECT id FROM channels WHERE remoteId = 'channel-1'");
            firstId = Convert.ToInt64(await idCommand.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                var session = new MobileCatalogImportSession(conn, sourceId, versionMs: 101);
                await session.AddAsync(new CatalogChannelDraft(
                    NativeId: "channel-1",
                    Name: "Sports",
                    CategoryName: "Sport",
                    StreamUrl: "http://example.test/new",
                    LogoUrl: null,
                    IsRadio: false,
                    CatchupDays: 3,
                    EpgChannelId: "sports"), token);
            });
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var command = connection.Command("""
                SELECT channels.id, channels.name, channels.nameKey, channels.streamUrl, channels.categoryId,
                    windows_channel_extensions.nameSearch, windows_channel_extensions.sortKey,
                    windows_channel_extensions.isRadio, windows_channel_extensions.drmScheme
                FROM channels JOIN windows_channel_extensions ON windows_channel_extensions.channelId = channels.id
                WHERE remoteId = 'channel-1'
                """);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(firstId, reader.GetInt64(0)); // conflict update preserves id
            Assert.Equal("Sports", reader.GetString(1));
            Assert.Equal("sports", reader.GetString(2));
            Assert.Equal("http://example.test/new", reader.GetString(3));
            Assert.Equal("sports", reader.GetString(5));
            Assert.False(reader.GetBoolean(7));
            Assert.True(reader.IsDBNull(8));
        }

        await using (var connection = await temp.Database.OpenAsync())
        {
            await using var oldMatch = connection.Command("SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'acao'");
            Assert.Equal(0L, Convert.ToInt64(await oldMatch.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
            await using var newMatch = connection.Command("SELECT COUNT(*) FROM channels_fts WHERE channels_fts MATCH 'sports'");
            Assert.True(Convert.ToInt64(await newMatch.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture) >= 1);
        }
    }

    [Fact]
    public async Task FailedChannelOrVodStage_RollsBackSourceCategoriesChannelsAndExtensionsAtomically()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        var source = new MobileCatalogSource(temp.Database);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var connection = await temp.Database.OpenAsync();
            await MobileTransactions.RunAsync(connection, async (conn, token) =>
            {
                var created = await source.EnsureSourceWithStatusAsync(
                    new CatalogSourceDescriptor("Atomic", "m3u", "https://example.test/atomic"),
                    token,
                    conn).ConfigureAwait(false);
                var session = new MobileCatalogImportSession(conn, created.Source.Id, versionMs: 1);
                await session.AddAsync(new CatalogChannelDraft(
                    "1", "Ação", "News", "http://example.test/live", null, false), token);

                throw new InvalidOperationException("failure in later Catalog/VOD stage");
            });
        });

        await using var check = await temp.Database.OpenAsync();
        await using var counts = check.Command("""
            SELECT (SELECT COUNT(*) FROM sources WHERE name = 'Atomic')
                 + (SELECT COUNT(*) FROM categories)
                 + (SELECT COUNT(*) FROM channels)
                 + (SELECT COUNT(*) FROM windows_channel_extensions)
                 + (SELECT COUNT(*) FROM windows_source_extensions);
            """);
        Assert.Equal(0L, Convert.ToInt64(await counts.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    private static async Task<long> SeedProfileAsync(MobileDatabase database)
    {
        await using var connection = await database.OpenAsync();
        await using var command = connection.Command("""
            INSERT INTO profiles (`name`, `avatarColor`, `avatarId`, `isKids`, `createdAt`)
            VALUES ('Default', 0, 0, 0, 1)
            RETURNING id
            """);
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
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
        return Convert.ToInt64(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }
}
