using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.ThemeSongs;

public class PluginConfiguration : BasePluginConfiguration
{
    private int _retryAfterDays = DefaultRetryAfterDays;

    private const int DefaultRetryAfterDays = 7;

    /// <summary>Days to wait before retrying a show whose theme was not found.
    /// Clamped to at least 1: the config page's parseInt('') yields NaN, which serialises to
    /// null and deserialises into this int as 0, and 0 disables backoff entirely — every
    /// missing show would be re-requested against the free upstream every single night.
    /// The clamp lives here rather than only in the browser because the plugin configuration
    /// API can be called directly.</summary>
    public int RetryAfterDays
    {
        get => _retryAfterDays;
        set => _retryAfterDays = Math.Max(1, value);
    }

    /// <summary>Fetch a theme as soon as a new series is added.</summary>
    public bool EnableItemAddedHook { get; set; } = true;

    /// <summary>When Plex has no theme (or refuses the request), look the show up in ThemerrDB
    /// and download its theme from YouTube with yt-dlp. Off by default: it downloads and runs
    /// a third-party program and fetches audio from YouTube.</summary>
    public bool EnableYouTubeFallback { get; set; }

    /// <summary>Path to a yt-dlp the user maintains. Empty: the plugin downloads the official
    /// standalone build into its data folder and refreshes it weekly.</summary>
    public string YtDlpPath { get; set; } = string.Empty;

    /// <summary>Address of the user's own Plex Media Server, e.g. http://192.168.1.10:32400.
    /// With a token, themes are copied from it before any other source is asked.</summary>
    public string PlexServerUrl { get; set; } = string.Empty;

    /// <summary>X-Plex-Token for <see cref="PlexServerUrl"/>.</summary>
    public string PlexToken { get; set; } = string.Empty;
}
