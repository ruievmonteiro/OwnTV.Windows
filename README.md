# OwnTV.Windows

Native Windows client for OwnTV: WPF + `libmpv` + Local Sync with the mobile app.

## Status

| Milestone | Scope | State |
| --- | --- | --- |
| M0 | libmpv embedded in a WPF `HwndHost` | done (manual go/no-go) |
| M1 | SQLite catalog, migrations, M3U import, 50k-channel UI gate | done |
| M2 | Local Sync (pairing, discovery, merge, auto-sync) | done |
| M3 | `.own` backup codec (encryption, assets, file I/O) | done |
| M4 | EPG / catch-up (Stalker XMLTV) | done |
| M4.1 | Stalker live channels + stream resolution | done |
| M5 | Polish, installer, updates | done (portable ZIP; updates disabled for private repo) |
| M6 | Global category REGEX allowlist, source re-sync, PT-PT/EN-US UI | done |
| M7 | Dark single-window shell, Home/Keep watching, UI scale | done |
| M7.1 | More destination and Local sync leaf | done |
| M8 | More counts and profile card (Switch + manager) | done |
| M9 | Favorites leaf (live + VOD, filters, persisted favorites) | done |
| M10 | Watch history leaf (live/VOD, resume, remove, clear) | done |
| M11 | Backup & restore leaf (last backup, selection, password, remote/share) | done |
| M12 | In-app error log viewer (export, clear, details) | done |
| M13 | About page and dedicated Downloads leaf | done |
| M14 | More parity hardening (navigation, PIN, i18n, tests, device validation) | done (LAN device check pending) |

## Delivery phases (F0–F8)

Core is the source of truth; this client reimplements its contracts in C#/WPF. Agreed order: close **F0**, then **F1**, then **F2**, then F3–F8 in sequence.

| Phase | Scope | State |
| --- | --- | --- |
| F0 · Protocol | Canonical Core→Windows spec: `/sync/*` vs `/owntv/v1/*`, ports `8710/8711` vs `8090` + `_owntv._tcp.` NSD, `method|path|time|nonce\|sha256(body)` signing with lowercase headers, `OWNTVBK1`/field-AES-GCM/PBKDF2 210k vs `OWNTVENC1`/100k; schema negotiation, temporary dual adapter and golden fixtures from Core (1.0.72 pinned / 1.0.73 unreleased) | blocking — code and Core 1.0.72 golden fixtures done (real paired Mobile); canonical spec and 1.0.73 fixtures pending |
| F1 · Sync/backup/data | Core-compatible import/export, VER+ dry-run/diff before merge, per-section auto-sync agreements (favorites, history, resume, playlists, settings), tombstones, merge/replace/keep both, profiles in use | planned |
| F2 · Sources/EPG/catch-up | Real Xtream (`SettingsView.xaml.cs:1713`), extra EPG feeds with priority/fill/logos/refresh, per-playlist quirks (Referer, HLS, TZ, give-up), proxy/DNS, enable `guide_catchup` and the player catch-up button | planned |
| F3 · Engine/playback | `PlaybackEngine` contract plus a second engine (evaluate Media Foundation/WinRT) with a fallback ladder, playback speed, skip intro via TheIntroDB, DRM (PlayReady/ClearKey mapping and explicit refusal), timeshift/rewind and live buffer | planned |
| F4 · Player/UX | Dynamic stream info from real mpv properties, online subtitles via OpenSubtitles with timing/volume adjustments, PiP/mini/floating, equivalent gestures | planned |
| F5 · Library/Home | VOD rows on Home from history, hero trailer, specials, multi-connection download limits, recording engine with stream capture and reminder alerts | planned |
| F6 · Profiles/i18n | Real filter for the kids profile (not just a label), consistent PIN/category lock, remove remaining “N/A” leaves, expand PT-PT/EN-US to 26 languages from Core strings | in progress — F6a (More M8–M14) done; rest planned |
| F7 · Sports | Sports Hub (scores/calendar/leagues), game pages, alerts and multiview | planned |
| F8 · Validation/rollout | Windows × Mobile 1.0.72/1.0.73 interoperability matrix, per-feature flags, sync/backup/playback E2E, supported-version docs | planned |

F6a is the More work previously labelled F1; the M8–M14 rows below belong to F6a, not to phase F1.

## More roadmap (F6a)

