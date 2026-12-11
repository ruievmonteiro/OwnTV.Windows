namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>"Tell me when this programme starts."</summary>
public sealed class ReminderEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public long ChannelId { get; set; }
    public string ChannelName { get; set; } = string.Empty;
    public string? EpgChannelId { get; set; }
    public string Title { get; set; } = string.Empty;
    public long StartMs { get; set; }
    public long StopMs { get; set; }
    public int LeadMinutes { get; set; }
    public long CreatedAt { get; set; }

    public long RemindAtMs => StartMs - (LeadMinutes * 60_000L);
}
