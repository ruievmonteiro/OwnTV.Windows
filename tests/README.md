# Test projects

| Project | Milestone | Covers |
| --- | --- | --- |
| `OwnTV.Core.Tests` | M1 | M3U parsing: attributes, quotes, groups, radio detection, BOM/CRLF |
| `OwnTV.Infrastructure.Storage.Tests` | M1/M2/M3/M4/M4.1/M5 | migrations, importer, keyset pagination, accent-insensitive search, 50k gate, sync state/facts/settings, asset file store, EPG cache/query/settings, Stalker catalog import, update settings, portable path detection |
| `OwnTV.Sync.Local.Tests` | M2 | merge rules, HMAC signing, HTTP pairing, signed transport, replay rejection, coordinator convergence |
| `OwnTV.Backup.Own.Tests` | M3 | `.own` probe, plain/encrypted round-trip, wrong password, tampering, legacy JSON, asset path validation |
| `OwnTV.Infrastructure.Stalker.Tests` | M4/M4.1 | XMLTV timestamp/parse variants, URI building, period selection, channel mapping, de-duplication, JSON/XML channel list, stream URL resolution |
| `OwnTV.Player.Mpv.Tests` | M5 | managed mapping of libmpv `end_file` events to user-facing errors |
| `OwnTV.Infrastructure.Updates.Tests` | M5 | tag parsing/comparison, GitHub Releases JSON mapping, asset preference, download URL validation |
| `OwnTV.Player.Mpv.SmokeTests` | M0 | manual harness, outside CI |

Tests run on the .NET 10 Microsoft.Testing.Platform runner (see `global.json`):

```powershell
dotnet test --project tests\OwnTV.Core.Tests\OwnTV.Core.Tests.csproj
dotnet test --project tests\OwnTV.Infrastructure.Storage.Tests\OwnTV.Infrastructure.Storage.Tests.csproj
dotnet test --project tests\OwnTV.Sync.Local.Tests\OwnTV.Sync.Local.Tests.csproj
dotnet test --project tests\OwnTV.Backup.Own.Tests\OwnTV.Backup.Own.Tests.csproj
dotnet test --project tests\OwnTV.Infrastructure.Stalker.Tests\OwnTV.Infrastructure.Stalker.Tests.csproj
dotnet test --project tests\OwnTV.Player.Mpv.Tests\OwnTV.Player.Mpv.Tests.csproj
dotnet test --project tests\OwnTV.Infrastructure.Updates.Tests\OwnTV.Infrastructure.Updates.Tests.csproj
```

VSTest options such as `--nologo` are not accepted in this mode.
