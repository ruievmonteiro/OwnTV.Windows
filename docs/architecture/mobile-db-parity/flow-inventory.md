# Room `Flow` inventory and reactivity analysis

> Reference: OwnTV_Core `core-1.0.72`, Room v57. Analysis date: 2026-12-11.
> Revises ADR-004. Call sites were scanned across OwnTV_Core Kotlin sources (tests excluded); the
> DAO query bodies are listed in `traceability-matrix.md`.

## Summary

- **75 Flow-returning DAO methods across 20 DAOs.** (The remaining 4 DAOs — `MetadataDao`,
  `SubtitleDao`, `TvProviderProgramDao`, `TombstoneDao`, `CatalogBackfillDao` except
  `observeFilling`, `EpgDao` except those listed, etc. — expose snapshot reads only; see per-DAO
  counts. Precisely: 20 DAOs contain at least one Flow; all 24 DAOs were scanned.)
- **47 distinct query names.** Several DAOs expose count/list variants of the same query
  (`countAll` + `countAllExcluding`, `recentlyWatched*`, `observe*Progress`, …).
- **Shape preserved on Windows.** Each Flow query body has an identical snapshot DAO method; reactive
  consumers can wrap it in `MobileDatabase.Observe(query, tables…)` (`MobileFlow<T>`, no polling,
  emission on committed invalidation of watched tables). No Flow method was dropped.

## Per-DAO Flow methods

| DAO | Flow count | Methods |
|---|---:|---|
| `CatalogBackfillDao` | 1 | `observeFilling` |
| `CategoryDao` | 2 | `observe`, `count` |
| `ChannelDao` | 14 | `countByCategory`, `observeCountsByCategory`, `countAll`, `countAllExcluding`, `observeCatchupCount`, `observeCatchupCountExcluding`, `favoritesListAlpha`, `countFavorites`, `countHistory`, `countFavoritesExcluding`, `countHistoryExcluding`, `recentlyWatched`, `recentlyWatchedWithTimestamp`, `recentlyWatchedWithTimestampFiltered` |
| `ContentOrderDao` | 1 | `observeContextKeys` |
| `CustomCategoryDao` | 5 | `observeContextKeys`, `observeCountsByContexts`, `observeCountsByContextsExcluding`, `countMembers`, `countMembersExcluding` |
| `DownloadDao` | 3 | `observeForProfile`, `observeForSeries`, `count` |
| `EpgDao` | 3 | `upcoming`, `countForSource`, `observeChannelIcons` |
| `FavoriteDao` | 3 | `isFavorite`, `count`, `observeFavoriteIds` |
| `HistoryDao` | 3 | `count`, `observeMostRecent`, `observeMostRecentOfType` |
| `MovieDao` | 9 | `countByCategory`, `observeCountsByCategory`, `countAll`, `countAllExcluding`, `countFavorites`, `countHistory`, `countFavoritesExcluding`, `countHistoryExcluding`, `recentlyWatched` |
| `PlaybackPrefsDao` | 2 | `observeZoomCount`, `observeVolumeCount` |
| `PlaybackQuirkDao` | 3 | `observePinned`, `observeAudioOnly`, `observeAudioDelayCount` |
| `ProfileDao` | 2 | `observeAll`, `observeById` |
| `ProgressDao` | 4 | `observe`, `observeSeriesEpisodeProgress`, `observeMovieProgress`, `observeLatestEpisodeProgressPerSeries` |
| `RecordingDao` | 3 | `observeForProfile`, `observeRunning`, `observeRules` |
| `ReminderDao` | 2 | `observeForProfile`, `observeAll` |
| `SeriesDao` | 10 | `countByCategory`, `observeCountsByCategory`, `countAll`, `countAllExcluding`, `countFavorites`, `countHistory`, `countFavoritesExcluding`, `countHistoryExcluding`, `seasons`, `episodesBySeries` |
| `SeriesSortOrderDao` | 1 | `observe` |
| `SourceDao` | 2 | `observeAll`, `observeForProfile` |
| `TrendingDao` | 2 | `observeAllItems`, `observeStatesForSources` |

## Consumer classification (Mobile call-site scan)

### Streaming / reactive consumers

Require `MobileFlow`, not just `.first()`. Verified call sites include:

- `CatalogBackfillDao.observeFilling` → `LibraryLoading` (`flatMapLatest` over `observeFilling`).
- `CategoryDao.observe` → `CategoryLockView`, `EpgLogoStore` (`flatMapLatest`), `CategoryOrdering`
  paths that render reactive categories; `CategoryRestore` uses `.first()`.
- `ChannelDao.countAll`, `countAllExcluding`, `countByCategory`, `countFavorites`, `countFavoritesExcluding`,
  `countHistory`, `countHistoryExcluding`, `observeCatchupCount`, `observeCatchupCountExcluding`,
  `observeCountsByCategory`, `favoritesListAlpha`, `recentlyWatched`, `recentlyWatchedWithTimestamp`,
  `recentlyWatchedWithTimestampFiltered` → `LiveQueries`, `VodQueries`, `HomeFeed`, `SearchReader`,
  `TvHomeRepository`, `NavVisibility` pipelines (`combine`, `flatMapLatest`, `.map`, `.filter`, exposed
  `Flow`s; some also `.first()` call sites).
