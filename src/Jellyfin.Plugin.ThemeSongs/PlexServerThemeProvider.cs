using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Copies themes from the user's own Plex Media Server. Plex servers still receive
/// themes from Plex even though the public tvthemes host refuses everyone else (issue #22), so
/// for people who run both, this is the best source there is: their server, their account.</summary>
/// <remarks>The show list is read once per run (one instance per run) and matched by TVDB id,
/// then TMDB id, from Plex's own guids. The token travels only in the X-Plex-Token header, never
/// in a URL, so it cannot end up in a log line.</remarks>
public sealed class PlexServerThemeProvider(HttpClient client, string serverUrl, string token, ILogger logger) : IThemeProvider
{
    internal const int PageSize = 500;

    /// <summary>Shared for the process: HttpClient is meant to be reused, and this one must not
    /// follow redirects. .NET drops Authorization on a redirect but not custom headers, so a
    /// followed redirect would hand the X-Plex-Token to whatever host the redirect names.</summary>
    internal static readonly HttpClient SharedClient = CreateClient();

    internal static HttpClientHandler CreateHandler() => new() { AllowAutoRedirect = false };

    private static HttpClient CreateClient()
    {
        var http = new HttpClient(CreateHandler())
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 16L * 1024 * 1024
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(PlexThemeProvider.UserAgent);
        return http;
    }

    private readonly string _base = serverUrl.Trim().TrimEnd('/');
    private Task<ShowIndex>? _index;

    internal sealed record ShowIndex(Dictionary<string, string> ByTvdb, Dictionary<string, string> ByTmdb, string? Error);

    /// <summary>True for an absolute http(s) URL, so a typo in settings is caught before any
    /// request is built from it.</summary>
    public static bool IsUsableUrl(string? url)
        => Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps);

    public async Task<ThemeFetchResult> FetchAsync(ThemeIds ids, CancellationToken ct)
    {
        var index = await (_index ??= LoadIndexAsync(ct)).ConfigureAwait(false);
        if (index.Error is not null) return ThemeFetchResult.Transient(index.Error);

        string? path = null;
        if (!index.ByTvdb.TryGetValue(ids.Tvdb, out path) && ids.Tmdb is not null)
            index.ByTmdb.TryGetValue(ids.Tmdb, out path);
        if (path is null) return ThemeFetchResult.NotFound("not in your Plex library, or Plex has no theme for it");

        using var request = Request(path);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return ThemeFetchResult.NotFound("your Plex server no longer has this theme");
        if (!response.IsSuccessStatusCode)
            return ThemeFetchResult.Transient(string.Format(
                CultureInfo.InvariantCulture, "your Plex server returned HTTP {0:D}{1}", response.StatusCode,
                (int)response.StatusCode is >= 300 and < 400 ? " (redirects are not followed; check the server address)" : ""));

        var body = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        return ThemeFile.IsValidMp3(body, response.Content.Headers.ContentType?.MediaType)
            ? ThemeFetchResult.Found(body)
            : ThemeFetchResult.Transient("your Plex server's theme is not a valid MP3");
    }

    private HttpRequestMessage Request(string pathAndQuery)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, _base + pathAndQuery);
        request.Headers.Add("X-Plex-Token", token);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    private async Task<ShowIndex> LoadIndexAsync(CancellationToken ct)
    {
        var byTvdb = new Dictionary<string, string>(StringComparer.Ordinal);
        var byTmdb = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var sections = await GetJsonAsync("/library/sections", ct).ConfigureAwait(false);
            if (sections.Error is not null) return Failed(sections.Error);

            foreach (var dir in Items(sections.Root, "Directory"))
            {
                if (Str(dir, "type") != "show" || Str(dir, "key") is not { } key) continue;
                for (var start = 0; ; start += PageSize)
                {
                    var page = await GetJsonAsync(string.Format(
                        CultureInfo.InvariantCulture,
                        "/library/sections/{0}/all?type=2&includeGuids=1&X-Plex-Container-Start={1}&X-Plex-Container-Size={2}",
                        Uri.EscapeDataString(key), start, PageSize), ct).ConfigureAwait(false);
                    if (page.Error is not null) return Failed(page.Error);

                    var shows = Items(page.Root, "Metadata").ToList();
                    foreach (var show in shows)
                    {
                        if (Str(show, "theme") is not { } theme || !theme.StartsWith('/')) continue;
                        foreach (var guid in Items(show, "Guid"))
                        {
                            var id = Str(guid, "id");
                            if (id?.StartsWith("tvdb://", StringComparison.Ordinal) == true) byTvdb.TryAdd(id[7..], theme);
                            else if (id?.StartsWith("tmdb://", StringComparison.Ordinal) == true) byTmdb.TryAdd(id[7..], theme);
                        }
                    }

                    var total = page.Root.TryGetProperty("totalSize", out var t) && t.TryGetInt32(out var n) ? n : 0;
                    if (shows.Count < PageSize || start + PageSize >= total) break;
                }
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return Failed("could not read your Plex library: " + ex.Message);
        }

        logger.LogInformation("Your Plex server has themes for {Count} shows.", byTvdb.Count);
        return new ShowIndex(byTvdb, byTmdb, null);
    }

    private ShowIndex Failed(string error)
    {
        // Logged once per run here; each series then reports it as transient.
        logger.LogWarning("Plex server source unavailable this run: {Error}", error);
        return new ShowIndex([], [], error);
    }

    private async Task<(JsonElement Root, string? Error)> GetJsonAsync(string pathAndQuery, CancellationToken ct)
    {
        using var request = Request(pathAndQuery);
        using var response = await client.SendAsync(request, ct).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            return (default, "your Plex server rejected the token (check it in the plugin settings)");
        if (!response.IsSuccessStatusCode)
            return (default, string.Format(
                CultureInfo.InvariantCulture, "your Plex server returned HTTP {0:D}{1}", response.StatusCode,
                (int)response.StatusCode is >= 300 and < 400 ? " (redirects are not followed; check the server address)" : ""));

        using var doc = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false));
        var root = doc.RootElement.TryGetProperty("MediaContainer", out var mc) ? mc : doc.RootElement;
        return (root.Clone(), null);
    }

    private static IEnumerable<JsonElement> Items(JsonElement parent, string name)
        => parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray()
            : [];

    private static string? Str(JsonElement e, string name)
        => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch { JsonValueKind.String => v.GetString(), JsonValueKind.Number => v.GetRawText(), _ => null }
            : null;
}
