# Contributing

Thanks for helping. Bug reports, fixes and ideas are all welcome.

## A show is missing its theme

The plugin doesn't host any themes itself, so the fix usually isn't here:

- **With the YouTube backup on:** add or fix the show in
  [ThemerrDB](https://github.com/LizardByte/ThemerrDB#contributing). It's a
  community list, and once your submission is approved every Theme Songs user
  gets that theme on their next run (after the plugin's retry interval).
- **Plex (tvthemes.plexapp.com):** Plex runs it and there's no public way to
  submit themes.
- **Any show:** drop your own `theme.mp3` in the series folder. The plugin never
  overwrites an existing one.

## Reporting a bug

Open an [issue](https://github.com/bitstorm-labs/jellyfin-theme-songs/issues/new/choose)
with your plugin and Jellyfin versions, how Jellyfin is installed (Docker, Linux
package, Windows…), and the `Jellyfin.Plugin.ThemeSongs` lines from the Jellyfin
log. Please remove your server address and any API keys before posting.

## Code changes

1. Fork, branch, and keep the change focused on one thing.
2. Build and test with the .NET 9 SDK:
   ```bash
   dotnet test
   ```
3. Add a test that fails without your change. The tests describe *why* each rule
   exists; read the nearby ones before changing behaviour.
4. Open a pull request against `main` describing what changed and why. CI must
   pass.

House rules the code relies on:

- Never overwrite or delete a user's `theme.mp3`.
- Only a definite "no theme" may earn a retry backoff. Timeouts, 403s, 429s and
  anything unexpected are transient, so a bad night upstream never hides themes
  for a week.
- Be gentle with the free services: the throttle, the stop-after-5-failures rule,
  and an honest User-Agent stay.

By contributing you agree your contribution is licensed under the
[MIT License](LICENSE) and that you'll follow the [Code of Conduct](CODE_OF_CONDUCT.md).
