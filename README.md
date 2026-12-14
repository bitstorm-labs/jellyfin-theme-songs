<img src="logo.png" alt="Theme Songs" width="96" align="right" />

# Theme Songs

**By Bitstorm Labs** · [Latest release](https://github.com/bitstorm-labs/jellyfin-theme-songs/releases/latest)

A Jellyfin plugin that downloads TV series theme songs and saves them as
`theme.mp3` in each series folder, so Jellyfin's built-in "Play Theme Songs"
feature has something to play.

## Works with Sashimi

Sashimi plays the theme quietly when you open a series page. It reads Jellyfin's
`/Items/{id}/ThemeMedia`, so this plugin only has to put the file in place.

| Platform | Theme songs | Setting |
|---|---|---|
| Apple TV | yes | Settings, Play Theme Songs |
| iPhone and iPad | yes | Settings, Play Theme Songs |
| Android | yes | Settings, Play theme songs |
| Roku | yes | Settings, Play Theme Songs |

Without themes on disk, series pages are silent.

## What it does

- Runs a **nightly scheduled task** that sweeps your library for series
  without a `theme.mp3` and attempts to download one.
- Optionally fetches a theme **as soon as a new series is added** to the
  library (see settings below).
- Gets TV themes from up to three sources, in order: **your own Plex server**
  (optional), **tvthemes.plexapp.com** (free, no SLA, and refusing other apps
  since December 2026), and an optional **YouTube backup** via ThemerrDB. TV
  series only, not movies.
- **Never overwrites** an existing `theme.mp3` — if one is already there
  (however it got there), the plugin leaves it alone.
- Validates every download before writing it (checks it's actually a
  playable MP3, not an error page or truncated file) and writes atomically,
  so a failed or interrupted download can never leave behind a corrupt or
  partial `theme.mp3`.
- Skips series that have no TVDB ID silently, by design. This includes
  things like YouTube-channel "series" some libraries contain — there's
  nothing to look up a theme by, so the plugin doesn't log noise for them.
- Remembers failed attempts and backs off (see `RetryAfterDays` below)
  instead of hammering the upstream service every night for a show that
  simply doesn't have a theme available.

On the reference library this plugin was built against, a full sweep found
themes for **180 of roughly 305 series** — a useful baseline for what
"coverage" looks like in practice, not a guarantee for your library.

## How it works

Both triggers — the nightly sweep and the on-add hook — run the same steps for
each series:

1. **Already has a `theme.mp3`?** Skip. A file you placed yourself always wins.
2. **Find its TVDB ID.** The source is keyed by TVDB, so a series without one is
   skipped silently rather than logged as a failure.
3. **Check recent history.** A series that was looked up recently and had no
   theme is left alone until `RetryAfterDays` has passed.
4. **Download**, throttled to ~1 request/sec to stay polite to a free service.
5. **Validate before writing.** A missing theme returns a small HTML error page,
   not a 404. Unchecked, that page would land on disk named `theme.mp3` and every
   client would try to play it.
6. **Write atomically** — temp file, then rename — so a download interrupted by a
   restart can't leave a half-written file that looks valid.
7. **Refresh the item.** Jellyfin doesn't notice a new `theme.mp3` on its own;
   without this the file exists but nothing plays it.

A genuine "no theme exists" is remembered and retried on the interval. A
*temporary* failure — server error, timeout, a download that fails validation —
is deliberately **not** remembered, so a bad hour upstream can't mark your whole
library as themeless until the interval expires.

## Requirements

- **Jellyfin 10.11 or later** (the manifest's target ABI is 10.11.0.0; it also runs on
  Jellyfin 12). The latest version is on the
  [releases page](https://github.com/bitstorm-labs/jellyfin-theme-songs/releases/latest).
- The Jellyfin server process needs **write access** to your TV library
  folders — that's where `theme.mp3` files get created.

## Settings

Configure from Jellyfin's dashboard under Plugins → Theme Songs:

| Setting | Default | Description |
|---|---|---|
| `RetryAfterDays` | 7 | Days to wait before retrying a series whose theme wasn't found last time. |
| `EnableItemAddedHook` | on | Fetch a theme as soon as a new series is added, instead of waiting for the next nightly sweep. |
| `PlexServerUrl` | empty | Your own Plex server's address, for example `http://192.168.1.10:32400`. Optional; see below. |
| `PlexToken` | empty | Token for that Plex server. Sent only to that address, in a header. |
| `EnableYouTubeFallback` | off | Use ThemerrDB + yt-dlp when Plex has no theme. See below. |
| `YtDlpPath` | empty | Your own yt-dlp binary. Empty means the plugin downloads and verifies one. |

## Installation

Add this repository to Jellyfin (Dashboard → Plugins → Repositories → Add
Repository) using the manifest URL:

```
https://raw.githubusercontent.com/bitstorm-labs/jellyfin-theme-songs/main/manifest.json
```

Then install "Theme Songs" from Dashboard → Plugins → Catalog and restart
Jellyfin.

> **If Jellyfin says it can't read the repository, wait a minute and retry.**
> `raw.githubusercontent.com` caches for a few minutes, so adding the
> repository within that window of a fresh release can return a stale or
> missing manifest. It is not a configuration problem.

### Installing or upgrading manually

Build from source (see below), then place the DLL in
`<jellyfin-config>/plugins/Theme Songs_<version>/`, where `<version>` is the
four-part version you're installing (for example `Theme Songs_1.4.0.0`).

> **Stop Jellyfin before replacing the DLL.** Overwriting the file while the
> server is running corrupts the memory-mapped assembly, and Jellyfin logs a
> `System.BadImageFormatException: Bad IL range` naming this plugin during its
> *next shutdown*. The plugin itself is fine — the fix is the ordering:
>
> ```bash
> docker stop jellyfin
> cp Jellyfin.Plugin.ThemeSongs.dll "…/plugins/Theme Songs_<version>/"
> docker start jellyfin
> ```

## Verifying it works

1. **Run it on demand** — Dashboard → Scheduled Tasks → "Download theme
   songs" → Run. It processes roughly one series per second, so a first sweep
   of a large library takes a few minutes.
2. **Check the files** — `find /path/to/media -maxdepth 4 -name theme.mp3 | wc -l`
3. **Check Jellyfin sees them** — a theme only becomes visible after a
   metadata refresh, which the plugin triggers automatically:

   ```
   GET /Items/<seriesId>/ThemeMedia?api_key=<key>
   ```

   `ThemeSongsResult.TotalRecordCount` of 1 means that series has a playable
   theme. It can lag the download by a minute or two.
4. **Hear it** — theme playback is a *client* setting. In Jellyfin web it's
   Settings → Playback → "Play theme songs". Open a series page and it should
   play.

**If every lookup fails with HTTP 403:** the theme source is refusing requests,
not your server. Since December 2026 tvthemes.plexapp.com answers every request
with a Cloudflare block page, from any network
([#22](https://github.com/bitstorm-labs/jellyfin-theme-songs/issues/22)).
The plugin stops a run after 5 failures in a row, so the log gets one warning
instead of one per series. It never marks a show as having no theme because of
a 403, so it picks up where it left off once the source answers again. Themes
you already have stay put. To keep getting themes meanwhile, turn on the
YouTube backup (below).

## Your own Plex server

If you also run Plex, give the plugin your Plex server's address and
[token](https://support.plex.tv/articles/204059436-finding-an-authentication-token-x-plex-token/)
in the settings. It reads your Plex TV libraries once per run and copies the
theme Plex already has for each show (matched by TVDB, then TMDB id) before
asking any other source. Plex servers still receive themes from Plex even while
tvthemes.plexapp.com refuses other apps, so this is the most complete source
for anyone running both.

The token is kept in Jellyfin's plugin settings, sent only to the address you
enter, and only in a request header, so it never appears in URLs or logs.

## YouTube backup (ThemerrDB)

Off by default. Turn on **Use YouTube as a backup** in the plugin settings and,
whenever Plex has no theme for a show or refuses the request, the plugin:

1. Looks the show up by its TMDB id in
   [ThemerrDB](https://github.com/LizardByte/ThemerrDB), a community-maintained
   list of theme videos (about 2,500 TV shows).
2. Downloads that video's audio as MP3 with [yt-dlp](https://github.com/yt-dlp/yt-dlp).
   Videos longer than 10 minutes are skipped.

There is nothing to install. The plugin downloads the official standalone
yt-dlp build for your system into its data folder, checks it against the
release checksums, and refreshes it weekly, because YouTube changes often and
old yt-dlp builds stop working. If you'd rather manage yt-dlp yourself, or the
plugin can't fetch a build for your platform, set **yt-dlp path**. yt-dlp uses
Jellyfin's own ffmpeg to make the MP3.

Plex stays the first choice. If Plex fails 5 times in a row, the plugin stops
asking it for the rest of that run. Downloading from YouTube may be against
YouTube's terms of service; whether to turn this on is your call.

## Building from source

```bash
dotnet restore
dotnet build -c Release
dotnet test -c Release
```

## Versioning

Released as `vMAJOR.MINOR.PATCH` tags. Each tag builds the plugin, publishes a
zip to [Releases](https://github.com/bitstorm-labs/jellyfin-theme-songs/releases),
and appends the version to `manifest.json` so the repository URL above always
lists every release. Per-version changelogs are on the release pages.

## Contributing

Bug reports and pull requests are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md).
A show missing its theme is best fixed upstream in
[ThemerrDB](https://github.com/LizardByte/ThemerrDB#contributing), so every user
benefits. Security issues: [SECURITY.md](SECURITY.md).

## License

MIT — see [LICENSE](LICENSE).

## Credits

Theme Songs stands on other people's work. Full details and licenses are in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

- [Jellyfin](https://jellyfin.org/) (GPL-2.0): the server this runs in, and its
  `Jellyfin.Controller` plugin API.
- [Plex](https://www.plex.tv/): themes come from your own Plex Media Server (if
  you connect one) and from tvthemes.plexapp.com, run by Plex, Inc.
- [ThemerrDB](https://github.com/LizardByte/ThemerrDB) by
  [LizardByte](https://github.com/LizardByte) (BSD-3-Clause): the community list
  of theme videos behind the YouTube backup. Thanks to everyone who submits themes
  to it. Missing a show? You can
  [add it there](https://github.com/LizardByte/ThemerrDB#contributing).
- [yt-dlp](https://github.com/yt-dlp/yt-dlp) (Unlicense): downloads the backup
  themes from [YouTube](https://www.youtube.com/), using Jellyfin's own
  [FFmpeg](https://ffmpeg.org/).
- Series are matched by [TheTVDB](https://thetvdb.com/) and
  [TMDB](https://www.themoviedb.org/) ids already stored by Jellyfin. This product
  uses TMDB and TheTVDB ids but is not endorsed or certified by them.
- The themes themselves belong to their respective rights holders. This plugin
  only fetches them for personal use on your own server.

These are separate projects under their own terms. Theme Songs is not affiliated
with or endorsed by Jellyfin, Plex, LizardByte, yt-dlp, YouTube, TMDB or TheTVDB.