- **M8** feeds the More rows with real values: favorite/history/download counts, last backup, Local sync state, error count and version. The profile card gains **Switch** and opens its own manager; PIN entry stays in Settings.
- **M9** builds the Favorites leaf: All · Live TV · Movies · Series filters, on-now channel rows and remove-from-favorites. Channel favorites are stored as `Favorites` sync facts (`live:{profile}:{channel}`), so they travel in `.own` backups and Local sync.
- **M10** builds the History leaf: Live TV · Movies · Series filters, newest first, watched/resume lines, play/remove actions and confirmed clear-all. Removal is per entry; live history is local-only.
- **M11** replaces the backup context menu with the canonical leaf: last backup, included sections, encryption password, file export/import, one-shot remote sync and share (copies the path and reveals the file). Profile/fact clashes use the existing timestamp-then-device-id merge rule.
- **M12** replaces the external log file with an in-app viewer: typed `VERBOSE/INFO/WARNING/ERROR` lines, newest first, export, clear and expandable detail. Legacy untyped lines are still readable.
- **M13** turns About into a page (version, update state, license, links, language) and promotes Downloads to its own leaf instead of the `MoviesView` sheet.
- **M14** closes parity: every More leaf has Back/Escape, PT-PT/EN-US strings are aligned, persistence tests cover favorites and history, and the README documents the contract. Validation on a real Mobile device is the remaining manual gate. Mobile's dev-only “Rebuild Trending” row stays out of scope.

### Manual validation gate

With a real Mobile device on the same LAN: pair from **More → Local sync**, run **Sync now** PC → Mobile and Mobile → PC, confirm mDNS discovery, replay a nonce to confirm rejection, and round-trip a `.own` backup in Core and legacy formats. In F6a also check that a live favourite and a VOD favourite survive backup/restore, that Profile switching never asks for a PIN outside Settings, and that every More leaf returns with Back/Escape.

## Layout

```
src/OwnTV.Core                 domain + ports, no I/O
src/OwnTV.Application          application port contracts
src/OwnTV.Infrastructure.Storage   SQLite: migrations, repositories, queries
src/OwnTV.Infrastructure.Catalog   M3U parser + importer
src/OwnTV.Infrastructure.Stalker   Stalker EPG client + XMLTV parser
src/OwnTV.Infrastructure.Updates   GitHub Releases client + asset downloader
src/OwnTV.Backup.Own           .own backup format
src/OwnTV.Sync.Local           merge engine + sync abstractions
src/OwnTV.Player.Mpv           libmpv P/Invoke + IPlaybackService
src/OwnTV.Desktop.App          WPF shell
native/mpv                     pinned libmpv download (see README there)
tests/                         see tests/README.md
```

## Brand assets and fonts

