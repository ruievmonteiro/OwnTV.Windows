# OwnTV.Windows

Native Windows client for OwnTV: WPF + `libmpv` + Local Sync with the mobile app.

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
