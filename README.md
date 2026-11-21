# OwnTV.Windows

Native Windows client for OwnTV: WPF + `libmpv` + Local Sync with the mobile app.

## Status

| Milestone | Scope | State |
| --- | --- | --- |
| M0 | libmpv embedded in a WPF `HwndHost` | done (manual go/no-go) |
| M1 | SQLite catalog, migrations, M3U import, 50k-channel UI gate | done |
| M2 | Local Sync (pairing, discovery, merge, auto-sync tray) | done |
| M3 | `.own` backup codec (encryption, assets, file I/O) | done |
| M4 | EPG / catch-up (Stalker XMLTV) | done |
| M4.1 | Stalker live channels + stream resolution | done |
| M5 | Polish, installer, updates | done (portable ZIP); MSIX/MSI optional |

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

- **Ficheiro → Importar M3U…** imports a playlist. Re-importing the same file replaces its channels.
- **Guia → Programação (EPG)…** opens the cached guide; double-click a programme with a catch-up URL to play it.
- **Ficheiro → Importar canais do Stalker…** loads the portal channel list into the catalog; double-click a live channel to resolve its stream and play it. The dialog can also clear every existing channel first. **Ficheiro → Limpar canais existentes…** does the same without importing.
- **Ferramentas → playlist sintética (50 mil)** seeds a deterministic 50k catalog for the virtualization gate.
- **Ferramentas → Spike M0** opens the raw libmpv embedding harness.
- Double-click a channel to play it in a separate mpv window.
- Closing the window hides the app in the system tray; auto-sync keeps running there. Use **Sair** in the tray menu to exit.

## Local Sync (M2)

- **Sincronização → Emparelhar…** opens the pairing dialog: enter the peer IP/port/PIN, or use **Procurar na rede** (UDP discovery). **Mostrar PIN deste PC** opens a five-minute window for the inverse direction.
- **Sincronização → Dispositivos emparelhados…** lists peers, removes them or runs a sync on demand.
- **Sincronização → Auto-sync** toggles the background loop; due agreements are synced every 10 s with a configurable gap (default 60 s).
- The local endpoint listens on `http://<LAN-IP>:8710` (no admin URL ACL needed). All sync routes except `/hello` and `/pair` require HMAC-SHA256 signatures, a fresh nonce and a device known to `paired_devices`.
- Merge rules: newest `updatedAt` wins, tombstones win ties, remaining ties go to the higher `deviceId`, tombstones older than 30 days are pruned.
- Payloads use the `.own` container. The plain form (`OWNTVBK1` + length + JSON) is also the sync wire format; encrypted files use `OWNTVENC1` + AES-256-GCM with PBKDF2-HMAC-SHA256 (100k iterations) and legacy headless JSON is accepted on import.

## Backups (M3)

- **Ficheiro → Exportar backup .own…** writes the replicated facts plus stored assets to a `.own` file. Leave "Sem palavra-passe" checked for a plain container, or enter a password for AES-256-GCM encryption.
- **Ficheiro → Importar backup .own…** reads plain, encrypted or legacy JSON backups, merges facts with the usual version rules and extracts assets to `%LOCALAPPDATA%\OwnTV\assets`. Encrypted files prompt for the password.
- Asset names are validated (`wallpaper/`, `subtitles/`, `avatars/`, `backup.json`); traversal, absolute paths and drive prefixes are rejected before any file is written.

## EPG and catch-up (M4)

- The guide caches XMLTV programmes in SQLite (`epg_programmes`, schema v4) and reads them without contacting the portal. Rows older than 30 days are pruned on every refresh.
- **Guia → Programação (EPG)…** has a Stalker settings panel: portal base URL (e.g. `http://provider/stalker_portal`), optional token and an optional channel map (`tvg-id=stalkerChannelId;...`). Unmapped channels use their `tvg-id` directly.
- **Atualizar do Stalker** calls `get_epg_info` for yesterday/today/tomorrow as needed, maps channel ids back to their `tvg-id`, discards out-of-window and unknown channels, de-duplicates programmes and stores catch-up URLs. Both JSON (modern portals) and XMLTV responses are accepted.
- All portal calls use `/server/load.php?type=...&action=...&JsHttpRequest=1-xml` with a MAC handshake; a `/c` suffix in the portal URL is treated as UI-only. Stalker timestamps (`yyyyMMddHHmmss +ZZZZ`), ISO 8601 and date-only values are accepted. Catch-up URLs may come from `<catchup>`, `<catchup-url>`, `<url>` or `<properties><url>`, or from the JSON `catchup`/`url` fields.
- The importer's native id is `{tvg-id}#{url-hash}`; only the `tvg-id` part is used as the EPG key, so HD/SD variants share the same guide.

## Stalker live channels (M4.1)

