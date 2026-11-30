namespace OwnTV.Core.Ports;

/// <summary>A live-TV favourite. Stored as a replicated Favorites fact so Core can sync it.</summary>
public sealed record ChannelFavorite(string Key, string Name, string FactKey);

/// <summary>Per-profile live-TV favourites, kept beside the VOD favourites in the backup sections.</summary>
public interface IChannelFavoriteStore
{
    Task<IReadOnlyList<ChannelFavorite>> ListAsync(long profileId, CancellationToken ct = default);

    Task SetAsync(
        long profileId,
        string channelKey,
        string name,
        bool favorite,
        CancellationToken ct = default);
}

public static class ChannelFavoriteKeys
{
    public const string Prefix = "live:";

    public static string Build(long profileId, string channelKey) =>
        string.Concat(
            Prefix,
            Math.Max(1, profileId).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ":",
            channelKey);
}
