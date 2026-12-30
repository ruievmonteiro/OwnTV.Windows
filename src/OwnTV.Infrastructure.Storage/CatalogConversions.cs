namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Explicit conversions between legacy Windows Catalog fields and Room v57 + documented
/// Windows-only extension fields. None of these conversions implies legacy DB compatibility.
/// </summary>
public static class CatalogConversions
{
    /// <summary>Room <c>nameKey</c>: full Unicode lowercase, distinct from legacy folded search keys.</summary>
    public static string NameKey(string name) => OwnTV.Infrastructure.Storage.Mobile.MobileText.NameKey(name);

    /// <summary>Legacy <c>name_search</c>/<c>nameSearch</c> + <c>sort_key</c> helper input folding.</summary>
    public static string NameSearch(string name) => CatalogText.Fold(name);

    /// <summary>
    /// Legacy <c>sort_key</c> is preserved verbatim in <c>windows_*_extensions.sortKey</c>; it is
    /// **not** convertible to Room's numeric <c>sortOrder</c> without inventing provider ordering.
    /// </summary>
    public static string LegacySortKey(string name, string? suppliedSortKey = null) =>
        suppliedSortKey ?? CatalogText.Fold(name);

    /// <summary>Room source type for legacy kind names; original kind is retained in a Windows extension.</summary>
    public static string SourceType(string legacyKind, out bool originalKindRequiredExtension)
    {
        var normalized = legacyKind.Trim();
        if (normalized.Equals("m3u", StringComparison.OrdinalIgnoreCase))
        {
            originalKindRequiredExtension = false;
            return "M3U";
        }

        if (normalized.Equals("xtream", StringComparison.OrdinalIgnoreCase))
        {
            originalKindRequiredExtension = false;
            return "XTREAM";
        }

        if (normalized.Equals("stalker", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith("vod-stalker", StringComparison.OrdinalIgnoreCase))
        {
            originalKindRequiredExtension = !normalized.Equals("stalker", StringComparison.OrdinalIgnoreCase);
            return "STALKER";
        }

        if (normalized.Equals("local_backup", StringComparison.OrdinalIgnoreCase))
        {
            originalKindRequiredExtension = false;
            return "LOCAL_BACKUP";
        }

        if (normalized.Equals("jellyfin", StringComparison.OrdinalIgnoreCase))
        {
            originalKindRequiredExtension = false;
            return "JELLYFIN";
        }

        originalKindRequiredExtension = true;
        return "M3U"; // Room-compatible type; original kind retained in windows_source_extensions.originalKind.
    }

    /// <summary>
    /// Legacy episode <c>air_date</c> (normally ISO <c>yyyy-MM-dd</c>) → Room <c>airDateMs</c>.
    /// ISO dates are **UTC midnight**. Unparseable non-empty values are preserved separately in
    /// <c>windows_episode_extensions.airDateOriginal</c>; <c>null</c> remains <c>null</c>.
    /// </summary>
    public static long? AirDateToUnixMs(string? airDate)
    {
        if (string.IsNullOrWhiteSpace(airDate))
        {
            return null;
        }

        var trimmed = airDate.Trim();
        if (DateTime.TryParseExact(
                trimmed,
                "yyyy-MM-dd",
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            var offset = new DateTimeOffset(parsed.Year, parsed.Month, parsed.Day, 0, 0, 0, TimeSpan.Zero);
            return offset.ToUnixTimeMilliseconds();
        }

        // Some providers already send epoch milliseconds or ISO-8601 timestamps.
        if (long.TryParse(trimmed, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var epochMs))
        {
            return epochMs;
        }

        if (DateTimeOffset.TryParse(
                trimmed,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal,
                out var timestamp))
        {
            return timestamp.ToUnixTimeMilliseconds();
        }

        return null;
    }

    /// <summary>Room epoch milliseconds → legacy ISO <c>yyyy-MM-dd</c> (UTC); null stays null.</summary>
    public static string? UnixMsToAirDate(long? airDateMs) =>
        airDateMs is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(airDateMs.Value).UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Legacy <c>give_up_ms</c> (milliseconds, 0 = never) → Room <c>liveTuneTimeoutSecs</c> (seconds).</summary>
    public static int? GiveUpMsToLiveTuneTimeoutSecs(int giveUpMs)
    {
        if (giveUpMs <= 0)
        {
            return giveUpMs == 0 ? 0 : null;
        }

        return (int)Math.Ceiling(giveUpMs / 1000d); // no shortening of a requested timeout; caller clamps per consumer policy.
    }

    /// <summary>Room <c>liveTuneTimeoutSecs</c> (seconds) → legacy <c>give_up_ms</c> (milliseconds).</summary>
    public static int LiveTuneTimeoutSecsToGiveUpMs(int? liveTuneTimeoutSecs) =>
        liveTuneTimeoutSecs is null ? 0 : Math.Max(0, liveTuneTimeoutSecs.Value) * 1000;
}
