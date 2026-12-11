namespace OwnTV.Infrastructure.Storage;

/// <summary>OwnTV Mobile CatalogShrink prune guard (minimum 100; at most half stale unless forced).</summary>
public static class MobileCatalogShrink
{
    public const int PruneMinRows = 100;
    public const double PruneMaxShrink = 0.5;

    public static bool ShouldPrune(int stored, int stale, bool force = false) =>
        force || stored <= PruneMinRows || stale <= stored * PruneMaxShrink;
}