- **Ficheiro → Importar canais do Stalker…** opens a credentials dialog (portal URL, MAC, optional token/map and clear-channels option) before importing. **Importar canais** in the guide settings uses the inline fields and requires the same MAC. Both save the settings and then fetch `get_all_channels` from `/server/load.php`, creating a `stalker` source through the same `CatalogWriter` used by M3U.
- The portal URL can end in `/c` or `/stalker_portal`; the API base is the origin before that suffix. A `handshake` request exchanges the MAC for a token (cached for 30 minutes and refreshed on auth failures). The MAC is sent as `Cookie: mac=<MAC>; stb_lang=en; timezone=Europe/London` (plus `token` and `Authorization: Bearer` after handshake) on every portal request, because Stalker middleware identifies subscribers by MAC.
- Channel identity is `{epgKey}#{SHA256(portal + '\n' + channelId)[0..8]}`. The `epgKey` comes from the existing `tvg-id=stalkerChannelId` map, so live channels and M4 programmes share the same guide.
- `channels.stream_url` stores `stalker:{channelId}\nffmpeg {portalCmd}` — the stable reference plus the portal command needed by `create_link`. The command is hidden in the channel list; `IPlaybackUrlResolver` calls `create_link` on every double-click because the resulting `play_token` is single-use. The player must send the returned `UserAgent`/`Referer` to mpv (`user-agent`/`referrer` options) or the CDN replies with HTTP 401. The old **Template do stream** field is kept for compatibility but is no longer used.
- **Ficheiro → Limpar canais existentes…** (or the dialog checkbox) removes all local channels, categories and sources in one transaction after confirmation; settings and cached EPG rows are kept. Sync may restore channels from a peer, so disable auto-sync first when clearing permanently.
- Stalker channels are local catalog rows (not synced facts); re-importing replaces that source. No schema migration was needed.

## Player and UX polish (M5)

- The player window has **Pausa/Continuar**, **Parar** and a volume slider (0–150). Live streams show **Em direto** instead of `00:00:00 / 00:00:00`; VOD/catch-up keeps the position/duration display.
- libmpv `end_file` errors are mapped to Portuguese messages and shown in the player; `IPlaybackService` now exposes `SetPausedAsync` and `SeekAsync`. Errors and unhandled exceptions are appended to the app data log (`%LOCALAPPDATA%\OwnTV\erros.log`, or `.\data\erros.log` in portable mode) and rotated at 512 KB.
- Stalker/playlist/backup imports, channel clearing and EPG refresh show progress overlays and actionable validation messages (missing portal URL/MAC, empty guide, last guide update time).

## Updates (M5)

- **Ajuda → Verificar atualizações…** (also in the tray) queries `https://api.github.com/repos/ruievmonteiro/OwnTV.Windows/releases/latest`. Tags such as `v0.3.0` or `1.2.3-beta` are compared with the running version from the assembly (currently `0.2.0`).
- The dialog shows the current/latest versions and release notes, and offers **Transferir** (downloads the first supported asset — `.zip`, `.msi` or `.exe` — into the app data folder (`%LOCALAPPDATA%\OwnTV\updates`, or `.\data\updates` in portable mode) and opens it), **Abrir página** and **Ignorar versão**. Release assets named `*source*` are skipped.
- The **Verificar no arranque** checkbox toggles the 6-hour background check. Last check time, auto-check and ignored version are stored in the shared `settings` table under `update.*`; a GitHub 404 simply means "no releases yet". A newer version raises a tray balloon.
- Downloads only accept HTTPS URLs on GitHub hosts. The portable ZIP is the supported package (see below); the downloaded asset is opened with the shell so Windows extracts it and the user runs the extracted exe — there is no silent self-update.

## Portable build (M5)

```powershell
.\scripts\publish-portable.ps1
# PORTABLE_ZIP=...\artifacts\OwnTV-0.2.0-portable.zip
```

- The script publishes `OwnTV.Desktop.App` self-contained for `win-x64`, verifies the pinned `mpv-2.dll` SHA256, adds `portable.txt` and `THIRD_PARTY_NOTICES.md` (GPL), and zips the result (~117 MB). Output is ignored by Git.
- Extract the ZIP anywhere and run `OwnTV.Desktop.App.exe`: no installer, admin rights or .NET runtime needed. Because `portable.txt` is present, the database, assets, error log and downloaded updates live in `.\data\` next to the executable — the whole folder can be copied to another PC.
- Removing `portable.txt` switches back to `%LOCALAPPDATA%\OwnTV`. Data does **not** migrate automatically between the two modes; use **Exportar/Importar backup .own** to move a catalog.
- The generated ZIP is the asset to attach to a GitHub release, so **Verificar atualizações** downloads exactly this package.

Headless switches (useful for seeds and perf checks):

```powershell
OwnTV.Desktop.App.exe --seed-synthetic 50000
OwnTV.Desktop.App.exe --stats
OwnTV.Desktop.App.exe --query-bench
```

## Catalog notes

- Keyset pagination over `(sort_key, source_id, native_id)`; the UI loads the full filtered set once and relies on WPF list virtualization.
- Search folds case and diacritics in C# (`name_search`), so `cafe` finds `Café` without SQLite ICU.
- Channel identity is `tvg-id` plus a stream-URL hash, keeping HD/SD variants distinct while preserving the EPG id.

## libmpv licensing

The bundled build contains GPL components; treat the project as GPLv3 until the license audit is done. Details in [native/mpv/THIRD_PARTY_NOTICES.md](native/mpv/THIRD_PARTY_NOTICES.md).
