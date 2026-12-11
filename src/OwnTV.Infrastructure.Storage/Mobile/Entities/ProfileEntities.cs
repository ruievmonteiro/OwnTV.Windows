namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>A user profile (hybrid model). Owns sources via <see cref="ProfileSourceEntity"/>.</summary>
public sealed class ProfileEntity
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int AvatarColor { get; set; }
    public int AvatarId { get; set; }
    public string? AvatarPath { get; set; }
    public bool IsKids { get; set; }
    public string? PinHash { get; set; }
    public long CreatedAt { get; set; }
}

/// <summary>An IPTV source (M3U, Xtream or Stalker). Content rows reference <see cref="Id"/>.</summary>
public sealed class SourceEntity
{
    /// <summary>Sentinel for <see cref="LivePrerollSecs"/>: follow the global setting.</summary>
    public const int FollowGlobalPreroll = -1;

    /// <summary>Sentinel for <see cref="LiveLatencyCustomSecs"/>: no per-playlist custom latency.</summary>
    public const int FollowGlobalLatencySecs = -1;

    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public SourceType Type { get; set; }
    public string Url { get; set; } = string.Empty;
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? Mac { get; set; }
    public string? StalkerSerialNumber { get; set; }
    public string? StalkerDeviceId { get; set; }
    public string? StalkerDeviceId2 { get; set; }
    public string? StalkerSignature { get; set; }
    public string? UserAgent { get; set; }
    public string? EpgUrl { get; set; }
    public bool SyncLive { get; set; } = true;
    public bool SyncMovies { get; set; } = true;
    public bool SyncSeries { get; set; } = true;
    public bool ImportPortalEpg { get; set; } = true;
    public HlsSupport HlsSupported { get; set; } = HlsSupport.Unknown;
    public bool PreferHls { get; set; }
    public int LivePrerollSecs { get; set; } = FollowGlobalPreroll;
    public string? LiveEnginePreference { get; set; }
    public string? LiveLatencyMode { get; set; }
    public int LiveLatencyCustomSecs { get; set; } = FollowGlobalLatencySecs;
    public int MaxConnections { get; set; }
    public long MaxConnectionsProbedAt { get; set; }
    public long CreatedAt { get; set; }
    public long? LastSyncAt { get; set; }
    public string? CatchupTimezone { get; set; }
    public int? CatchupOffsetMin { get; set; }
    public string? VodEnginePreference { get; set; }
    public int? LiveTuneTimeoutSecs { get; set; }
    public string? HttpReferer { get; set; }
    public string? ServerTimeZone { get; set; }
    public bool CleanChannelNames { get; set; }
    public string? ChannelNameStrip { get; set; }
    public bool IgnoreConnectionLimit { get; set; }
    public bool CatchupPreferHls { get; set; }
}

/// <summary>Many-to-many link letting a source be shared across profiles.</summary>
public sealed class ProfileSourceEntity
{
    public long ProfileId { get; set; }
    public long SourceId { get; set; }
}
