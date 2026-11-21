# OwnTV.Windows

Native Windows client for OwnTV: WPF + `libmpv` + Local Sync with the mobile app.

## Status

| Milestone | Scope | State |
| --- | --- | --- |
| M0 | libmpv embedded in a WPF `HwndHost` | done (manual go/no-go) |
| M1 | SQLite catalog, migrations, M3U import, 50k-channel UI gate | done |
| M2 | Local Sync (pairing, discovery, merge, auto-sync tray) | next |
| M3 | `.own` backup codec | |
| M4 | EPG / catch-up | |
| M5 | Polish, installer, updates | |

## Layout

```
src/OwnTV.Core                 domain + ports, no I/O
src/OwnTV.Application          application port contracts
src/OwnTV.Infrastructure.Storage   SQLite: migrations, repositories, queries
src/OwnTV.Infrastructure.Catalog   M3U parser + importer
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
```

The app stores its catalog in `%LOCALAPPDATA%\OwnTV\owntv.db`.

## Run

```powershell
.\src\OwnTV.Desktop.App\bin\Debug\net10.0-windows\OwnTV.Desktop.App.exe
```

- **Ficheiro → Importar M3U…** imports a playlist. Re-importing the same file replaces its channels.
- **Ferramentas → playlist sintética (50 mil)** seeds a deterministic 50k catalog for the virtualization gate.
- **Ferramentas → Spike M0** opens the raw libmpv embedding harness.
- Double-click a channel to play it in a separate mpv window.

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
