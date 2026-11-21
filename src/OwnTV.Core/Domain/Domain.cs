namespace OwnTV.Core.Domain;

public readonly record struct ChannelId(long SourceId, string NativeId);

public sealed record Source(
    long Id,
    string Name,
    string Kind,
    string? Url,
    DateTimeOffset UpdatedAtUtc,
    string? ImportOrigin = null,
    string CategoryRegex = "");

public sealed record Category(long Id, long SourceId, string Name);

public sealed record Channel(
    ChannelId Id,
    string Name,
    long CategoryId,
    string StreamUrl,
    string? LogoUrl,
    bool IsRadio);

public sealed record Programme(
    string ChannelKey,
    DateTimeOffset StartUtc,
    DateTimeOffset EndUtc,
    string Title,
    string? Description,
    string? CatchupUrl);

public sealed record Profile(long Id, string Name, bool IsKids, string? PinHash);

/// <summary>
/// Version stamp attached to every synchronised fact.
/// <see cref="Deleted"/> = true marks a tombstone.
/// </summary>
public readonly record struct EntityVersion(long UpdatedAtUtcMs, string DeviceId, bool Deleted);
