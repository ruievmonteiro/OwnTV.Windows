# EPG traceability matrix (Wave 4)

> Scope: OwnTV Mobile (Room v57) EPG persistence → Windows implementation on `MobileDatabase`.
> Companion to `traceability-matrix.md` (schema/DAO level) and `consumer-inventory.md` (legacy
> consumers). Status: ported and wired in `AppServices` on branch `wave4-epg`; pending approval.
> Last updated: 2026-12-11.

## Entities and tables

| Mobile (Room v57) | Windows implementation | Notes |
|---|---|---|
| `epg_channels` (`id`, `sourceId`, `epgChannelId`, `displayName`, `iconUrl`, `normName`, `normId`; unique `(sourceId, epgChannelId)`) | `EpgChannelEntity` + `MobileMappers.MapEpgChannel` (Wave 0) | Directory rows created on batch apply for channels seen in the batch; existing rows untouched (`ON CONFLICT DO NOTHING`) |
| `epg_programmes` (`id`, `sourceId`, `epgChannelId`, `startMs`, `stopMs`, `title`, `description`, `contentHash`, `categories`, `year`, `rating`, `lengthMin`, `episode`; unique `(sourceId, epgChannelId, startMs)`) | `EpgProgrammeEntity` (Wave 0) | Windows fields beyond the port (categories/year/rating/length/episode) stored empty by the Windows store; `contentHash` = 0 (sync metadata, unused by Windows reads) |
| — (no Room column) | `windows_programme_extensions` (`programmeId`, `catchupUrl`) | Catch-up URL is a Windows playback requirement; extension upserted/deleted with each batch row |
| — (no Room table) | `windows_epg_feeds` (`id` negative, `name`, `url`, `userAgent`, `sourceId`, `sortOrder`, `lastSyncMs`, `lastError`) | Windows-only XMLTV feed registry (legacy `epg_feeds` responsibilities, migration v5); feed programmes live in Room tables under the negative feed id, exactly like the legacy store |

## DAOs and operations (`EpgDao`, ported Wave 0, exercised by Wave 4 tests)

| Operation group | DAO methods | Windows consumer |
|---|---|---|
| Channel upsert | `UpsertChannelsAsync` | via `MobileEpgStore.ApplyAsync` (insert-if-missing SQL in store) |
| Programme upsert | `UpsertProgrammesAsync`, `DeleteProgrammesByIdsAsync`, `DeleteProgrammesForChannelsAsync` | `MobileEpgStore.ApplyAsync` (id-preserving `ON CONFLICT DO UPDATE` on the natural key) |
| Pruning | `PruneAsync` (stop < cutoff), `PruneFutureAsync`, `PruneOutsideWindowAsync` | Apply prunes `stopMs < now-7d` in the same transaction (legacy retention) |
| Current / next / previous | `PreviousProgrammeAsync` (last stop ≤ now), `UpcomingAsync`, `CountUpcomingForChannelAsync` | DAO-level Mobile parity (tests); Windows guide uses window queries |
| By channel / window | `ProgrammesForChannelAsync`, `ProgrammeSummariesForChannel(s)Async`, `TitlesInWindowAsync`, `ProgrammeSummariesByIdsAsync` | `MobileProgrammeQuery` window reads |
| Search | `SearchTitlesAsync`, `SearchTitlesAsciiAsync` | DAO-level (no Windows port consumer yet) |
| Coverage/counts | `CoverageDaysAsync`, `HasProgrammesBetweenAsync`, `CountForSourceAsync`, `CountForSourcesAsync`, `CountGuideChannelsAsync`, `GuideChannelNamesAsync`, `GuideProgrammeChannelIdsAsync`, `ObserveChannelIconsAsync`, `SourcesWithIconsForAsync`, `EpgChannelIdsForSourceAsync` | DAO-level Mobile parity |
| Maintenance | `ClearSourceAsync`, `ClearChannelForSourcesAsync`, `ClearChannelsForSourceAsync`, `DeleteChannelsByEpgIdsAsync`, `NewestProgrammeIdAsync`, `ProgrammeByIdAsync`, `ProgrammeDescription(s)Async`, `SportsProgrammesAsync` | DAO-level; source deletion cascades via catalog delete + feed removal in `AppServices` |

## Windows ports (stores/queries wired in `AppServices`)

| Port | Implementation | Semantics preserved |
|---|---|---|
| `IEpgStore.ApplyAsync(sourceId, batch)` | `MobileEpgStore` | One transaction: channels created, programmes upserted (natural key, ids preserved), catch-up extensions synced, 7-day prune, `epg.lastUpdatedMs` stamp in `windows_meta`. Concurrency: per-source/feed gate + per-source fetched-at stamp (`epg.fetched.{sourceId}`) — a stale batch finishing late is a no-op returning 0 (legacy per-row guard expressed at batch granularity; no non-Room column added) |
| `IEpgStore.LastUpdatedAsync` | `MobileEpgStore` | `windows_meta['epg.lastUpdatedMs']` |
| `IProgrammeQuery.StreamAsync/ListAsync(GuideWindow)` | `MobileProgrammeQuery` | Overlap window, `(epgChannelId, startMs)` order, in-memory key filter, `EpgPriority.Resolve` feed priority in `ListAsync` |
| `IEpgFeedStore` (all 14 methods) | `MobileEpgFeedStore` | Negative ids, sort-order priority, link/mark/move, JSON export/import with programme+channel source-id remap, linked-feed removal cascades |
| `IEpgSettingsStore` | `MobileEpgSettingsStore` | Same `epg.*` keys + validation/clamps in `windows_meta`; per-portal MACs under `stalker.mac.*` |
| EPG sources (fetch/parse) | unchanged (`XmltvEpgSource`, `StalkerEpgSource`, Xtream schedule) | Network/parsing stay outside transactions; only promotion is transactional |

## Associations and integrity

- Per-source EPG (Xtream/Stalker): programmes keyed by catalog `sourceId` + `epgChannelId`
  (= catalog channel `epgChannelId`/native-id prefix from Wave 2). Catalog channel changes do not
  cascade-delete programmes (no FK in Room schema); stale rows age out via the 7-day prune and
  feed/source removal paths delete by `sourceId`.
- Feed EPG (XMLTV): programmes keyed by the negative feed id; a feed linked to a source
  (`windows_epg_feeds.sourceId`) is removed with that source (`RemoveBySourceAsync` in
  `AppServices.DeleteSourceAsync`).
- Guide priority: `EpgPriority.Resolve` prefers earlier feeds on overlap, then dedupes by
  title+overlap — unchanged Core logic, now over Room rows.

## Tests

`MobileEpgTests` (6): atomic apply + id-preserving upsert + prune + catch-up extension + stamp;
cancelled apply rollback; window/overlap/order/feed-priority + DAO current/next semantics;
feed lifecycle (negative ids, move, mark, merge remap, linked removal); settings
validation/MACs; integration (feed apply → guide query → `MobileFlow` emission → restart
persistence). `MobileDaoQueryTests` covers the remaining `EpgDao` surface from Wave 0.
