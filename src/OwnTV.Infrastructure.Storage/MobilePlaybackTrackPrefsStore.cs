using OwnTV.Core.Ports;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// <see cref="IPlaybackTrackPrefsStore"/> on the existing Room <c>playback_prefs</c> table
/// (v58 schema, unchanged) via the ported <see cref="PlaybackPrefsDao"/>: per-column
/// upserts preserve the sibling columns (zoom/volume/the other track language), and
/// <c>sourceId</c> is derived from the pin key exactly as Core's DAO does, so deleting a
/// source still cascades to its items' track memory.
/// </summary>
public sealed class MobilePlaybackTrackPrefsStore(MobileDatabase database) : IPlaybackTrackPrefsStore
{
    private readonly MobileDatabase _database = database ?? throw new ArgumentNullException(nameof(database));

    public async Task<TrackLanguagePrefs> GetTracksAsync(long profileId, string contentKey, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentKey);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        var row = await PlaybackPrefsDao.GetAsync(connection, profileId, contentKey, ct).ConfigureAwait(false);
        return row is null
            ? new TrackLanguagePrefs(null, null)
            : new TrackLanguagePrefs(row.AudioLang, row.SubtitleLang);
    }

    public async Task SetAudioLangAsync(long profileId, string contentKey, string audioLang, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(audioLang);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await PlaybackPrefsDao.SetAudioLangAsync(connection, profileId, contentKey, audioLang, ct).ConfigureAwait(false);
    }

    public async Task SetSubtitleLangAsync(long profileId, string contentKey, string subtitleLang, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(contentKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(subtitleLang);
        await using var connection = await _database.OpenAsync(ct).ConfigureAwait(false);
        await PlaybackPrefsDao.SetSubtitleLangAsync(connection, profileId, contentKey, subtitleLang, ct).ConfigureAwait(false);
    }
}
