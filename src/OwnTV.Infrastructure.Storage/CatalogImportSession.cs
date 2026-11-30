using Microsoft.Data.Sqlite;
using OwnTV.Core.Domain;

namespace OwnTV.Infrastructure.Storage;

/// <summary>
/// Open transaction for one playlist import. Categories are cached per session and
/// every channel is upserted through a single reused command.
/// </summary>
public sealed class CatalogImportSession : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly SqliteTransaction _transaction;
    private readonly SqliteCommand _insertChannel;
    private readonly SqliteCommand _selectCategory;
    private readonly SqliteCommand _insertCategory;
    private readonly Dictionary<string, long> _categoryIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _seenChannelIds = new(StringComparer.Ordinal);
    private readonly long _versionMs;
    private readonly ChannelNameCleanupSettings? _cleanup;

    private int _written;
    private bool _completed;

    internal CatalogImportSession(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long sourceId,
        long versionMs,
        ChannelNameCleanupSettings? cleanup = null)
    {
        _cleanup = cleanup;
        _connection = connection;
        _transaction = transaction;
        _versionMs = versionMs;
        SourceId = sourceId;

        _selectCategory = connection.CreateCommand();
        _selectCategory.Transaction = transaction;
        _selectCategory.CommandText = "SELECT id FROM categories WHERE source_id = $source AND name = $name;";
        _selectCategory.Parameters.AddWithValue("$source", sourceId);
        _selectCategory.Parameters.AddWithValue("$name", string.Empty);

        _insertCategory = connection.CreateCommand();
        _insertCategory.Transaction = transaction;
        _insertCategory.CommandText = """
            INSERT INTO categories (source_id, name)
            VALUES ($source, $name)
            ON CONFLICT (source_id, name) DO NOTHING;
            """;
        _insertCategory.Parameters.AddWithValue("$source", sourceId);
        _insertCategory.Parameters.AddWithValue("$name", string.Empty);

        _insertChannel = connection.CreateCommand();
        _insertChannel.Transaction = transaction;
        _insertChannel.CommandText = """
            INSERT INTO channels (
                source_id, native_id, name, name_search, sort_key, category_id,
                stream_url, logo_url, is_radio, version_ms, version_device, deleted,
                catchup, catchup_days, catchup_source, catchup_type,
                catchup_correction_min, epg_channel_id, direct_source, drm_scheme)
            VALUES (
                $source, $native, $name, $search, $sort, $category,
                $url, $logo, $radio, $version, '', 0,
                $catchup, $catchupDays, $catchupSource, $catchupType,
                $catchupCorrection, $epgId, $direct, $drm)
            ON CONFLICT (source_id, native_id) DO UPDATE SET
                name = excluded.name,
                name_search = excluded.name_search,
                sort_key = excluded.sort_key,
                category_id = excluded.category_id,
                stream_url = excluded.stream_url,
                logo_url = excluded.logo_url,
                is_radio = excluded.is_radio,
                version_ms = excluded.version_ms,
                deleted = 0,
                catchup = excluded.catchup,
                catchup_days = excluded.catchup_days,
                catchup_source = excluded.catchup_source,
                catchup_type = excluded.catchup_type,
                catchup_correction_min = excluded.catchup_correction_min,
                epg_channel_id = excluded.epg_channel_id,
                direct_source = excluded.direct_source,
                drm_scheme = excluded.drm_scheme
            WHERE excluded.version_ms >= channels.version_ms;
            """;
        foreach (var name in new[]
                 {
                     "$source", "$native", "$name", "$search", "$sort", "$category", "$url", "$logo",
                     "$radio", "$version", "$catchup", "$catchupDays", "$catchupSource", "$catchupType",
                     "$catchupCorrection", "$epgId", "$direct", "$drm"
                 })
        {
            _insertChannel.Parameters.AddWithValue(name, name == "$source" ? sourceId : (object)DBNull.Value);
        }
    }

    public long SourceId { get; }

    public int ChannelsWritten => _written;

    public int CategoriesWritten => _categoryIds.Count;

    /// <summary>Adds or updates one channel. Returns false for a duplicate native id.</summary>
    public bool Add(CatalogChannelDraft draft)
    {
        ArgumentNullException.ThrowIfNull(draft);

        if (!_seenChannelIds.Add(draft.NativeId))
        {
            return false;
        }

        var categoryId = ResolveCategory(draft.CategoryName);

        // The native id was built from the provider's raw name and must stay stable.
        var name = ChannelNameCleanup.Clean(draft.Name, _cleanup);
        var parameters = _insertChannel.Parameters;
        parameters["$native"].Value = draft.NativeId;
        parameters["$name"].Value = name;
        parameters["$search"].Value = CatalogText.Fold(name);
        parameters["$sort"].Value = draft.SortKey ?? CatalogText.Fold(name);
        parameters["$category"].Value = categoryId;
        parameters["$url"].Value = draft.StreamUrl;
        parameters["$logo"].Value = (object?)draft.LogoUrl ?? DBNull.Value;
        parameters["$radio"].Value = draft.IsRadio ? 1 : 0;
        parameters["$version"].Value = _versionMs;
        parameters["$catchup"].Value = draft.Catchup ? 1 : 0;
        parameters["$catchupDays"].Value = Math.Clamp(draft.CatchupDays, 0, 30);
        parameters["$catchupSource"].Value = (object?)draft.CatchupSource ?? DBNull.Value;
        parameters["$catchupType"].Value = (object?)draft.CatchupType ?? DBNull.Value;
        parameters["$catchupCorrection"].Value = draft.CatchupCorrectionMin;
        parameters["$epgId"].Value = (object?)draft.EpgChannelId ?? DBNull.Value;
        parameters["$direct"].Value = (object?)draft.DirectSource ?? DBNull.Value;
        parameters["$drm"].Value = (object?)draft.DrmScheme ?? DBNull.Value;

        _insertChannel.ExecuteNonQuery();
        _written++;
        return true;
    }

    public void Commit()
    {
        if (_completed)
        {
            throw new InvalidOperationException("The import session was already committed.");
        }

        _transaction.Commit();
        _completed = true;
    }

    public void Dispose()
    {
        _insertChannel.Dispose();
        _selectCategory.Dispose();
        _insertCategory.Dispose();

        if (!_completed)
        {
            try
            {
                _transaction.Rollback();
            }
            catch (SqliteException)
            {
                // The connection may already be gone; a rollback failure has nothing left to save.
            }
        }

        _transaction.Dispose();
        _connection.Dispose();
    }

    private long ResolveCategory(string name)
    {
        var key = string.IsNullOrWhiteSpace(name) ? "Sem categoria" : name.Trim();
        if (_categoryIds.TryGetValue(key, out var cached))
        {
            return cached;
        }

        _selectCategory.Parameters["$name"].Value = key;
        var existing = _selectCategory.ExecuteScalar();
        long id;
        if (existing is not null and not DBNull)
        {
            id = Convert.ToInt64(existing, System.Globalization.CultureInfo.InvariantCulture);
        }
        else
        {
            _insertCategory.Parameters["$name"].Value = key;
            _insertCategory.ExecuteNonQuery();

            _selectCategory.Parameters["$name"].Value = key;
            id = Convert.ToInt64(_selectCategory.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
        }

        _categoryIds[key] = id;
        return id;
    }
}
