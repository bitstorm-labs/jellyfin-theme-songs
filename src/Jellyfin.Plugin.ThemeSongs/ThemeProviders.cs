using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Builds the source chain for one run from the current settings, so the nightly
/// sweep and the item-added hook cannot disagree about where themes come from.</summary>
public static class ThemeProviders
{
    /// <summary>A short description of which sources are switched on, stored with the attempt
    /// history so turning a source on (or off) makes every show eligible again.</summary>
    public static string Signature()
    {
        var config = ThemeSongsPlugin.Instance?.Configuration ?? new PluginConfiguration();
        var parts = new List<string>();
        if (PlexServerThemeProvider.IsUsableUrl(config.PlexServerUrl) && !string.IsNullOrWhiteSpace(config.PlexToken))
            parts.Add("plex-server:" + config.PlexServerUrl.Trim().TrimEnd('/').ToLowerInvariant());
        parts.Add("tvthemes");
        if (config.EnableYouTubeFallback) parts.Add("themerrdb");
        return string.Join('+', parts);
    }

    /// <param name="themeClient">The capped, short-timeout client for theme and ThemerrDB lookups.</param>
    /// <param name="binaryClient">The client for fetching yt-dlp itself (see <see cref="YtDlpBinary.CreateClient"/>).</param>
    /// <param name="ffmpegPath">Jellyfin's own ffmpeg, which yt-dlp needs to make the MP3.</param>
    public static IThemeProvider Create(
        HttpClient themeClient, HttpClient binaryClient, string? ffmpegPath, ILoggerFactory loggerFactory)
    {
        var plugin = ThemeSongsPlugin.Instance;
        var config = plugin?.Configuration ?? new PluginConfiguration();

        // Sources in order of preference: the user's own Plex server, Plex's public theme host,
        // then the YouTube backup.
        IThemeProvider chain = new PlexThemeProvider(themeClient);
        var chainName = "Plex";
        if (config.EnableYouTubeFallback && plugin is not null)
        {
            Func<CancellationToken, Task<string>> resolve;
            if (!string.IsNullOrWhiteSpace(config.YtDlpPath))
            {
                var custom = config.YtDlpPath.Trim();
                resolve = _ => Task.FromResult(custom);
            }
            else
            {
                var binary = new YtDlpBinary(
                    binaryClient, Path.Combine(plugin.DataFolderPath, "yt-dlp"), loggerFactory.CreateLogger<YtDlpBinary>());
                resolve = binary.EnsureAsync;
            }

            var ffmpeg = string.IsNullOrEmpty(ffmpegPath) ? null : Path.GetDirectoryName(ffmpegPath);
            var themerr = new ThemerrDbProvider(themeClient, new YtDlpDownloader(resolve, ffmpeg));
            chain = new FallbackThemeProvider(chain, themerr, "Plex", "ThemerrDB");
            chainName = "other sources";
        }

        if (PlexServerThemeProvider.IsUsableUrl(config.PlexServerUrl) && !string.IsNullOrWhiteSpace(config.PlexToken))
        {
            var own = new PlexServerThemeProvider(
                PlexServerThemeProvider.SharedClient, config.PlexServerUrl, config.PlexToken.Trim(), loggerFactory.CreateLogger<PlexServerThemeProvider>());
            chain = new FallbackThemeProvider(own, chain, "your Plex server", chainName);
        }

        return chain;
    }
}
