namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One live recording: scheduled, running, finished, or why it never happened.</summary>
public sealed class RecordingEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public long SourceId { get; set; }
    public long ChannelId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string? ChannelIconUrl { get; set; }
    public string? EpgChannelId { get; set; }
    public string StreamUrl { get; set; } = string.Empty;
    public string? HttpHeaders { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long ProgrammeStartMs { get; set; }
    public long ProgrammeStopMs { get; set; }
    public long StartMs { get; set; }
    public long StopMs { get; set; }
    public RecordingStatus Status { get; set; } = RecordingStatus.Scheduled;
    public RecordingFailure Failure { get; set; } = RecordingFailure.None;
    public string? FilePath { get; set; }
    public long Bytes { get; set; }
    public long? StartedAt { get; set; }
    public long? EndedAt { get; set; }
    public long? RuleId { get; set; }
    public long CreatedAt { get; set; }
    public long UpdatedAt { get; set; }
}

/// <summary>"Record every showing of this title on this channel."</summary>
public sealed class RecordingRuleEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public long SourceId { get; set; }
    public long ChannelId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string? EpgChannelId { get; set; }
    public string Title { get; set; } = string.Empty;
    public string TitleKey { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;
    public long CreatedAt { get; set; }
}
