# yt-dlp (Windows x64 helper)

Trailer/YouTube playback through the internal mpv player requires a YouTube
resolver available to mpv (commonly `yt-dlp`). This project does **not** download
it automatically; place a pinned binary here for local builds and portable
packages.

## Fetch (manual)

Download the official Windows build and place it at:

- `native/yt-dlp/yt-dlp.exe`

Recommended source (official): https://github.com/yt-dlp/yt-dlp/releases

## Pinned build (example used for validation)

| Item | Value |
| --- | --- |
| File | `yt-dlp.exe` |
| Version | `2026.12.06` (record the SHA256 of your file in `THIRD_PARTY_NOTICES.md`) |

Notes:
- Keep the binary out of default Git tracking if you prefer (see repo `.gitignore`).
- The app/runtime must find `yt-dlp` on `PATH` or alongside the executable depending on mpv/ytdl configuration; packaging copies it next to `OwnTV.Desktop.App.exe` in publish output.