The wordmark, icon and fonts under `src/OwnTV.Desktop.App/Resources` come from the [OwnTV reference project](https://github.com/ahXN00/OwnTV), which is licensed under GPL-3.0. See `THIRD_PARTY_NOTICES.md` for the full attribution.

## Reference repositories

The canonical OwnTV references for this client are always:

- [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile) — reference UI and feature parity for the phone client.
- [OwnTV_Core](https://github.com/ahXN00/OwnTV_Core) — headless engine and canonical data contracts (catalog, EPG, playback, sync, backup).

This Windows client reimplements those contracts in C#/WPF; the two repositories above are the reference for behaviour whenever local code and upstream differ.

## Build

```powershell
# one-time: fetch libmpv (see native/mpv/README.md)
dotnet build OwnTV.Windows.sln -c Debug
dotnet test --project tests\OwnTV.Core.Tests\OwnTV.Core.Tests.csproj
dotnet test --project tests\OwnTV.Infrastructure.Storage.Tests\OwnTV.Infrastructure.Storage.Tests.csproj
dotnet test --project tests\OwnTV.Sync.Local.Tests\OwnTV.Sync.Local.Tests.csproj
dotnet test --project tests\OwnTV.Backup.Own.Tests\OwnTV.Backup.Own.Tests.csproj
dotnet test --project tests\OwnTV.Infrastructure.Stalker.Tests\OwnTV.Infrastructure.Stalker.Tests.csproj
dotnet test --project tests\OwnTV.Player.Mpv.Tests\OwnTV.Player.Mpv.Tests.csproj
dotnet test --project tests\OwnTV.Infrastructure.Updates.Tests\OwnTV.Infrastructure.Updates.Tests.csproj
```

By default the app stores its catalog in `%LOCALAPPDATA%\OwnTV\owntv.db`; in a portable package it uses `.\data\owntv.db` instead.

## Run

```powershell
.\src\OwnTV.Desktop.App\bin\Debug\net10.0-windows\OwnTV.Desktop.App.exe
```

- The compact left rail switches between **Search**, **Home**, **Live TV**, **TV Guide**, **Movies**, **Series**, **Downloads**, **More** (⋯) and the active profile. Sports stays visible but disabled with an **Em breve** marker. The top-left clock shows the system time in `HH:mm`. Keyboard: `Ctrl+1` Home, `Ctrl+2` Live TV, `Ctrl+3` Guide, `Ctrl+4` Settings, `Ctrl+F` Search, `F5` reload.
- **Home** builds its full-width hero from real catalog/EPG data and tracks opened channels in a local **Keep watching** carousel. Recent cards use short relative times (`Há 10 min`, `Há 2 horas`, `Há 5 dias`). The hero dots, mouse wheel and `Home`/`End` keys navigate it.
- **TV Guide** shows the cached EPG; double-click a programme with a catch-up URL to play it.
- **Configurações → Fontes** lists every catalog source. **Re-sincronizar** re-imports one source in place from its saved M3U file/URL or Stalker portal; hidden categories are never deleted.
- **Configurações → Geral** selects **Português (PT-PT)** or **English (EN-US)** and the persisted **Escala da interface** (80–150%). Both apply immediately without reopening the app.
- The ⋯ rail button opens **More**, matching OwnTV Mobile: profile card, then **Settings** and **Downloads**, followed by **Your things** (Favorites, History), **Keep it safe** (Backup & restore, Local sync) and **App** (Error log, About). Settings keeps its PIN lock; More itself stays reachable. Favorites and History have dedicated leaves instead of N/A placeholders.
- **More → Local sync** hosts pairing, network discovery, paired devices, sync now and background auto-sync. The top-bar ⋯ menu still holds Stalker import, clear channels, `.own` backup import/export, pairing, paired devices, sync now, auto-sync, updates, about and exit. Stalker import accepts an optional provider name; when empty the portal URL is used and existing channels can be cleared first.
- The catalog is a **Provider → Category → Channel** tree. Providers are the labels chosen at import; categories come from the playlist groups (`group-title`, or the portal category list). Search filters channel names and keeps the surrounding tree.
- Double-click a channel leaf, a Home tile or a Keep watching card to resolve its stream and play it inside the main window.
- Minimizing sends the window to the taskbar; closing the window exits the app.

## Source filters (M6)

- Category visibility is global: **Configurações → Fontes** has one REGEX applied to every provider; only matching categories stay visible in the catalog and EPG. An optional **mostrar todas as categorias** override ignores the REGEX. The previous per-source REGEX was removed.
- Categories outside the REGEX are excluded from catalog queries and EPG key resolution, not deleted, so editing the filter restores them.
- The test button reports how many of the currently catalogued categories will be kept by the pattern without changing saved preferences.

## Local Sync (M2)

- **More → Local sync** (also in the legacy ⋯ menu) opens the pairing dialog: enter the peer IP/port/PIN, or use **Procurar na rede** (UDP/mDNS discovery). **Mostrar PIN deste PC** opens a five-minute window for the inverse direction.
- Paired devices are listed on the same leaf; each can be removed or synced on demand.
- **Auto-sync** toggles the background loop; due agreements are synced every 10 s with a configurable gap (default 60 s).
- In Core mode the companion endpoint listens on `http://<LAN-IP>:8089` and the signed auto listener on `8090`; legacy mode keeps `8710` (no admin URL ACL needed). Core manual sync opens the `/backup.own` container with the session key from `/sync/hello` and seals `/backup` uploads with the pairing secret. Signed auto routes require an agreement created through `/sync/auto-sync`; legacy routes require HMAC-SHA256, a fresh nonce and a known `paired_devices` row.
- Merge rules: newest `updatedAt` wins, tombstones win ties, remaining ties go to the higher `deviceId`, tombstones older than 30 days are pruned.
- Payloads use the `.own` container. The plain form (`OWNTVBK1` + length + JSON) is also the sync wire format; encrypted files use `OWNTVENC1` + AES-256-GCM with PBKDF2-HMAC-SHA256 (100k iterations) and legacy headless JSON is accepted on import.

## Backups (M3)

- **More → Backup & restore** (also under **Ficheiro**) writes the replicated facts plus stored assets to a `.own` file. Leave "Sem palavra-passe" checked for a plain container, or enter a password for AES-256-GCM encryption; section checkboxes select which facts are included.
- The same leaf imports plain, encrypted or legacy JSON backups, merges facts with the usual version rules and extracts assets to `%LOCALAPPDATA%\OwnTV\assets`. Encrypted files prompt for the password. **Sync now** runs the one-shot remote sync; **Share** copies the last backup path and reveals the file.
- Asset names are validated (`wallpaper/`, `subtitles/`, `avatars/`, `backup.json`); traversal, absolute paths and drive prefixes are rejected before any file is written.

## EPG and catch-up (M4)

- The guide caches XMLTV programmes in SQLite (`epg_programmes`, schema v4) and reads them without contacting the portal. Rows older than 30 days are pruned on every refresh.
- **Guia → Programação (EPG)…** has a Stalker settings panel: portal base URL (e.g. `http://provider/stalker_portal`), optional token and an optional channel map (`tvg-id=stalkerChannelId;...`). Unmapped channels use their `tvg-id` directly.
- **Atualizar do Stalker** calls `get_epg_info` for yesterday/today/tomorrow as needed, maps channel ids back to their `tvg-id`, discards out-of-window and unknown channels, de-duplicates programmes and stores catch-up URLs. Both JSON (modern portals) and XMLTV responses are accepted.
- All portal calls use `/server/load.php?type=...&action=...&JsHttpRequest=1-xml` with a MAC handshake; a `/c` suffix in the portal URL is treated as UI-only. Stalker timestamps (`yyyyMMddHHmmss +ZZZZ`), ISO 8601 and date-only values are accepted. Catch-up URLs may come from `<catchup>`, `<catchup-url>`, `<url>` or `<properties><url>`, or from the JSON `catchup`/`url` fields.
- The importer's native id is `{tvg-id}#{url-hash}`; only the `tvg-id` part is used as the EPG key, so HD/SD variants share the same guide.

## Stalker live channels (M4.1)

- **Ficheiro → Importar canais do Stalker…** opens a credentials dialog (portal URL, optional provider label, MAC, optional token/map and clear-channels option) before importing. **Importar canais** in the guide settings uses the inline fields and requires the same MAC. Both save the settings and then fetch `get_all_channels` from `/server/load.php`, creating a `stalker` source through the same `CatalogWriter` used by M3U.
- The portal URL can end in `/c` or `/stalker_portal`; the API base is the origin before that suffix. A `handshake` request exchanges the MAC for a token (cached for 30 minutes and refreshed on auth failures). The MAC is sent as `Cookie: mac=<MAC>; stb_lang=en; timezone=Europe/London` (plus `token` and `Authorization: Bearer` after handshake) on every portal request, because Stalker middleware identifies subscribers by MAC.
- Channel identity is `{epgKey}#{SHA256(portal + '\n' + channelId)[0..8]}`. The `epgKey` comes from the existing `tvg-id=stalkerChannelId` map, so live channels and M4 programmes share the same guide.
- `channels.stream_url` stores `stalker:{channelId}\nffmpeg {portalCmd}` — the stable reference plus the portal command needed by `create_link`. The command is hidden in the channel list; `IPlaybackUrlResolver` calls `create_link` on every double-click because the resulting `play_token` is single-use. The player must send the returned `UserAgent`/`Referer` to mpv (`user-agent`/`referrer` options) or the CDN replies with HTTP 401. The old **Template do stream** field is kept for compatibility but is no longer used.
- **Ficheiro → Limpar canais existentes…** (or the dialog checkbox) removes all local channels, categories and sources in one transaction after confirmation; settings and cached EPG rows are kept. Sync may restore channels from a peer, so disable auto-sync first when clearing permanently.
- Stalker channels are local catalog rows (not synced facts); re-importing replaces that source. No schema migration was needed.

## Player and UX polish (M5)

- Channel logos from `tvg-logo` (M3U) and the portal list (Stalker, including relative URLs) are shown in the catalog tree and player overlay. They are downloaded lazily for visible rows only and cached under `data/logos` (or `%LOCALAPPDATA%\OwnTV\logos`); failures and missing logos fall back to a deterministic monogram. Logos are **not** included in `.own` backups or sync payloads.
- Playback now happens inside the main window: selecting a channel (or a catch-up programme in the guide) covers the shell with a full-area video surface and a transparent overlay. There is no separate player window. The top header shows **Voltar**, the channel logo/number, engine badge and **AGORA / A SEGUIR** programme blocks with a progress bar. Center transport provides **Anterior / Pausa-Continuar / Seguinte**; the bottom bar has mute, CC, audio tracks, favourite and **Fontes**, plus aspect, stream info and a **LIVE** indicator. The overlay auto-hides after 4 seconds and returns on mouse movement, click or keyboard input; `Esc`/`←` leaves the player, `Space` toggles playback and `M` toggles mute. **Aspect** applies Fit, Fill/Crop, Stretch, Original (1:1), 16:9 or 4:3 framing through mpv. **Stream info** reports engine, decoded video size, decoder, audio output and live buffer. **Fontes** is a prepared placeholder for future alternative sources. Failed streams show a centered error panel with **Tentar novamente** and are also recorded in the app log.
- libmpv `end_file` errors use stable codes that the WPF player translates to the selected culture; `IPlaybackService` also exposes `SetPausedAsync`, `SeekAsync` (relative) and `SeekToAsync` (absolute, used when dragging the VOD timeline). Errors, unhandled exceptions and mpv playback diagnostics (prefixed `player/`: open, event loop, `end_file`, native command failures) are appended to the app data log (`%LOCALAPPDATA%\OwnTV\erros.log`, or `.\data\erros.log` in portable mode) and rotated at 512 KB.
- Stalker/playlist/backup imports, channel clearing and EPG refresh show progress overlays and actionable validation messages (missing portal URL/MAC, empty guide, last guide update time).

## Updates (M5)

- Automatic updates are **disabled** in the shipped build: the repository `ruievmonteiro/OwnTV.Windows` is private, so the anonymous `/releases/latest` endpoint returns 404. No HTTP check runs at startup.
- **Ajuda → Abrir página de versões…** opens `https://github.com/ruievmonteiro/OwnTV.Windows/releases` in the logged-in browser. The private `v0.2.0` release contains `OwnTV-0.2.0-portable.zip`.
- The GitHub Releases client, version comparison, secure downloader and tests remain in the codebase. To enable automatic checks, make the repository public and set `UpdateDistribution.UpdatesEnabled` to `true`; the dialog, startup check and `update.*` settings then work unchanged.
- The portable ZIP is the supported package; it is opened with the shell, so Windows extracts it and the user runs the extracted exe — there is no silent self-update.

## Portable build (M5)

```powershell
.\scripts\publish-portable.ps1
# PORTABLE_ZIP=...\artifacts\OwnTV-0.2.0-portable.zip
```

- The script publishes `OwnTV.Desktop.App` self-contained for `win-x64`, verifies the pinned `mpv-2.dll` SHA256, adds `portable.txt` and `THIRD_PARTY_NOTICES.md` (GPL), and zips the result (~117 MB). Output is ignored by Git.
- Extract the ZIP anywhere and run `OwnTV.Desktop.App.exe`: no installer, admin rights or .NET runtime needed. Because `portable.txt` is present, the database, assets, error log and downloaded updates live in `.\data\` next to the executable — the whole folder can be copied to another PC.
- Removing `portable.txt` switches back to `%LOCALAPPDATA%\OwnTV`. Data does **not** migrate automatically between the two modes; use **Exportar/Importar backup .own** to move a catalog.
- The generated ZIP is attached to the private `v0.2.0` release; until automatic updates are enabled, download it from the releases page after signing in with an account that has access.

Headless switches (useful for seeds and perf checks):

```powershell
OwnTV.Desktop.App.exe --seed-synthetic 50000
OwnTV.Desktop.App.exe --stats
OwnTV.Desktop.App.exe --query-bench
OwnTV.Desktop.App.exe --protocol-probe [deviceId|all] [outputDir]
```

- `--protocol-probe` rehearses the Core contract against an already paired device using only `GET /sync/hello` and `GET /backup.own`; it never pairs, creates agreements, imports backups or writes to the peer. It writes a sanitised golden fixture (`probe.json`) with redacted credentials, a hashed session key, the container header and a 256-byte encrypted prefix. Default output is `%LOCALAPPDATA%\OwnTV\fixtures\core-1.0.72` (or `.\data\fixtures\core-1.0.72` in portable mode); a summary is saved as `probe-summary.txt` because the app is a WinExe.

## Catalog notes

- Keyset pagination over `(sort_key, source_id, native_id)`; the UI loads the filtered set once and relies on WPF tree virtualization at every level.
- Search folds case and diacritics in C# (`name_search`), so `cafe` finds `Café` without SQLite ICU.
- Channel identity is `tvg-id` plus a stream-URL hash, keeping HD/SD variants distinct while preserving the EPG id.

## libmpv licensing

The bundled build contains GPL components; treat the project as GPLv3 until the license audit is done. Details in [native/mpv/THIRD_PARTY_NOTICES.md](native/mpv/THIRD_PARTY_NOTICES.md).
