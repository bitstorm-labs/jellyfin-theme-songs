# Third-party notices

Theme Songs is MIT-licensed (see [LICENSE](LICENSE)). The release zip contains
only `Jellyfin.Plugin.ThemeSongs.dll`; no third-party code or data ships
inside it. The plugin builds on, or contacts at runtime, the projects and
services below. Each keeps its own license and terms, and none of them
endorses this plugin.

## Software

| Project | How Theme Songs uses it | License |
|---|---|---|
| [Jellyfin](https://github.com/jellyfin/jellyfin) | Host server; the plugin compiles against the `Jellyfin.Controller` package and runs inside Jellyfin | GPL-2.0 |
| [yt-dlp](https://github.com/yt-dlp/yt-dlp) | YouTube backup only: the official standalone build is downloaded from yt-dlp's GitHub releases at runtime, checked against its published SHA-256 sums, and run as a separate program. Not bundled. | [Unlicense](https://github.com/yt-dlp/yt-dlp/blob/master/LICENSE); the standalone builds bundle components listed in yt-dlp's [THIRD_PARTY_LICENSES.txt](https://github.com/yt-dlp/yt-dlp/blob/master/THIRD_PARTY_LICENSES.txt) |
| [FFmpeg](https://ffmpeg.org/) (Jellyfin's build, [jellyfin-ffmpeg](https://github.com/jellyfin/jellyfin-ffmpeg)) | yt-dlp uses the ffmpeg that ships with Jellyfin to convert audio to MP3. Not bundled. | LGPL-2.1+ / GPL depending on build |

Used only to build and test (not shipped): [xUnit.net](https://github.com/xunit/xunit)
(Apache-2.0), [coverlet](https://github.com/coverlet-coverage/coverlet) (MIT),
[Microsoft.NET.Test.Sdk](https://github.com/microsoft/vstest) (MIT).

CI uses these GitHub Actions, all MIT-licensed and pinned to commit SHAs:
[actions/checkout](https://github.com/actions/checkout),
[actions/setup-dotnet](https://github.com/actions/setup-dotnet),
[actions/create-github-app-token](https://github.com/actions/create-github-app-token),
[actions/upload-artifact](https://github.com/actions/upload-artifact),
[actions/download-artifact](https://github.com/actions/download-artifact),
[softprops/action-gh-release](https://github.com/softprops/action-gh-release) and
[dependabot/fetch-metadata](https://github.com/dependabot/fetch-metadata).

## Data and services

| Source | How Theme Songs uses it | Terms |
|---|---|---|
| Your own [Plex Media Server](https://www.plex.tv/) | Optional first source: reads your TV libraries and copies the themes your server already has, using your token | [Plex's terms](https://www.plex.tv/about/privacy-legal/plex-terms-of-service/) |
| [tvthemes.plexapp.com](https://tvthemes.plexapp.com) (Plex, Inc.) | Requests `<tvdb id>.mp3` | Plex's terms |
| [ThemerrDB](https://github.com/LizardByte/ThemerrDB) by [LizardByte](https://github.com/LizardByte) | YouTube backup: reads one show's JSON file (by TMDB id) at runtime to find its theme video | [BSD-3-Clause](https://github.com/LizardByte/ThemerrDB/blob/master/LICENSE) |
| [YouTube](https://www.youtube.com/) | YouTube backup: the theme video's audio is downloaded by yt-dlp | [YouTube Terms of Service](https://www.youtube.com/t/terms); downloading may not be permitted, which is why the backup is off by default |
| [TheTVDB](https://thetvdb.com/) and [TMDB](https://www.themoviedb.org/) | Series ids, as already stored by Jellyfin's metadata providers, are used to look themes up | This product uses TMDB and TheTVDB ids but is not endorsed or certified by TMDB or TheTVDB |

The theme songs themselves belong to their respective rights holders. The
plugin fetches them for personal use on your own server.
