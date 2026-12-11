namespace OwnTV.Infrastructure.Storage.Mobile;

/// <summary>One category's outstanding VOD pages on a Stalker portal.</summary>
public sealed class CatalogBackfillEntity
{
    public long SourceId { get; set; }
    public MediaType MediaType { get; set; }
    public string CategoryRemoteId { get; set; } = string.Empty;
    public long? CategoryDbId { get; set; }
    public int TotalItems { get; set; }
    public int MaxPageItems { get; set; }
    public int NextPage { get; set; }
    public int LastPage { get; set; }
    public int SortBase { get; set; }
    public bool Done { get; set; }
}
