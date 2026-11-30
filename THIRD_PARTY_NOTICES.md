# Third-party notices

## OwnTV TV reference brand assets and fonts

Source: <https://github.com/ahXN00/OwnTV> (GPL-3.0).

The following files were copied from the TV repository to reproduce its Stage UI:

- `src/OwnTV.Desktop.App/Resources/Brand/owntv_icon.png`
- `src/OwnTV.Desktop.App/Resources/Brand/owntv_logo.png`
- `src/OwnTV.Desktop.App/Resources/Fonts/*.ttf`

Upstream license: <https://github.com/ahXN00/OwnTV/blob/main/LICENSE>.

## Canonical technical references

The brand assets above come from the TV repository. The behavioural and data-contract references for this client are always:

- <https://github.com/ahXN00/OwnTV_Mobile> — reference UI and feature parity.
- <https://github.com/ahXN00/OwnTV_Core> — headless engine and canonical contracts.

See `README.md` ("Reference repositories") for how these references are used. The F5 home-feed, download-ramp, transfer-rate, episode-order, recording and reminder rules, and the F7 Sports rules, are independent C# reimplementations of the algorithms in OwnTV_Core `core-1.0.72`; no upstream source file is vendored. F8 pins validation and rollout to that same `core-1.0.72` reference (`2f5ff5368fd9218511a7632f44a3a97847aca359`); the deterministic E2E fixtures and local feature flags add no third-party code, key or hosted service.

## OwnTV_Core localized strings (F6)

Source: <https://github.com/ahXN00/OwnTV_Core> at tag `core-1.0.72` (`2f5ff5368fd9218511a7632f44a3a97847aca359`), GPL-3.0 — <https://github.com/ahXN00/OwnTV_Core/blob/core-1.0.72/LICENSE>.

The 26 satellite resource files `src/OwnTV.Desktop.App/Resources/Strings.*.resx` carry translations taken from the Android string resources under `core/src/main/res/values-*/` in that tag (`strings.xml`, `strings_content.xml`, `strings_features.xml`, `strings_player.xml`, `strings_settings.xml`, `strings_setup.xml`). Each localized value was matched to the desktop key by its EN-US source value, with positional `%s`/`%1$s` placeholders converted to `{0}`-style format items. Keys without a Core match keep the EN-US value through `ResourceManager` fallback. No Kotlin source file is vendored; the adult-category and PIN-door behaviour is an independent C# reimplementation.

## ESPN public Sports data (F7)

- Scoreboard, calendar, summary, standings, ranking and team data come from ESPN's public read-only JSON endpoints at <https://site.api.espn.com> and <https://site.web.api.espn.com>. No account, API key, WorkerOwnTV relay or custom server is used, and no ESPN code or assets are vendored.
- Team crests are loaded at runtime from ESPN's own image host (`a.espncdn.com`) through ESPN's 96 px resizer; they are not copied into this repository.
- The Sports catalog, cache shape, timing windows, alert rules, watch ranking and backup facts are independent C# reimplementations of the contracts in OwnTV_Core tag `core-1.0.72` (`2f5ff5368fd9218511a7632f44a3a97847aca359`). Recorded ESPN answers used by tests are kept under `tests/OwnTV.Infrastructure.Storage.Tests/Fixtures/Sports/`; they are trimmed test fixtures from that tag, not production data.

## mpv / libmpv

- Project: <https://mpv.io/> — source: <https://github.com/mpv-player/mpv> (GPL-2.0-or-later).
- Windows build provider: <https://github.com/shinchiro/mpv-winbuild-cmake>, pinned in `native/mpv/README.md`. `mpv-2.dll` is fetched at build time and is not committed to this repository.
- The player uses libmpv through P/Invoke only; no code from a second media engine is included.

## TheIntroDB

- Service: <https://theintrodb.com/> — API: <https://api.theintrodb.org/v4>.
- The Windows client performs a read-only `/v4/media` lookup directly from the device. It sends only the TMDB id, optional season/episode, file duration and, when the viewer supplied one, their key as a `Bearer` header. No server relays the request, no credential is bundled in this repository, and lookup failures never affect playback.
- Skip data is used under TheIntroDB's published client-side terms; see <https://theintrodb.com/terms> for the current terms.
