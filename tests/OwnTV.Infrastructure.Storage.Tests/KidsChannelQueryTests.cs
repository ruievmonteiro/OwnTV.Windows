using System.Runtime.CompilerServices;
using OwnTV.Application.Profiles;
using OwnTV.Core.Domain;
using OwnTV.Core.Ports;

namespace OwnTV.Infrastructure.Storage.Tests;

public sealed class KidsChannelQueryTests
{
    [Fact]
    public async Task KidsProfile_HidesAdultLiveAndGuideChannelsUntilSwitched()
    {
        var isKids = true;
        var channels = new FakeChannelQuery();
        var query = new KidsChannelQuery(channels, new FakeCategoryQuery(), () => isKids);
        var ct = TestContext.Current.CancellationToken;

        var live = await Collect(query.StreamAsync(new ChannelFilter(null, null, null), ct));
        Assert.Equal("Safe", Assert.Single(live).Name);
        Assert.Equal("Safe", Assert.Single(await query.ListGuideChannelsAsync(null, null, ct)).Name);

        isKids = false;
        live = await Collect(query.StreamAsync(new ChannelFilter(null, null, null), ct));
        Assert.Equal(2, live.Count);
        Assert.Equal(2, (await query.ListGuideChannelsAsync(null, null, ct)).Count);
    }

    private static async Task<IReadOnlyList<Channel>> Collect(IAsyncEnumerable<Channel> source)
    {
        var result = new List<Channel>();
        await foreach (var channel in source)
        {
            result.Add(channel);
        }

        return result;
    }

    private sealed class FakeCategoryQuery : ICategoryQuery
    {
        public Task<IReadOnlyList<Category>> ListAsync(long? sourceId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<Category>>(
            [
                new Category(1, 1, "Family"),
                new Category(2, 1, "Adult"),
            ]);

        public Task<IReadOnlyList<Category>> ListAllAsync(long? sourceId, CancellationToken ct) =>
            ListAsync(sourceId, ct);
    }

    private sealed class FakeChannelQuery : IChannelQuery
    {
        public async IAsyncEnumerable<Channel> StreamAsync(
            ChannelFilter filter,
            [EnumeratorCancellation] CancellationToken ct)
        {
            foreach (var channel in Channels())
            {
                ct.ThrowIfCancellationRequested();
                yield return channel;
            }

            await Task.CompletedTask;
        }

        public Task<IReadOnlyList<string>> ListEpgKeysAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(["safe", "adult"]);

        public Task<IReadOnlyList<GuideChannel>> ListGuideChannelsAsync(
            long? categoryId, string? search, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<GuideChannel>>(
            [
                Guide(1, "Safe", "safe"),
                Guide(2, "Adult", "adult"),
            ]);

        public Task<IReadOnlyList<string>> ListEpgKeysAsync(long sourceId, CancellationToken ct = default) =>
            ListEpgKeysAsync(ct);

        public Task<IReadOnlyDictionary<string, string>> ListStalkerChannelIdsAsync(
            long sourceId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        private static IEnumerable<Channel> Channels()
        {
            yield return new Channel(new ChannelId(1, "safe"), "Safe", 1, "https://host/safe", null, false);
            yield return new Channel(new ChannelId(1, "adult"), "Adult", 2, "https://host/adult", null, false);
        }

        private static GuideChannel Guide(long categoryId, string name, string key) =>
            new(new ChannelId(1, key), name, key, categoryId, null, $"https://host/{key}", false);
    }
}
