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

See `README.md` ("Reference repositories") for how these references are used. The F5 home-feed, download-ramp, transfer-rate, episode-order, recording and reminder rules are independent C# reimplementations of the algorithms in OwnTV_Core `core-1.0.72`; no upstream source file is vendored.

## mpv / libmpv

- Project: <https://mpv.io/> — source: <https://github.com/mpv-player/mpv> (GPL-2.0-or-later).
- Windows build provider: <https://github.com/shinchiro/mpv-winbuild-cmake>, pinned in `native/mpv/README.md`. `mpv-2.dll` is fetched at build time and is not committed to this repository.
- The player uses libmpv through P/Invoke only; no code from a second media engine is included.

## TheIntroDB

- Service: <https://theintrodb.com/> — API: <https://api.theintrodb.org/v4>.
- The Windows client performs a read-only `/v4/media` lookup directly from the device. It sends only the TMDB id, optional season/episode, file duration and, when the viewer supplied one, their key as a `Bearer` header. No server relays the request, no credential is bundled in this repository, and lookup failures never affect playback.
- Skip data is used under TheIntroDB's published client-side terms; see <https://theintrodb.com/terms> for the current terms.
