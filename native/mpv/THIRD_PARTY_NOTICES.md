# Third-party notices

## libmpv (Windows x64)

- Upstream: https://mpv.io/ — https://github.com/mpv-player/mpv
- Build provider: https://github.com/shinchiro/mpv-winbuild-cmake (listed by mpv.io)
- Release: `20261111`, mpv `v0.42.0-38-gbcde6b93c`, built 2026-11-11
- Archive: `mpv-dev-x86_64-20261111-git-bcde6b93cc.7z`
- Source URL: https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261111/mpv-dev-x86_64-20261111-git-bcde6b93cc.7z
- Archive SHA256: `273c079b11ea5575822f972756f4c9a71149a5c10130353abeb8586738938452`
- Extracted binary: `libmpv-2.dll`, renamed to `mpv-2.dll` for the client API
- Binary SHA256: `88504ee5560942a955405e99dfb5971368e4cf851321f36565bf2a667271db1b`
- Binary size: 121,789,952 bytes
- License: this build ships GPL components (FFmpeg/libplacebo); treat as GPL and keep this project GPLv3. Verify the exact license flags before a public release.

The DLL contains a static FFmpeg build; no additional runtime DLLs are required by the client API.