- `CustomCategoryDao.observeContextKeys`, `observeCountsByContexts`, `observeCountsByContextsExcluding`,
  `countMembers`, `countMembersExcluding` → `LiveQueries`, `VodQueries` (`combine`/`flatMapLatest`).
- `ContentOrderDao.observeContextKeys` → content-order paging pipelines; some one-shot `.first()`.
- `DownloadDao.observeForProfile`, `observeForSeries`, `count` → `DownloadManager` (+ consumers
  subscribed to `DownloadManager.observe*`).
- `EpgDao.upcoming`, `countForSource`, `observeChannelIcons` → `LiveEpgReader` paths, `EpgLogoStore`
  (`collectLatest`, `flatMapLatest`); `upcoming` itself has `.first()` call sites too.
- `FavoriteDao.isFavorite`, `count`, `observeFavoriteIds` → content lists, profile-scoped favorites.
- `HistoryDao.count`, `observeMostRecent`, `observeMostRecentOfType` → home/top-bar, per-type rails.
- `MovieDao` counts + `recentlyWatched` → `VodQueries`, `HomeFeed`, `SearchReader`, `TvHomeRepository`.
- `PlaybackPrefsDao.observeZoomCount`, `observeVolumeCount` → `PlaybackPrefsStore` (Settings chips,
  `stateIn`).
- `PlaybackQuirkDao.observePinned`, `observeAudioOnly`, `observeAudioDelayCount` → `ForceMpvStore`,
  `VodEngineStore`, `AudioOnlyStore`, `PlaybackPrefsStore` (`emitAll`, `map`, `stateIn`).
- `ProfileDao.observeAll`, `observeById` → `ProfileManager`, profile switching UI.
- `ProgressDao.observe`, `observeSeriesEpisodeProgress`, `observeMovieProgress`,
  `observeLatestEpisodeProgressPerSeries`, plus related `ProgressDao` Flows → resume rails, series
  episode progress, movie progress.
- `RecordingDao.observeForProfile`, `observeRunning`, `observeRules` → `RecordingManager`; reminder/
  recording screens subscribed to those `Flow`s.
- `ReminderDao.observeForProfile`, `observeAll` → `ReminderManager` (`combine` with ticking `Flow`;
  per-profile lists).
- `SeriesDao` counts, `seasons`, `episodesBySeries` → series lists, per-series episode views;
  `episodesBySeries` has `.first()` call sites too.
- `SeriesSortOrderDao.observe` → series episode view ordering.
- `SourceDao.observeAll`, `observeForProfile` → `SourceRepository`, `ActiveSources`, source pickers
  (`combine`, `flatMapLatest`, `.first()`, `.map`).
- `TrendingDao.observeAllItems`, `observeStatesForSources` → Trending screens/hubs.

### One-shot / snapshot consumers

Present in Mobile for the same Flow-returning DAOs without requiring invalidation; `.first()` emits
once after DB state at subscription. Verified call sites include `.first()`, `.firstOrNull`, `async`
reads in `SearchReader`, `HomeFeed`, `Launcher*`, `LauncherRecommendationPlanner`, `CategoryRestore`,
`CategoryOrdering`, `CategoryLockFlow`, `EpgRepository`, `LiveMatchCardService` (where receiver name
matches but type is unrelated), backup/restore (`UserDataResolver`, `BackupManager`), sync
(`M3uVodResort`, `UserDataResolver`, `CategoryRestore`), `ReminderManager`, and `CatalogBackfillDao`
consumers. One-shot callers can keep using the snapshot DAO methods on Windows.

### Windows baseline

Legacy Windows repositories expose snapshot `Task<T>` queries, not `Flow`. `ProfileManager` already
has a `Changed` event; views re-render/reload explicitly. `SqliteTrendingStore` (legacy) has its own
mechanics; it is a Wave 3 consumer, not evidence that `MobileFlow` is unnecessary for Mobile parity.
No legacy Windows consumer was migrated in Wave 0 or in this revision.

## `MobileFlow` contract

```csharp
using var subscription = mobileDb.Observe(
        async (connection, ct) => await CategoryDao.ObserveAsync(connection, sourceIds, type, ct),
        tables: ["categories", "sources"])
    .Subscribe(observer);
```

- Initial emission of current value.
- Re-query when any committed transaction has inserted/updated/deleted rows in a watched table.
- `*` invalidation (rollback) re-queries; no invalidation for unwatched tables.
- `tables` omitted → all tables.
- Re-queries are serialized per subscription; concurrent invalidations are re-evaluated after the
  in-flight query completes; emissions are not polled.
- Re-query failures are reported to `IObserver.OnError`.
- `Dispose` unsubscribes.

Acceptance tests: `MobileFlowTests` (initial + change emission, table filtering, commit-inside-
transaction, rollback re-read, unsubscribe); `MobileFlowRoomSemanticsTests` (WITHOUT ROWID;
`ON CONFLICT REPLACE`; truncate DELETE; `SAVEPOINT`; `RELEASE`; `ROLLBACK TO SAVEPOINT`; outer
commit/rollback; no intermediate/reverted states; multiple connections; native callback rooting +
disposal); `MobileDaoQueryTests` proves snapshot query correctness for the wrapped queries.
