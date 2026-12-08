namespace OwnTV.Infrastructure.Storage;

internal sealed record Migration(int Version, string Description, string Sql);

/// <summary>
/// Forward-only schema migrations, tracked with <c>PRAGMA user_version</c>.
/// Never edit a shipped migration: append a new one instead.
/// </summary>
internal static class Migrations
{
    internal static IReadOnlyList<Migration> All { get; } =
    [
        new(
            1,
            "catalog: sources, categories, channels, profiles",
            """
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                kind TEXT NOT NULL,
                url TEXT,
                updated_at_ms INTEGER NOT NULL
            );

            CREATE UNIQUE INDEX ux_sources_kind_url ON sources(kind, url) WHERE url IS NOT NULL;

            CREATE TABLE categories (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                name TEXT NOT NULL,
                UNIQUE (source_id, name)
            );

            CREATE TABLE channels (
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                native_id TEXT NOT NULL,
                name TEXT NOT NULL,
                name_search TEXT NOT NULL,
                sort_key TEXT NOT NULL,
                category_id INTEGER NOT NULL REFERENCES categories(id),
                stream_url TEXT NOT NULL,
                logo_url TEXT,
                is_radio INTEGER NOT NULL DEFAULT 0,
                version_ms INTEGER NOT NULL DEFAULT 0,
                version_device TEXT NOT NULL DEFAULT '',
                deleted INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (source_id, native_id)
            ) WITHOUT ROWID;

            CREATE INDEX ix_channels_sort ON channels(sort_key, source_id, native_id);
            CREATE INDEX ix_channels_category ON channels(category_id, sort_key, source_id, native_id);
            CREATE INDEX ix_channels_source ON channels(source_id);

            CREATE TABLE profiles (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                is_kids INTEGER NOT NULL DEFAULT 0,
                pin_hash TEXT,
                is_current INTEGER NOT NULL DEFAULT 0
            );

            INSERT INTO profiles (name, is_kids, pin_hash, is_current)
            VALUES ('Default', 0, NULL, 1);

            CREATE TABLE settings (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            ) WITHOUT ROWID;
            """),

        new(
            2,
            "local sync: paired devices, auto-sync agreements, replay nonces",
            """
            CREATE TABLE paired_devices (
                device_id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                secret TEXT NOT NULL,
                address TEXT NOT NULL,
                port INTEGER NOT NULL,
                paired_at_ms INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE auto_sync_agreements (
                device_id TEXT PRIMARY KEY REFERENCES paired_devices(device_id) ON DELETE CASCADE,
                sections TEXT NOT NULL,
                local_profile_id INTEGER NOT NULL,
                their_profile_name TEXT NOT NULL,
                gap_ms INTEGER NOT NULL,
                last_attempt_ms INTEGER NOT NULL,
                last_success_ms INTEGER NOT NULL,
                failures INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE TABLE sync_nonces (
                nonce TEXT PRIMARY KEY,
                received_at_ms INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE INDEX ix_sync_nonces_received ON sync_nonces(received_at_ms);
            """),

        new(
            3,
            "local sync: replicated facts per backup section",
            """
            CREATE TABLE sync_facts (
                section TEXT NOT NULL,
                entity_key TEXT NOT NULL,
                json TEXT NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                device_id TEXT NOT NULL,
                deleted INTEGER NOT NULL,
                PRIMARY KEY (section, entity_key)
            ) WITHOUT ROWID;

            CREATE INDEX ix_sync_facts_stamp ON sync_facts(section, updated_at_ms);
            """),

        new(
            4,
            "epg: cached programmes with catch-up URLs",
            """
            CREATE TABLE epg_programmes (
                channel_key TEXT NOT NULL,
                start_ms INTEGER NOT NULL,
                end_ms INTEGER NOT NULL,
                title TEXT NOT NULL,
                description TEXT,
                catchup_url TEXT,
                PRIMARY KEY (channel_key, start_ms)
            ) WITHOUT ROWID;

            CREATE INDEX ix_epg_programmes_window ON epg_programmes(channel_key, start_ms, end_ms);
            """),

        new(
            5,
            "sources: re-sync origin and category regex filter",
            """
            ALTER TABLE sources ADD COLUMN import_origin TEXT;
            ALTER TABLE sources ADD COLUMN category_regex TEXT NOT NULL DEFAULT '';
            """),

        new(
            6,
            "sources: category filter is global, not per provider",
            """
            ALTER TABLE sources DROP COLUMN category_regex;
            """),

        new(
            7,
            "shell: local watch history for the Home carousel",
            """
            CREATE TABLE watch_history (
                channel_key TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                category TEXT,
                logo_url TEXT,
                watched_at_ms INTEGER NOT NULL
            ) WITHOUT ROWID;

            CREATE INDEX ix_watch_history_recent ON watch_history(watched_at_ms DESC);
            """),

        new(
            8,
            "epg: per-portal sync settings and provenance",
            """
            ALTER TABLE sources ADD COLUMN epg_enabled INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE sources ADD COLUMN epg_refresh_hours INTEGER NOT NULL DEFAULT 6;
            ALTER TABLE sources ADD COLUMN epg_use_logos INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE sources ADD COLUMN epg_last_sync_ms INTEGER;
            ALTER TABLE sources ADD COLUMN epg_status INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE sources ADD COLUMN epg_channels INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE sources ADD COLUMN epg_programmes INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE epg_programmes ADD COLUMN epg_source_id INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE epg_programmes ADD COLUMN fetched_at_ms INTEGER NOT NULL DEFAULT 0;

            UPDATE sources
               SET epg_refresh_hours = COALESCE(
                       (SELECT CAST(value AS INTEGER) FROM settings WHERE key = 'epg.refreshHours'), 6)
             WHERE kind = 'stalker';

            UPDATE sources
               SET epg_last_sync_ms = (SELECT value FROM settings WHERE key = 'epg.lastUpdatedMs'),
                   epg_status = 2,
                   epg_channels = 0,
                   epg_programmes = 0
             WHERE kind = 'stalker'
               AND id = (SELECT MIN(id) FROM sources WHERE kind = 'stalker');

            UPDATE epg_programmes
               SET epg_source_id = (SELECT MIN(id) FROM sources WHERE kind = 'stalker')
             WHERE epg_source_id = 0
               AND EXISTS (SELECT 1 FROM sources WHERE kind = 'stalker');
            """),

        new(
            9,
            "vod: movies, series, episodes, resume, favourites and downloads",
            """
            CREATE TABLE vod_titles (
                source_id INTEGER NOT NULL REFERENCES sources(id) ON DELETE CASCADE,
                native_id TEXT NOT NULL,
                kind INTEGER NOT NULL,
                name TEXT NOT NULL,
                name_search TEXT NOT NULL,
                sort_key TEXT NOT NULL,
                category_name TEXT NOT NULL,
                stream_url TEXT NOT NULL,
                poster_url TEXT,
                backdrop_url TEXT,
                year INTEGER,
                rating REAL,
                duration_secs INTEGER,
                plot TEXT,
                genres_json TEXT,
                added_at_ms INTEGER NOT NULL DEFAULT 0,
                provider_name TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (source_id, native_id)
            ) WITHOUT ROWID;

            CREATE INDEX ix_vod_titles_list ON vod_titles(kind, category_name, sort_key, source_id, native_id);
            CREATE INDEX ix_vod_titles_search ON vod_titles(kind, name_search);
            CREATE INDEX ix_vod_titles_source ON vod_titles(source_id);

            CREATE TABLE vod_episodes (
                source_id INTEGER NOT NULL,
                series_native_id TEXT NOT NULL,
                native_id TEXT NOT NULL,
                season_number INTEGER NOT NULL DEFAULT 0,
                episode_number INTEGER NOT NULL DEFAULT 0,
                name TEXT NOT NULL,
                name_search TEXT NOT NULL,
                stream_url TEXT NOT NULL,
                still_url TEXT,
                plot TEXT,
                duration_secs INTEGER,
                air_date TEXT,
                sort_key TEXT NOT NULL,
                PRIMARY KEY (source_id, series_native_id, native_id)
            ) WITHOUT ROWID;

            CREATE INDEX ix_vod_episodes_series ON vod_episodes(source_id, series_native_id, season_number, episode_number);

            CREATE TABLE vod_favorites (
                profile_id INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                item_key TEXT NOT NULL,
                added_at_ms INTEGER NOT NULL,
                PRIMARY KEY (profile_id, item_key)
            ) WITHOUT ROWID;

            CREATE TABLE vod_history (
                profile_id INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                item_key TEXT NOT NULL,
                watched_at_ms INTEGER NOT NULL,
                PRIMARY KEY (profile_id, item_key)
            ) WITHOUT ROWID;

            CREATE INDEX ix_vod_history_recent ON vod_history(profile_id, watched_at_ms DESC);

            CREATE TABLE vod_hidden (
                profile_id INTEGER NOT NULL,
                item_key TEXT NOT NULL,
                PRIMARY KEY (profile_id, item_key)
            ) WITHOUT ROWID;

            CREATE TABLE vod_progress (
                profile_id INTEGER NOT NULL,
                item_key TEXT NOT NULL,
                position_ms INTEGER NOT NULL,
                duration_ms INTEGER NOT NULL,
                updated_at_ms INTEGER NOT NULL,
                PRIMARY KEY (profile_id, item_key)
            ) WITHOUT ROWID;

            CREATE TABLE vod_metadata (
                item_key TEXT PRIMARY KEY,
                tmdb_id TEXT,
                title_art_url TEXT,
                backdrop_url TEXT,
                overview TEXT,
                genres_json TEXT,
                cast_json TEXT,
                trailer_key TEXT,
                rating REAL,
                year INTEGER,
                fetched_at_ms INTEGER NOT NULL DEFAULT 0
            ) WITHOUT ROWID;

            CREATE TABLE vod_downloads (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                item_key TEXT NOT NULL,
                title TEXT NOT NULL,
                url TEXT NOT NULL,
                target_path TEXT NOT NULL,
                state INTEGER NOT NULL DEFAULT 0,
                error TEXT,
                bytes_done INTEGER NOT NULL DEFAULT 0,
                bytes_total INTEGER,
                added_at_ms INTEGER NOT NULL
            );

            CREATE TABLE vod_locked_categories (
                category_name TEXT PRIMARY KEY,
                locked INTEGER NOT NULL DEFAULT 1
            ) WITHOUT ROWID;
            """),

        new(
            10,
            "filters: include Portuguese VOD categories in the legacy allowlist",
            """
            UPDATE settings
               SET value = '(?:\bPT\b|\bportugal\b|\bportuguese\b)'
             WHERE key = 'sources.categoryRegex'
               AND value = '(?:\bPT\b|\bportugal\b)';
            """),

        new(
            11,
            "watching: local programme reminders with no capture service",
            """
            CREATE TABLE IF NOT EXISTS recording_schedules (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                channel_key TEXT NOT NULL,
                channel_name TEXT NOT NULL,
                title TEXT NOT NULL,
                start_utc_ms INTEGER NOT NULL,
                end_utc_ms INTEGER NOT NULL,
                logo_url TEXT,
                created_at_utc_ms INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_recording_schedules_start ON recording_schedules(start_utc_ms);
            """),

        new(
            12,
            "f2: Xtream accounts, standalone EPG feeds, catch-up and network settings",
            """
            ALTER TABLE sources ADD COLUMN username TEXT;
            ALTER TABLE sources ADD COLUMN password TEXT;
            ALTER TABLE sources ADD COLUMN user_agent TEXT;
            ALTER TABLE sources ADD COLUMN referer TEXT;
            ALTER TABLE sources ADD COLUMN prefer_hls INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE sources ADD COLUMN catchup_days INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE sources ADD COLUMN catchup_prefer_hls INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE sources ADD COLUMN server_time_zone TEXT;
            ALTER TABLE sources ADD COLUMN give_up_ms INTEGER NOT NULL DEFAULT 0;

            DROP INDEX IF EXISTS ux_sources_kind_url;
            CREATE UNIQUE INDEX ux_sources_kind_url_account ON sources(kind, url, username) WHERE url IS NOT NULL;

            ALTER TABLE channels ADD COLUMN catchup INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE channels ADD COLUMN catchup_days INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE channels ADD COLUMN catchup_source TEXT;
            ALTER TABLE channels ADD COLUMN catchup_type TEXT;
            ALTER TABLE channels ADD COLUMN catchup_correction_min INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE channels ADD COLUMN epg_channel_id TEXT;
            ALTER TABLE channels ADD COLUMN direct_source TEXT;

            CREATE TABLE epg_feeds (
                id INTEGER PRIMARY KEY,
                name TEXT NOT NULL,
                url TEXT NOT NULL UNIQUE,
                user_agent TEXT,
                last_sync_ms INTEGER,
                last_error TEXT,
                sort_order INTEGER NOT NULL DEFAULT 0
            );
            """),

        new(
            13,
            "f3: DRM scheme declaration without key material",
            """
            ALTER TABLE channels ADD COLUMN drm_scheme TEXT;
            """),

        new(
            14,
            "f5: download ramp state, capture scheduling and reminder fire log",
            """
            ALTER TABLE vod_downloads ADD COLUMN provider TEXT;
            ALTER TABLE vod_downloads ADD COLUMN speed_bps INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE vod_downloads ADD COLUMN eta_seconds INTEGER;
            ALTER TABLE vod_downloads ADD COLUMN connections INTEGER NOT NULL DEFAULT 1;

            ALTER TABLE recording_schedules ADD COLUMN capture INTEGER NOT NULL DEFAULT 0;
            ALTER TABLE recording_schedules ADD COLUMN lead_minutes INTEGER NOT NULL DEFAULT 5;

            CREATE TABLE IF NOT EXISTS local_recordings (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                schedule_id INTEGER NOT NULL,
                channel_key TEXT NOT NULL,
                channel_name TEXT NOT NULL,
                title TEXT NOT NULL,
                target_path TEXT NOT NULL,
                state INTEGER NOT NULL,
                error TEXT,
                start_utc_ms INTEGER NOT NULL,
                end_utc_ms INTEGER NOT NULL,
                bytes INTEGER NOT NULL DEFAULT 0,
                updated_at_utc_ms INTEGER NOT NULL
            );

            CREATE INDEX IF NOT EXISTS ix_local_recordings_start ON local_recordings(start_utc_ms);

            CREATE TABLE IF NOT EXISTS reminder_fired (
                schedule_id INTEGER PRIMARY KEY,
                fired_at_utc_ms INTEGER NOT NULL
            );
            """),

        new(
            15,
            "home: TMDB Trending snapshots per IPTV source",
            """
            CREATE TABLE IF NOT EXISTS trending_snapshots (
                source_id INTEGER PRIMARY KEY REFERENCES sources(id) ON DELETE CASCADE,
                status INTEGER NOT NULL,
                language TEXT NOT NULL,
                refreshed_at_ms INTEGER NOT NULL,
                candidate_fetched_at_ms INTEGER NOT NULL,
                next_refresh_at_ms INTEGER NOT NULL
            );

            CREATE TABLE IF NOT EXISTS trending_items (
                source_id INTEGER NOT NULL REFERENCES trending_snapshots(source_id) ON DELETE CASCADE,
                position INTEGER NOT NULL,
                kind INTEGER NOT NULL,
                item_key TEXT NOT NULL,
                tmdb_id INTEGER NOT NULL,
                title TEXT NOT NULL,
                year INTEGER,
                poster_url TEXT,
                backdrop_url TEXT,
                overview TEXT,
                rating REAL,
                trailer_key TEXT,
                PRIMARY KEY (source_id, position)
            );
            """),
        new(
            16,
            "home: TMDB title logo on Trending items",
            "ALTER TABLE trending_items ADD COLUMN logo_url TEXT;"),
        new(
            17,
            "home: TMDB Trending feed rank on items",
            "ALTER TABLE trending_items ADD COLUMN trending_rank INTEGER NOT NULL DEFAULT 0;"),
        new(
            18,
            "sources: per-section enabled scope",
            """
            ALTER TABLE sources ADD COLUMN sync_live INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE sources ADD COLUMN sync_movies INTEGER NOT NULL DEFAULT 1;
            ALTER TABLE sources ADD COLUMN sync_series INTEGER NOT NULL DEFAULT 1;
            """),
        new(
            19,
            "epg: link standalone feeds to the playlist that registered them",
            """
            ALTER TABLE epg_feeds ADD COLUMN source_id INTEGER;
            CREATE INDEX IF NOT EXISTS ix_epg_feeds_source ON epg_feeds(source_id);
            """),
        new(
            20,
            "vod: lazy episode cache freshness",
            "ALTER TABLE vod_titles ADD COLUMN episodes_synced_at INTEGER NOT NULL DEFAULT 0;"),
    ];
}
