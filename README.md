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
| M5 | Polish, installer, updates | |

## Layout

```
src/OwnTV.Core                 domain + ports, no I/O
src/OwnTV.Application          application port contracts
src/OwnTV.Infrastructure.Storage   SQLite: migrations, repositories, queries
src/OwnTV.Infrastructure.Catalog   M3U parser + importer
src/OwnTV.Infrastructure.Stalker   Stalker EPG client + XMLTV parser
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
```

The app stores its catalog in `%LOCALAPPDATA%\OwnTV\owntv.db`.

## Run

```powershell
.\src\OwnTV.Desktop.App\bin\Debug\net10.0-windows\OwnTV.Desktop.App.exe
```

- **Ficheiro → Importar M3U…** imports a playlist. Re-importing the same file replaces its channels.
- **Guia → Programação (EPG)…** opens the cached guide; double-click a programme with a catch-up URL to play it.
- **Ficheiro → Importar canais do Stalker…** loads the portal channel list into the catalog; double-click a live channel to resolve its stream and play it.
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
- **Atualizar do Stalker** calls `get_epg_info` for yesterday/today/tomorrow as needed, maps channel ids back to their `tvg-id`, discards out-of-window and unknown channels, de-duplicates programmes and stores catch-up URLs.
- Stalker timestamps (`yyyyMMddHHmmss +ZZZZ`), ISO 8601 and date-only values are accepted. Catch-up URLs may come from `<catchup>`, `<catchup-url>`, `<url>` or `<properties><url>`.
- The importer's native id is `{tvg-id}#{url-hash}`; only the `tvg-id` part is used as the EPG key, so HD/SD variants share the same guide.

## Stalker live channels (M4.1)

- **Ficheiro → Importar canais do Stalker…** opens a credentials dialog (portal URL, MAC, optional token/map/template) before importing. **Importar canais** in the guide settings uses the inline fields and requires the same MAC. Both save the settings and then fetch `get_all_channels`, creating a `stalker` source through the same `CatalogWriter` used by M3U.
- The MAC is sent as a `Cookie: mac=<MAC>; stb_lang=en;` header on every portal request (EPG, channel list and stream resolution), because Stalker middleware identifies subscribers by MAC — the token alone is not enough.
- Channel identity is `{epgKey}#{SHA256(portal + '\n' + channelId)[0..8]}`. The `epgKey` comes from the existing `tvg-id=stalkerChannelId` map, so live channels and M4 programmes share the same guide.
- `channels.stream_url` stores the stable reference `stalker:{channelId}` — not an expiring portal URL. `IPlaybackUrlResolver` resolves it on double-click (30-second in-memory cache) and passes the portal origin as `Referer`.
- **Template do stream** in the guide settings is optional. Default is `{portal}/server/api/?action=get_stream&channel_id={id}&token={token}`; vendor variants can use `{portal}`, `{id}` and `{token}` placeholders.
- Stalker channels are local catalog rows (not synced facts); re-importing replaces that source. No schema migration was needed.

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
