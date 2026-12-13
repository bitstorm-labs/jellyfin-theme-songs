using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Turns a YouTube video id into theme bytes. The real one runs yt-dlp.</summary>
public interface IAudioDownloader
{
    Task<ThemeFetchResult> DownloadAsync(string videoId, CancellationToken ct);
}

/// <summary>Looks a show up in ThemerrDB (LizardByte's community list of theme videos, keyed by
/// TMDB id) and downloads the linked YouTube audio.</summary>
public sealed partial class ThemerrDbProvider(HttpClient client, IAudioDownloader downloader) : IThemeProvider
{
    /// <summary>The address ThemerrDB documents for third-party projects ("How to use the
    /// database in your own project"), rather than raw GitHub file URLs.</summary>
    private const string UrlTemplate =
        "https://themerr.lizardbyte.dev/ThemerrDB/tv_shows/themoviedb/{0}.json";

    public async Task<ThemeFetchResult> FetchAsync(ThemeIds ids, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(ids.Tmdb) || !ids.Tmdb.All(char.IsAsciiDigit))
            return ThemeFetchResult.NotFound("no TMDB id");

        var url = string.Format(CultureInfo.InvariantCulture, UrlTemplate, ids.Tmdb);
        using var response = await client.GetAsync(url, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return ThemeFetchResult.NotFound("show is not in ThemerrDB");
        if (!response.IsSuccessStatusCode)
            return ThemeFetchResult.Transient(string.Format(
                CultureInfo.InvariantCulture, "ThemerrDB returned HTTP {0:D}", response.StatusCode));

        string? themeUrl;
        try
        {
            using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
            themeUrl = doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("youtube_theme_url", out var u)
                && u.ValueKind == JsonValueKind.String
                    ? u.GetString()
                    : null;
        }
        catch (JsonException)
        {
            return ThemeFetchResult.Transient("ThemerrDB returned malformed JSON");
        }

        if (string.IsNullOrWhiteSpace(themeUrl))
            return ThemeFetchResult.NotFound("ThemerrDB has no theme video for this show");

        var videoId = VideoId(themeUrl);
        if (videoId is null)
            return ThemeFetchResult.NotFound("ThemerrDB link is not a YouTube video");

        return await downloader.DownloadAsync(videoId, ct).ConfigureAwait(false);
    }

    /// <summary>The 11-character video id, or null for anything that is not a plain YouTube
    /// video link. Only the id is passed on, so nothing from the database reaches yt-dlp's
    /// command line except those 11 characters.</summary>
    public static string? VideoId(string url)
    {
        var m = YouTubeUrl().Match(url.Trim());
        return m.Success ? m.Groups["id"].Value : null;
    }

    [GeneratedRegex(
        @"^https?://(?:(?:www|m|music)\.)?(?:youtube\.com/watch\?(?:[^#]*&)?v=|youtu\.be/)(?<id>[A-Za-z0-9_-]{11})(?:[&#?].*)?$")]
    private static partial Regex YouTubeUrl();
}
