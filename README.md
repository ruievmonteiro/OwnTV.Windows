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
| M5 | Polish, installer, updates | done (portable ZIP; updates disabled for public repo) |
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
| F0 · Protocol | Canonical OwnTV_Core 1.0.72 → Windows contract | done |
| F1 · Sync/backup/data | Core-compatible import/export, backup/merge | done |
| F2 · Sources/EPG/catch-up | Real Xtream, extra EPG feeds, proxy/DNS | done |
| F3 · Engine/playback | mpv-only engine, fallback ladder, playback speed | done |
| F4 · Player/UX | Dynamic stream info, subtitle styling, PiP/mini | F4a done |
| F5 · Library/Home | VOD rows, hero trailer, download limits | done |
| F6 · Profiles/i18n | Kids profile filter, PIN doors, 28 languages | done |
| F7 · Sports | Sports Hub, alerts, multiview | done |
| F8 · Validação/rollout | Windows × Mobile interoperability matrix | done |

## Port Status

[![Support on Ko-fi](https://img.shields.io/badge/Ko--fi-Support%20this%20port-FF5E5B?style=for-the-badge&logo=ko-fi&logoColor=white)](https://ko-fi.com/ruievmon)

This project is a Windows client reimplementing the OwnTV mobile experience. The objective is to port the Android application from [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile).

**Important notes:**
- This project is **not officially connected** to the original OwnTV application or its developers.
- Users are encouraged to also support the original Android application at [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile).
- Donations received via ko-fi will be converted into AI subscription credits to accelerate development of new features and improvements.

**Current focus:** Guaranteeing visual parity on the home screen and remaining menus, with several functionalities still not fully implemented.

**Status:** Functional portable build available; updates checked manually via GitHub Releases page.

## Reference repositories

The canonical OwnTV references for this client are:

- [OwnTV_Mobile](https://github.com/ahXN00/OwnTV_Mobile) — reference UI and feature parity for the phone client.
- [OwnTV_Core](https://github.com/ahXN00/OwnTV_Core) — headless engine and canonical data contracts.

This Windows client reimplements those contracts in C#/WPF.

## Build

```powershell
dotnet build OwnTV.Windows.sln -c Debug
```

## Run

```powershell
.\src\OwnTV.Desktop.App\bin\Debug\net10.0-windows\OwnTV.Desktop.App.exe
```