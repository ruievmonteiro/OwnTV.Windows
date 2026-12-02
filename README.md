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
| F0 · Protocol | Canonical OwnTV_Core 1.0.72 → Windows contract: ports `8089`/`8090`, `_owntv._tcp.`/`_owntv-auto._tcp.` NSD, `method|path|time|nonce\|sha256(body)` signing with lowercase headers, `OWNTVBK1`/`container-aes-gcm`/PBKDF2 210k, schema `21`, and golden fixtures from a real paired Mobile | done — spec in [Core protocol contract (F0)](#core-protocol-contract-f0); 1.0.73 out of scope |
| F1 · Sync/backup/data | Core-compatible import/export, VER+ dry-run/diff before merge, per-section auto-sync agreements (favorites, history, resume, playlists, settings), tombstones, merge/replace/keep both, profiles in use | done — see [Core data and backup preview (F1)](#core-data-and-backup-preview-f1) |
| F2 · Sources/EPG/catch-up | Real Xtream, extra EPG feeds with priority/fill/logos/refresh, per-playlist quirks (Referer, HLS, TZ, give-up), proxy/DNS, `guide_catchup` and the player catch-up button | done — see [Sources, EPG and catch-up (F2)](#sources-epg-and-catch-up-f2) |
| F3 · Engine/playback | mpv-only engine contract, internal fallback ladder, playback speed, skip intro via TheIntroDB, DRM classification with explicit refusal, timeshift/rewind and live buffer | done — see [Playback engine (F3)](#playback-engine-f3); manual validation items still pending listed there; no WinRT, Media Foundation or second engine |
| F4 · Player/UX | Dynamic stream info from real mpv properties, local subtitle styling/timing, PiP/mini/floating, equivalent gestures | F4a done — see [Player info and subtitles (F4a)](#player-info-and-subtitles-f4a); F4b (window/gestures) planned; OpenSubtitles deferred |
| F5 · Library/Home | VOD rows on Home from history, hero trailer, specials, multi-connection download limits, recording engine with stream capture and reminder alerts | done — see [Library, downloads and recording (F5)](#library-downloads-and-recording-f5); manual validation items still pending |
| F6 · Profiles/i18n | Real filter for the kids profile (not just a label), consistent PIN/category lock, remove remaining “N/A” leaves, expand PT-PT/EN-US to 26 languages from Core strings | done — see [Profiles, locks and languages (F6)](#profiles-locks-and-languages-f6); manual validation listed there |
| F7 · Sports | Sports Hub (scores/calendar/leagues), game pages, alerts and multiview | done — see [Sports (F7)](#sports-f7) |
| F8 · Validação/rollout | Windows × Mobile 1.0.72 interoperability matrix (1.0.73 when released), per-feature flags, deterministic E2E, supported-version docs | done — see [Validação e rollout (F8)](#validação-e-rollout-f8) |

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

With a real Mobile device on the same LAN: pair from **More → Local sync**, run **Sync now** PC → Mobile and Mobile → PC, confirm mDNS discovery, replay a nonce to confirm rejection, and round-trip a `.own` backup in Core and legacy formats. In F6a also check that a live favourite and a VOD favourite survive backup/restore, that Profile switching never asks for a PIN outside Settings, and that every More leaf returns with Back/Escape. The F3, F4a, F5 and F6 manual items are listed in [Pending validation (F3)](#pending-validation-f3), [Pending validation (F4a)](#pending-validation-f4a), [Pending validation (F5)](#pending-validation-f5) and [Pending validation (F6)](#pending-validation-f6).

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

## About this project

**OwnTV.Windows** is a Windows client reimplementing the OwnTV mobile experience. The objective is to port the Android application from [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile).

**Important notes:**
- This project is **not officially connected** to the original OwnTV application or its developers.
- Users are encouraged to also support the original Android application at [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile).
- Donations received via ko-fi will be converted into AI subscription credits to accelerate development of new features and improvements.

## Support the project

Your support helps accelerate development! Consider contributing via [ko-fi.com/ruievmon](https://ko-fi.com/ruievmon). Donations will be used to purchase AI subscription time for faster feature implementation.

## Reference repositories

The canonical OwnTV references for this client are always:

- [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile) — reference UI and feature parity for the phone client.
- [OwnTV_Core](https://github.com/ahXN00/OwnTV_Core) — headless engine and canonical data contracts (catalog, EPG, playback, sync, backup); the Windows sync contract is pinned to tag `core-1.0.72`.

This Windows client reimplements those contracts in C#/WPF; the two repositories above are the reference for behaviour whenever local code and upstream differ.

## Reference repositories

The canonical OwnTV references for this client are always:

- [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile) — reference UI and feature parity for the phone client.
- [OwnTV_Core](https://github.com/ahXN00/OwnTV_Core) — headless engine and canonical data contracts (catalog, EPG, playback, sync, backup); the Windows sync contract is pinned to tag `core-1.0.72`.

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

- The compact left rail switches between **Search**, **Home**, **Live TV**, **TV Guide**, **Sports**, **Movies**, **Series**, **Downloads**, **More** (⋯) and the active profile. The top-left clock shows the system time in `HH:mm`. Keyboard: `Ctrl+1` Home, `Ctrl+2` Live TV, `Ctrl+3` Guide, `Ctrl+4` Settings, `Ctrl+F` Search, `F5` reload.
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
- **Auto-sync** toggles the background loop; due agreements are checked every 10 s. Core's default gap is six hours, with failures backing off from 15 minutes (doubling, capped by the gap and one day).
- The companion endpoint listens on `http://<LAN-IP>:8089` and the signed auto listener on `8090`. Manual sync opens the `/backup.own` container with the session key from `/sync/hello` and seals `/backup` uploads with the pairing secret. Signed auto routes require an agreement created through `/sync/auto-sync`; see [Core protocol contract (F0)](#core-protocol-contract-f0) for routes, headers, signing and refusals.
- Merge rules: newest `updatedAt` wins, tombstones win ties, remaining ties go to the higher `deviceId`, tombstones older than 30 days are pruned.
- Payloads are `.own` containers: a plain ZIP (`PK\x03\x04`) with `backup.json` at the root, or `OWNTVBK1` + big-endian header length + plaintext KDF header + `iv ‖ AES-256-GCM(ZIP)` with PBKDF2-HMAC-SHA256 (210k iterations). See [Core protocol contract (F0)](#core-protocol-contract-f0).

## Core protocol contract (F0)

Canonical source: OwnTV_Core tag `core-1.0.72` (`core/src/main/java/tv/own/owntv/core/{companion,sync/local,backup}`), the version pinned by OwnTV_Mobile 1.1.2. Every rule below is corroborated by the sanitised golden capture in `tests/OwnTV.Sync.Local.Tests/Fixtures/f53d48f0-074e-417d-9c4b-14f19854e4ab/probe.json`, taken with `--protocol-probe` from an already paired Pixel 7a. The older `/owntv/v1/*` contract, port `8710`, `OWNTVENC1`/100k containers and the temporary dual adapter are not part of this client.

### Transport and discovery

- Manual companion listener: `http://<lan-ip>:8089` (`CompanionLink.DEFAULT_PORT`). Automatic sync has its own listener on `8090` (`AUTO_SYNC_PORT`), open only with at least one agreement, only for LAN peers, and only while OwnTV is in front with "keep listening" on or the Local sync page has Sync mode on.
- mDNS/NSD announces `_owntv._tcp.` (manual) and `_owntv-auto._tcp.` (auto). The instance name is capped at 40 characters and the TXT record carries only `id`, the lasting device identity — never a PIN, pairing secret or session key. Discovery is a convenience: entering the address manually always works, including on networks that block mDNS.
- Core lowercases incoming header names. The credential travels in `x-companion-pin`, never in the query string or a QR code. Bodies are bounded to 16 MiB for `/backup`, `/background`, `/m3u` and `/sync/auto/import`, and to 64 KiB for form posts; oversized bodies get `413`, an empty backup `400`, a wrong credential `401`, an unknown route `404`.

### Manual sync routes (8089)

| Method | Path | Credential | Contract |
| --- | --- | --- | --- |
| `GET` | `/sync/hello` | PIN or paired secret | JSON `name`, `app`, `payload: 21`, `device`, `session`. The session is a fresh 64-hex passphrase published only once the prepared container exists, and it opens exactly what `/backup.own` serves. |
| `POST` | `/sync/pair` | PIN only | Form `name=<name>&id=<deviceId>`; answers `{"secret":"<64-hex>"}`. A secret cannot mint another secret; pairing the same id again updates that row instead of adding a twin. |
| `POST` | `/sync/auto-sync` | Paired secret | JSON `sections`, `timing`, `profile`. The person on the hosting device answers; on yes the reply is `accepted`, this side's `sections`, `autoPort: 8090` and `profile`. A bare PIN has no identity and gets `401`. |
| `GET` | `/backup.own` (`/backup.json` alias) | PIN or paired secret | The raw `.own` container with `Content-Disposition: attachment; filename="owntv-backup.own"`, `Cache-Control: no-store` and `Connection: close`. |
| `POST` | `/backup` | PIN or paired secret | `data:application/octet-stream;base64,<container>` as `text/plain`; the receiver tries every known secret before falling back to no password, so playlist logins are not silently dropped. |

- Any issued secret is accepted in place of the PIN on every route except `/sync/pair`. PIN comparison is length-checked and constant-time; the tenth consecutive failure closes the listener (fixed 500 ms delay per failure, reset by any correct PIN).
- Schema is reported by `payload` in `/sync/hello`; Core 1.0.72 does not gate any route on `x-owntv-schema`. The Mobile client sends it as a hint (`21`), and the capture records it, but the contract is the `payload` field.

### Automatic sync routes (8090)

- `GET /sync/auto/hello` → `device`, `name`, `port: 8090`, `sections`. `GET /sync/auto/export` → container sealed with the pairing secret. `POST /sync/auto/import` → `items`. `POST /sync/auto/notice` → `ok`, sent with body `{"type":"turned-off"}`. The automatic-sync listener never serves pairing, PIN or backup-upload routes.
- Every request is signed: `signature = hex(HMAC-SHA256(secret, METHOD|path|time|nonce|hex(SHA256(body))))`, with the method uppercased, the path taken without its query string, and lowercase hex throughout. Nonces are 32 hex characters. The headers are `x-owntv-device` (caller id), `x-owntv-time` (Unix ms), `x-owntv-nonce` and `x-owntv-signature`; the secret itself is never sent.
- The host refuses a time more than five minutes from its clock, a nonce already seen in that window, an unknown device id and a mismatched signature. JSON refusals are `401 unpaired`, `400 bad-request` (stale or replay), `403 no-agreement`, `403 not-lan` and `409 busy`. Agreements are read per request, so switching one off takes effect on the very next call.
- Each side enforces its own section set: outgoing and incoming are independent, import is always a MERGE and applies `my sections ∩ sections in file`. The other device's hardware settings, PINs and download switch never travel. Default sections are `FAVORITES`, `HISTORY`, `RESUME`, `CUSTOMIZE`, `MANUAL_REORDER`; timing is `IMMEDIATELY`, `HOURS_6` (default), `HOURS_24` or `DAYS_7`, with failures backing off from 15 minutes and doubling, capped by the configured gap and one day.

### Backup container and data shape

- Without a passphrase the container is a plain ZIP (`PK\x03\x04`) with `backup.json` at the root plus `wallpaper/`, `subtitles/` and `avatars/` assets. With a passphrase it is `OWNTVBK1` + a 4-byte big-endian header length + a plaintext UTF-8 header + `iv(12) ‖ AES-256-GCM(ZIP, 128-bit tag)`.
- Header JSON: `{"scheme":"container-aes-gcm","kdf":"PBKDF2WithHmacSHA256","iterations":210000,"salt":"<16-byte base64>"}`, capped at 8 KiB. The same passphrase seals individual secret fields as `{"iv","ct"}` under `field-aes-gcm`; a wrong passphrase fails the GCM tag check before any database write. Format detection sniffs the leading bytes, never the file extension.
- Wire section names are `SOURCES`, `CUSTOMIZE`, `FAVORITES`, `HISTORY`, `RESUME`, `MANUAL_REORDER`, `SETTINGS`. The inner `backup.json` is schema v28; `payload: 21` is the separate sync-compatibility number reported by `/sync/hello`.
- Session keys and pairing secrets are 64 lowercase hex characters. Bodies are capped at 16 MiB (64 KiB for form posts), matching Core.

### Core data and backup preview (F1)

- The inner `backup.json` is read as schema v28. Whole Core blocks (`profiles`, `sources`, `links`, `epgSources`, `settings`, `customizations`, `homeConfigs`, `tombstones`, …) are kept as opaque facts under stable `core:block:` / `core:user:` / `core:tomb:` keys, so fields this client does not interpret yet survive a Windows round trip. `userData` kinds map to `FAVORITES` (`fav`), `HISTORY` (`his`), `RESUME` (`prog`) and `MANUAL_REORDER` (`order`/`sort`/`member`).
- `--protocol-probe` uses the `/sync/hello` session in memory to read the container and writes only structural counts (sections, facts, tombstones, kinds, blocks and asset names/lengths) into the sanitised fixture. No key, PIN, secret or record body is written to disk.
- Before a file import the shell shows keep-local / add-remote / remove / conflict counts and lets the person choose **merge** (deterministic, like Core), **replace** (incoming wins an exact tie) or **keep both** (tied incoming fact stored under a stable alias). Sync now and remote sync show the same dry-run counts and require confirmation before applying.
- Import and sync apply the merged fact set, never a blind overwrite; pinned section defaults are `FAVORITES`, `HISTORY`, `RESUME`, `CUSTOMIZE` and `MANUAL_REORDER`. The active profile travels with the agreement, and tombstones use the same stable identities as live records.

## Backups (M3)

- **More → Backup & restore** (also under **Ficheiro**) writes the replicated facts plus stored assets to a `.own` file. Leave "Sem palavra-passe" checked for a plain container, or enter a password for AES-256-GCM encryption; section checkboxes select which facts are included.
- The same leaf previews the diff, imports plain, encrypted or legacy JSON backups, merges facts with the usual version rules and extracts assets to `%LOCALAPPDATA%\OwnTV\assets`. Encrypted files prompt for the password. **Sync now** previews and then runs the one-shot remote sync; **Share** copies the last backup path and reveals the file.
- Asset names are validated (`wallpaper/`, `subtitles/`, `avatars/`, `backup.json`); traversal, absolute paths and drive prefixes are rejected before any file is written.

## EPG and catch-up (M4)

- The guide caches XMLTV programmes in SQLite (`epg_programmes`, schema v4) and reads them without contacting the portal. Rows older than 30 days are pruned on every refresh.
- **Guia → Programação (EPG)…** has a Stalker settings panel: portal base URL (e.g. `http://provider/stalker_portal`), optional token and an optional channel map (`tvg-id=stalkerChannelId;...`). Unmapped channels use their `tvg-id` directly.
- **Atualizar do Stalker** calls `get_epg_info` for yesterday/today/tomorrow as needed, maps channel ids back to their `tvg-id`, discards out-of-window and unknown channels, de-duplicates programmes and stores catch-up URLs. Both JSON (modern portals) and XMLTV responses are accepted.
- All portal calls use `/server/load.php?type=...&action=...&JsHttpRequest=1-xml` with a MAC handshake; a `/c` suffix in the portal URL is treated as UI-only. Stalker timestamps (`yyyyMMddHHmmss +ZZZZ`), ISO 8601 and date-only values are accepted. Catch-up URLs may come from `<catchup>`, `<catchup-url>`, `<url>` or `<properties><url>`, or from the JSON `catchup`/`url` fields.
- The importer's native id is `{tvg-id}#{url-hash}`; only the `tvg-id` part is used as the EPG key, so HD/SD variants share the same guide.

## Sources, EPG and catch-up (F2)

- **Mais → Fontes e guia → Listas de reprodução → Xtream** reads `player_api.php` categories, live streams, VOD, series and `xmltv.php` with a read-only client. Credentials stay in the catalog source and are never logged. A `get.php` link with `output=m3u8`/`hls` sets **Prefer HLS**; path segments encode only unsafe characters (`/ ? # %`, spaces, non-ASCII), and the panel's `server_info.timezone` wins over the rounded clock offset for timeshift URLs. Busy-code replies (`458`/`509`) are surfaced as errors, not retried forever.
- **Mais → Fontes e guia → Fontes de EPG** keeps extra XMLTV feeds under negative ids (`-1`, `-2`, …) in list order. The highest-ranked feed with rows for a channel is drawn in full; lower feeds only fill gaps, and sources outside the list rank last. A failed sync updates `err` but not `at`. Finished gaps a feed leaves are filled from the provider's own schedule into the dedicated store `-(1_000_000_000 + sourceId)`, at most once every 6 h (30 min after failure), never overlapping feed rows and never beyond the guide retention.
- **Mais → Reprodução → Catch-up por lista** edits archive days, HLS preference, server time zone, `Referer` and give-up per source. `guide_catchup` enables the guide and player catch-up button, whose jumps follow Core's ladder (15 min … 7 days) and return to live when the next programme is on air.
- **Mais → Rede → Proxy HTTP / DNS personalizado** applies one global proxy to app requests and mpv (URL-encoded credentials, no logs, loopback bypass) and custom UDP or DNS-over-HTTPS resolvers (Google/Cloudflare/Quad9 presets) with system fallback, bounded timeouts and a last-good cache.
- F2 settings travel in `.own` backups and sync as Windows facts (`f2:xtream-sources`, `f2:epg-feeds`, `f2:proxy`, `f2:dns`) inside the Core v28 document. Core blocks remain opaque and `payload=21` is unchanged; Xtream provisioning itself is not part of the 1.0.72 sync contract.

## Playback engine (F3)

- There is one engine: `IPlaybackService` is implemented only by `MpvPlayer`, backed by the pinned `libmpv`. `PlaybackCapabilities` advertises mpv, speed, skip segments and timeshift, and explicitly reports no DRM support. WinRT, Media Foundation and a second engine are not used. If `mpv_create` fails, playback is refused with `mpv.unavailable` instead of silently switching engines.
- The fallback ladder is internal to mpv: `Default → TolerantDemux → SoftwareDecoder → ReducedBuffers`. It only reacts to local open/decoder failures in `end_file`; network, read and no-data errors are never retried through a different demuxer. Stalker `UserAgent`/`Referer` and the global proxy stay on every rung, and the active rung appears in stream info and the player log.
- Playback speed spans 0.25–4×. The transport button advances through Core's steps (Shift-click goes back), the value is observed back from mpv, and `playback_speed` is persisted as a local preference when **Persist choices** is on. `PlaybackState` carries the active speed and engine for diagnostics.
- Skip segments come from a read-only TheIntroDB v4 `/media` lookup made directly from this device: TMDB id, season, episode, file length and, only when entered, the user's key as a `Bearer` header. Answers are cached locally, failures are silent, and no credential is committed or logged. Segments are normalised to the file length, short or overlapping entries are dropped or merged, and early credits that overlap the intro become one skip. Intro/recap are skipped automatically; the player button offers any active segment.
- DRM is classified from Kodi `#KODIPROP inputstream.adaptive.license_type` declarations (Widevine, ClearKey, PlayReady, FairPlay, Unknown). Only the scheme is stored, in migration 13's `channels.drm_scheme`; licence URLs, key ids and key material are never retained. Any declared scheme is refused before `loadfile` with `drm.unsupported`, and a stream already playing is stopped so unprotected video is never substituted.
- Timeshift/rewind reuse F2's `CatchupResolver` and `CatchupJumps` (15 min … 7 days). The new transport buttons step back and forward through the same ladder while **Go live** returns to the original stream. Live buffering still follows `latency_profile` / `live_latency` and is reported in stream info and the log.
- F3 settings (`playback_speed`, `skip_intro`, `introdb_key`) are local preferences under **Mais → Reprodução → Velocidade e saltos**. They do not change `backup.json` v28, the F2 Windows facts or `payload=21`; Core blocks stay opaque.

### Pending validation (F3)

These are manual gates; automated coverage exists for parsing, normalisation, clamping, ladder decisions and refusal codes, but the following still need a real device/provider:

- **TheIntroDB**: the v4 endpoint is confirmed, but no key is stored in the repository. Enter a personal key in Settings and confirm a real `/v4/media` lookup for a film and for an episode (TMDB id, season/episode and duration), the 5 000/100 000 daily limits and silent 429 backoff. Without a key the anonymous 5 000/day allowance applies.
- **DRM**: import a real M3U with `#KODIPROP inputstream.adaptive.license_type` for Widevine, ClearKey, PlayReady and FairPlay, then confirm each stream is refused with `drm.unsupported`, no `loadfile` is issued and no previously playing unprotected stream stays on screen. Confirm licence URLs/key ids are never written to the catalog or log.
- **Ladder**: exercise a provider stream that fails locally at open/decode and check `Default → TolerantDemux → SoftwareDecoder → ReducedBuffers` in the player log; confirm a 401/timeout/network failure never climbs the ladder. Repeat with a Stalker CDN to verify `UserAgent`, `Referer` and the global proxy survive every rung.
- **Timeshift/rewind/live buffer**: with an Xtream or Stalker source with real catch-up, step back through the 15 min … 7 day jumps, move forward again, and confirm **Go live** restores the original stream. Check the reported live buffer against `latency_profile` / `live_latency` on both a stable and a lossy connection.
- **Native engine and transport**: with `mpv-2.dll` absent, confirm the explicit `mpv.unavailable` message instead of a silent fallback. With a real VOD file, confirm speed changes are observed back from mpv, intro/recap auto-skip does not fight manual seeks, and the skip button offers only segments inside the playhead.

## Player info and subtitles (F4a)

- `PlaybackState.Info` carries a typed `StreamInfo` with the canonical labels (engine, format, source, video, HDR, interlacing, bitrate, decoder, audio, audio output, buffer and configured live buffer). Values come only from mpv properties (`file-format`, `video-*`, `audio-*`, `hwdec-current`, `demuxer-cache-state`); missing properties stay as **Waiting for video…** instead of a guessed value. Source URLs are reduced to scheme/host/path so tokens and credentials are never shown or logged.
- The Info panel refreshes on file load/restart, at the 30-second heartbeat and with state publishes. It reports the actual decoder (software/hardware/named) and the mpv cache state beside the configured `latency_profile` / `live_latency` buffer from F3.
- Subtitle appearance follows Core 1.0.72's `SubtitleStyle`: scale 100%, blank colour, default anchor and -1% background all mean "leave the renderer alone"; chosen values map to mpv `sub-scale`, `sub-font`, `sub-color`, `sub-pos`, `sub-align-x` and `sub-back-color`. Settings remain local under **Mais → Definições → Som e legendas → Aparência das legendas**.
- The subtitle options button opens a panel with the stream's subtitle tracks (including **Off**) and ±0.5 s / reset timing controls. `sub-delay` is applied through mpv and remembered per profile and content key; audio/subtitle track choices reuse the existing per-item `player_choice_` preference.
- OpenSubtitles is deliberately deferred: Core's Worker holds the consumer key, and no key or relay is bundled here. No account, search, download or quota code was added in F4a.
- F4b remains planned: mini/floating/PiP window, audio-only view and the remaining D-pad/mouse gestures.
- All new strings are PT-PT/EN-US. F4a does not change `backup.json` v28, F2 Windows facts, `payload=21`, DRM refusal or the F3 fallback ladder.

### Pending validation (F4a)

- Confirm every Info row against a real stream: HLS and local files, HDR10/HLG/SDR, interlaced content, hardware and software decoder rungs, passthrough vs PCM, and a live cache value under network load.
- Confirm subtitle timing survives replay and profile switching, that ±0.5 s steps are observed back from mpv, and that the default appearance leaves existing subtitle styling untouched.

## Library, downloads and recording (F5)

- Home's **Continuar a ver · Filmes e séries** and **Favoritos de filmes e séries** rows come from the active profile's real VOD progress, history and favourites. Episode cards keep the series key for playback and show their resume point; the rows follow the `home_movies_row` / `home_series_row` switches. A cached TMDB trailer key adds one VOD hero with a working **Trailer** button; without a key the button stays disabled.
- Series episodes follow Core 1.0.72's `EpisodeOrder`: regular seasons in order first, then season 0 as **Especial** at the end. This applies to cached and freshly fetched Stalker episodes and to the detail page label; **Play** on an untouched show opens the first regular episode, not a later special.
- Downloads stay one transfer at a time. A provider that advertises `Accept-Ranges: bytes` may open several byte-range connections for that one item; the ramp adds a connection only while each one still improves the measured rate, up to 8 per transfer and a default cap of 4 per provider. Settings expose both ceilings (`download_connections`, `download_provider_cap`). A server that ignores `Range` falls back to a single connection. HTTP 429/458 pauses with a visible retry countdown and retries up to three times; speed, ETA and connection count are persisted and shown in **Downloads**.
- A schedule from **Mais → Reprodução → Agendar gravação** is either a reminder (`Capture=false`) at 0, 1 or 5 minutes before the programme, or a local capture (`Capture=true`) written directly to `recordings/*.ts`. Captures refuse DRM-declared channels and Stalker single-use play links, keep a 500 MB free-space reserve, discard captures below 32 KB, stop at the programme end and never store a token, key or credential. The scheduler polls every 15 s; reminders fire once through `reminder_fired`. Migration 14 adds the ramp columns, schedule columns, `local_recordings` and `reminder_fired`.
- F5 reimplements Core 1.0.72's `HomeFeed`, `ConnectionRamp`, `TransferRate`, `RecordingRules`, `ReminderSchedule` and `EpisodeOrder` algorithms in C#. No DRM path, second playback engine, notification server, account or WorkerOwnTV service was added. `backup.json` v28, F2 Windows facts and `payload=21` are unchanged; all new strings are PT-PT/EN-US.

### Pending validation (F5)

These are manual gates; automated coverage exists for the pure rules, the new stores and the download engine, but the following still need a real device/provider:

- Open Home with real VOD history/favourites and a cached TMDB key: confirm the two rows show the right titles, episode labels and resume points, that double-click resumes the same item, and that the VOD hero's **Trailer** plays in mpv while a hero without a key keeps the button disabled.
- Open a series with season 0 entries (including one fetched late from Stalker): confirm Specials appear after the last regular season and that **Play** starts at the first regular episode.
- Queue two downloads on a provider that allows ranges and one that does not: confirm only one file transfers at a time, the ramp never exceeds the configured/provider ceilings, a stream that ignores `Range` restarts cleanly, and pause/resume keeps a usable file. Throttle the provider until it answers 429/458 and confirm the countdown and bounded retries.
- Schedule a reminder and a real capture from the guide: confirm the prompt appears once at the chosen lead, the `.ts` file appears under `recordings/` and stops with the programme, and that a DRM channel or a Stalker-sourced channel is explicitly refused without writing a partial file. Check the capture and refusal rows in **Mais → Reprodução → Gravações**.

## Profiles, locks and languages (F6)

- Kids profiles now filter content instead of only changing a label. `AdultCategoryClassifier` inspects provider **category names** with conservative markers (`18+`, `adult`, `xxx`, `porn`, `erotic`, localized terms, `rated r`, NFKD accent folding) and keeps the `Adult Swim` exception. The `KidsChannelQuery` decorator removes those categories from live TV and the guide; VOD queries remove them from Movies, Series, related titles and the Home rows; playback and downloads re-check the category so a saved key or deep link cannot bypass the list. Nothing is deleted: switching back to an adult profile restores every category on the next query.
- All three PIN doors (Settings, Profile, Category) share one `PinGate`: independent failure counts, five wrong entries then a 30-second refusal, correct entry clears the count, and hashes are salted PBKDF2 with legacy plain hashes still accepted. VOD category PINs are now hashed on disk; unlocked categories are session-only and close on profile change, app exit or a kids-profile toggle. Settings unlock uses either the settings PIN or the active profile PIN when `profile_lock` is on. Switching profiles outside Settings still never asks for a PIN — protected profiles are switched from **Definições → Perfil**.
- **Controlo parental** is a real Settings leaf with kids-profile counts and locked-category counts, linking to the profile manager and the profile lock. The remaining “N/A” leaves are gone: guide reminders and recordings now point to the working schedule page, catch-up points to the per-playlist overrides page, and the unused `epg_offset`, `guide_days` and live-preview placeholders were removed.
- The interface now exposes the 28 complete cultures packaged by Core 1.0.72: PT-PT remains the neutral fallback, EN-US the complete English fallback, and 26 satellite `.resx` files carry Core's translated strings mapped onto the app's existing keys. App-only keys fall back to the EN-US value through `ResourceManager`. Unknown or regional aliases normalise to the nearest shipped culture (`pt` → `pt-PT`, `en-GB` → `en-US`, `zh-Hans` → `zh-CN`, `es-419` → `es-US`); both Settings and About use the same picker.
- F6 reimplements Core 1.0.72's `AdultCategoryClassifier` and PIN-door behaviour in C#. No WinRT, Media Foundation, second engine, provider credential, WorkerOwnTV service or OpenSubtitles key was added. `backup.json` v28, F2 Windows facts, `payload=21`, opaque Core blocks and the F3 DRM refusal are unchanged.

### Pending validation (F6)

These are manual gates on real catalog data; automated coverage exists for classification, the PIN gate, VOD/live filtering, persistence and the generated resources:

- With a kids profile, open Live TV, the guide, Movies, Series and Home on a provider that has categories named `Adult`, `+18`, `Erótico`, `成人` and `Adult Swim`: confirm only the safe categories appear in every row, including a saved favourite, a saved key and a deep-linked playback attempt; switch to an adult profile and confirm all categories return.
- Set a category PIN, unlock one category, then change profile, close and reopen the app: confirm the category is locked again each time and that five wrong entries cause the 30-second refusal only on that door. Repeat with the Settings and Profile doors.
- Cycle all 28 languages in Settings and About: confirm the picker shows endonyms, translations switch immediately, app-only strings still appear in English where Core has no match, and an unknown saved culture falls back to PT-PT.

## Sports (F7)

- **Sports** is a live hub and game-page leaf driven by ESPN's public, read-only endpoints (`https://site.api.espn.com` and `https://site.web.api.espn.com`). There is no key, account, WorkerOwnTV relay or custom server; the app's proxy/DNS-aware `HttpClient` is rebound after network changes. Requests are capped at four in flight and pause for 15 minutes after HTTP 403/429.
- The catalog has the canonical 119 leagues across 15 sports. The hub follows the user's leagues and teams, keeps live matches plus upcoming matches inside 36 hours and finished matches for 12 hours, and puts a followed team's live match or a kick-off within one hour on Home (live first, followed teams before leagues, at most 12 cards). The calendar refetches past months only for a pending pre-match recheck, treats cricket day by day, and overlays board scores on saved months.
- **Alerts** use the four Core kinds (goals, kick-off/full time, half time, red cards); score alerts exclude basketball and AFL. Snapshots are stored in `sports/alerts.json`. Settings and caches are plain JSON under `%LOCALAPPDATA%\OwnTV\sports` (or `.\data\sports` in portable builds): one config per profile, `board.json` v3 and `calendar/{league}_{yyyy-MM}.json` v1. Failing/paused flags stay in memory and are never written. No database migration was added.
- Backup import/export carries Sports settings as additive per-profile `sportscfg:<profileId>` facts inside the existing v28 Settings section. Core blocks, `payload=21`, F2 Windows facts and shipped migrations 1–14 are untouched.
- **Watch live** ranks channels from the local catalog/guide by confirmed tier, language, country and quality. DRM channels are refused explicitly (in ranking and again before playback). Multiview opens up to four independent mpv instances through `MpvHost.HostHandle`, `IPlaybackService.OpenAsync(PlaybackRequest)` and `IPlaybackUrlResolver.ResolveAsync(Channel)`; there is no second engine, WinRT or Media Foundation, and `PlaybackCapabilities.SupportsDrm` remains `false`.
- F7 reimplements OwnTV_Core `core-1.0.72` Sports rules in C#. Fixtures from that tag cover scoreboard, cricket header, summaries and the compact cache round-trip; 94 Sports strings exist in all 28 packaged languages.

### Pending validation (F7)

- On a live ESPN scoreboard with a followed team, confirm the Home card appears only inside the one-hour/live window, alerts fire once per score change, and the calendar keeps past months without refetching them.
- With four non-DRM live channels, start multiview and confirm four separate mpv windows, independent audio/seek state and explicit refusal when a DRM-flagged channel is selected.

## Validação e rollout (F8)

F8 closes the 1.0.72 line without changing the contracts: `payload=21`, `backup.json` v28, migrações 1–14, opaque Core facts/blocks and additive facts remain untouched. Rollout flags hide entry points only; no data is deleted or migrated, and re-enabling a flag restores the surface.

### Matriz de interoperabilidade

| Windows client | Core / Mobile peer | Estado |
| --- | --- | --- |
| Este build (portable `win-x64`) | OwnTV_Core `core-1.0.72` + OwnTV_Mobile 1.1.2 | suportado: ports `8089`/`8090`, NSD `_owntv._tcp.`/`_owntv-auto._tcp.`, `payload=21`, `.own` v28 |
| Este build | OwnTV_Core `1.0.73` | não suportado agora; entra na matriz só após release, actualização do pin/hash e novo `--protocol-probe` |
| Este build | Legacy `/owntv/v1/*`, porta `8710`, `OWNTVENC1` | não suportado |
| Este build | `.own` v28 de outro dispositivo com factores Windows desconhecidos | suportado: factos opacos sobrevivem ao round trip |
| Este build | backup de geração anterior não-v28 | apenas importação legada já existente; sem migrações novas |

Não há segundo motor, WinRT, Media Foundation, WorkerOwnTV, credenciais embutidas, chave OpenSubtitles, servidor ESPN próprio nem `Api-Key`. O flag de desporto desactiva também o trabalho de fundo do hub sem apagar configuração, cache ou alertas.

### Flags por funcionalidade

Todas as flags são locais, guardadas em `general.values` através de `Definições → Funcionalidades`, e têm valor por omissão `true`. F0/F1 e as correcções M8–M14 (F6a) não têm flag.

| Chave | Superfície quando desligada | Como validar |
| --- | --- | --- |
| `feature.f2` | grupo Fontes/guia, leafs de playlists, EPG, catch-up, proxy/DNS e filtros | folha de configuração e navegação directa desaparecem |
| `feature.f3` | grupo Reprodução/Imagem, latência, engine e controlos de reprodução | opções de mpv ficam ocultas |
| `feature.f4a` | aparência de legendas e pesquisa/eliminação de legendas | folhas e linhas relacionadas ficam ocultas |
| `feature.f5` | biblioteca, gravações, descargas, lembretes e linhas de Home | linha Downloads do Mais também desaparece |
| `feature.f6` | perfis, bloqueio parental e escolha de idioma | gestão de perfis e idioma fica oculta |
| `feature.f7` | botão Desporto, linha de jogos em Home, hub/alertas/calendário/multiview e actualizações em segundo plano | navegação para Desporto volta a Home; cache intacto |

### Verificação determinística (CI)

- `tests/OwnTV.Backup.Own.Tests/F8InteropTests.cs`: factos F2 e F7 entram no documento Core v28, passam pelo contentor encriptado e voltam aos snapshots sem perder blocos futuros nem introduzir `sportsConfigs` legado.
- `tests/OwnTV.Player.Mpv.Tests/F8PlaybackMatrixTests.cs`: recusa DRM explícita, escada de recuperação apenas para falhas locais do mpv e saltos de catch-up dentro da janela Core.
- `tests/OwnTV.Infrastructure.Storage.Tests/F8SportsCacheTests.cs`: respostas ESPN gravadas produzem `board.json` v3, mês v1, config e alertas, e o ranking continua a recusar canais DRM.
- `tests/OwnTV.Core.Tests/F8RolloutTests.cs`: omissões das flags, superfícies afectadas, presença dos interruptores e documentação de versões.

Resultado final deste commit: `dotnet build --no-restore -v:q` → 0 avisos/0 erros; `dotnet test --no-restore -v:q` → todos os testes passaram; `git diff --check` sem problemas.

### Checklist manual

Com um dispositivo real na mesma LAN, repetir os gates já pendentes antes de ampliar a matriz para 1.0.73:

- Parear em **Mais → Local sync**, executar **Sincronizar agora** nos dois sentidos, confirmar mDNS, rejeitar um nonce repetido e fazer round trip de `.own` nos formatos Core e legado.
- Em playback, confirmar provedor real, queda pela escada mpv, botão de catch-up e recusa explícita de DRM em canal marcado e no multiview.
- Em F6, verificar filtro infantil, rebloqueio do PIN após troca de perfil e ciclo das 28 línguas.
- Em F7, confirmar cartão de Home apenas na janela de uma hora, alerta uma vez por mudança de resultado, calendário sem refetch de meses passados e quatro instâncias mpv independentes.
- Alternar cada flag, reiniciar a aplicação e confirmar que os dados (favoritos, histórico, config Sports) permanecem e que a superfície volta exactamente como antes.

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

- Automatic updates are **disabled** by default. The repository `ruievmonteiro/OwnTV.Windows` is now public, so the anonymous `/releases/latest` endpoint returns the latest release.
- **Ajuda → Abrir página de versões…** opens `https://github.com/ruievmonteiro/OwnTV.Windows/releases` in the logged-in browser.
- The GitHub Releases client, version comparison, secure downloader and tests remain in the codebase. To enable automatic checks, set `UpdateDistribution.UpdatesEnabled` to `true`; the dialog, startup check and `update.*` settings then work unchanged.
- The portable ZIP is the supported package; it is opened with the shell, so Windows extracts it and the user runs the extracted exe — there is no silent self-update.
- A **Support** button is available in the **About** page (accessible from **More → App → About**) which links to [ko-fi.com/ruievmon](https://ko-fi.com/ruievmon) for voluntary contributions.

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
