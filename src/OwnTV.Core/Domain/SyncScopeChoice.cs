namespace OwnTV.Core.Domain;

/// <summary>Per-section choice on source creation: import now, sync in background, or never fetch/show.</summary>
public enum SyncScopeChoice
{
    Now,
    Later,
    Off,
}
