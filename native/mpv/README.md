# libmpv (Windows x64)

The player links against `mpv-2.dll` through P/Invoke. The binary is **not**
committed to the repository (121 MB, above GitHub's per-file limit); fetch it
with the pinned release below.

## Fetch

```powershell
$url = 'https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261111/mpv-dev-x86_64-20261111-git-bcde6b93cc.7z'
$archive = Join-Path $env:TEMP 'mpv-dev-20261111.7z'
Invoke-WebRequest -Uri $url -OutFile $archive -UseBasicParsing
Get-FileHash -Algorithm SHA256 $archive   # must match the archive hash below
tar -xf $archive -C $env:TEMP\mpv-dev      # tar.exe ships with Windows 10+
Copy-Item $env:TEMP\mpv-dev\libmpv-2.dll native\mpv\x64\mpv-2.dll
```

`OwnTV.Desktop.App.csproj` copies `native/mpv/x64/mpv-2.dll` to the output
folder on build, so the app picks it up without further steps.

## Pinned build

| Item | Value |
| --- | --- |
| Build provider | [shinchiro/mpv-winbuild-cmake](https://github.com/shinchiro/mpv-winbuild-cmake) (listed by mpv.io) |
| Release | `20261111`, mpv `v0.42.0-38-gbcde6b93c` |
| Archive | `mpv-dev-x86_64-20261111-git-bcde6b93cc.7z` |
| Archive SHA256 | `273c079b11ea5575822f972756f4c9a71149a5c10130353abeb8586738938452` |
| Extracted `libmpv-2.dll` SHA256 | `88504ee5560942a955405e99dfb5971368e4cf851321f36565bf2a667271db1b` |

License notes: see [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
