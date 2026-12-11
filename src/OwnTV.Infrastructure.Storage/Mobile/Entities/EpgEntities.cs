namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>EPG channel descriptor (XMLTV &lt;channel&gt; or an Xtream epg id).</summary>
public sealed class EpgChannelEntity
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public string EpgChannelId { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    public string? IconUrl { get; set; }
    public string? NormName { get; set; }
    public string? NormId { get; set; }
}

/// <summary>A single programme in the rolling guide window.</summary>
public sealed class EpgProgrammeEntity
{
    public long Id { get; set; }
    public long SourceId { get; set; }
    public string EpgChannelId { get; set; } = string.Empty;
    public long StartMs { get; set; }
    public long StopMs { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int ContentHash { get; set; }
    public string? Categories { get; set; }
    public int? Year { get; set; }
    public string? Rating { get; set; }
    public int? LengthMin { get; set; }
    public string? Episode { get; set; }
}

/// <summary>One EPG channel id mapped to the feed's own icon.</summary>
public sealed record EpgChannelIcon(string EpgChannelId, string IconUrl);

/// <summary>Match-candidate row carrying the stored normalized forms.</summary>
public sealed record EpgChannelName(
    string EpgChannelId,
    string? DisplayName,
    string? NormName,
    string? NormId);

/// <summary>A programme as the Sports matcher reads it (no synopsis).</summary>
public sealed record EpgProgrammeLite(
    long Id,
    string EpgChannelId,
    long StartMs,
    long StopMs,
    string Title,
    string? Categories);

/// <summary>One programme's synopsis.</summary>
public sealed record EpgProgrammeText(long Id, string? Description);

/// <summary>One programme's title, for case-folded title search.</summary>
public sealed record EpgProgrammeTitle(long Id, string Title);

/// <summary>Resync projection for EPG content hashes.</summary>
public sealed record EpgHashProjection(long Id, string EpgChannelId, long StartMs, int ContentHash);
