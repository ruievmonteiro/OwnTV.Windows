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
            """)
    ];
}
