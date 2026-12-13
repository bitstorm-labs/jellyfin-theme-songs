using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Builds the source chain for one run from the current settings, so the nightly
/// sweep and the item-added hook cannot disagree about where themes come from.</summary>
public static class ThemeProviders
{
    /// <param name="themeClient">The capped, short-timeout client for theme and ThemerrDB lookups.</param>
    /// <param name="binaryClient">The client for fetching yt-dlp itself (see <see cref="YtDlpBinary.CreateClient"/>).</param>
    /// <param name="ffmpegPath">Jellyfin's own ffmpeg, which yt-dlp needs to make the MP3.</param>
    public static IThemeProvider Create(
        HttpClient themeClient, HttpClient binaryClient, string? ffmpegPath, ILoggerFactory loggerFactory)
    {
        var plex = new PlexThemeProvider(themeClient);
        var plugin = ThemeSongsPlugin.Instance;
        var config = plugin?.Configuration ?? new PluginConfiguration();
        if (!config.EnableYouTubeFallback || plugin is null) return plex;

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
        return new FallbackThemeProvider(plex, themerr);
    }
}
