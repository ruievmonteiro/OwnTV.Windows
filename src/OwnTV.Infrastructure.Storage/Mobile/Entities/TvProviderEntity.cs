namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One row mirrored into an Android TV provider surface (Windows stores the same model).</summary>
public sealed class TvProviderProgramEntity
{
    public long Id { get; set; }
    public long ProfileId { get; set; }
    public TvProviderSurface Surface { get; set; }
    public MediaType MediaType { get; set; }
    public long GroupId { get; set; }
    public long TargetItemId { get; set; }
    public long? ProviderProgramId { get; set; }
    public long LastPositionMs { get; set; }
    public long DurationMs { get; set; }
    public long LastEngagementAt { get; set; }
    public long LastPublishedAt { get; set; }
}
