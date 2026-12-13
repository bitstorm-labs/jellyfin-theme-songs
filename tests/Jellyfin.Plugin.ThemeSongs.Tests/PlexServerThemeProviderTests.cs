using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs.Tests;

public class PlexServerThemeProviderTests
{
    private const string Token = "secret-token";

    private static byte[] Mp3() { var b = new byte[40_000]; b[0] = (byte)'I'; b[1] = (byte)'D'; b[2] = (byte)'3'; return b; }

    /// <summary>A tiny fake Plex Media Server: one movie section, one show section.</summary>
    private sealed class FakePlex : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];
        public HttpStatusCode SectionsStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode ThemeStatus { get; set; } = HttpStatusCode.OK;
        public HttpStatusCode? Everything { get; set; }
        public List<string> Shows { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            if (Everything is { } forced)
            {
                var r = new HttpResponseMessage(forced);
                r.Headers.Location = new Uri("http://evil.example/steal");
                return Task.FromResult(r);
            }

            var path = request.RequestUri!.AbsolutePath;
            var query = request.RequestUri.Query;
            if (path == "/library/sections")
                return Json(SectionsStatus, """{"MediaContainer":{"Directory":[{"key":"1","type":"movie"},{"key":"2","type":"show"}]}}""");
            if (path == "/library/sections/1/all")
                throw new InvalidOperationException("movie sections must not be read");
            if (path == "/library/sections/2/all")
            {
                var start = int.Parse(System.Web.HttpUtility.ParseQueryString(query)["X-Plex-Container-Start"]!, System.Globalization.CultureInfo.InvariantCulture);
                var page = Shows.Skip(start).Take(PlexServerThemeProvider.PageSize);
                return Json(HttpStatusCode.OK, "{\"MediaContainer\":{\"totalSize\":" + Shows.Count + ",\"Metadata\":[" + string.Join(",", page) + "]}}");
            }

            if (path.Contains("/theme/", StringComparison.Ordinal))
            {
                var content = new ByteArrayContent(Mp3());
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/mpeg3");
                return Task.FromResult(new HttpResponseMessage(ThemeStatus) { Content = content });
            }

            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }

        private static Task<HttpResponseMessage> Json(HttpStatusCode code, string body)
            => Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
    }

    private static string Show(int n, string? theme, params string[] guids)
        => "{\"title\":\"Show " + n + "\"" + (theme is null ? "" : ",\"theme\":\"" + theme + "\"")
           + ",\"Guid\":[" + string.Join(",", guids.Select(g => "{\"id\":\"" + g + "\"}")) + "]}";

    private static (PlexServerThemeProvider p, FakePlex plex, RecordingLogger<PlexServerThemeProvider> log) Make(params string[] shows)
    {
        var plex = new FakePlex();
        plex.Shows.AddRange(shows);
        var log = new RecordingLogger<PlexServerThemeProvider>();
        return (new PlexServerThemeProvider(new HttpClient(plex), "http://plex.local:32400/", Token, log), plex, log);
    }

    [Fact]
    public async Task CopiesTheThemeMatchedByTvdbId()
    {
        var (p, plex, _) = Make(Show(1, "/library/metadata/17/theme/99", "imdb://tt1", "tmdb://48866", "tvdb://268592"));
        var r = await p.FetchAsync(new ThemeIds("268592", null), default);
        Assert.Equal(ThemeFetchStatus.Found, r.Status);
        Assert.Equal("http://plex.local:32400/library/metadata/17/theme/99", plex.Requests[^1].RequestUri!.ToString());
    }

    [Fact]
    public async Task FallsBackToTheTmdbId()
    {
        var (p, _, _) = Make(Show(1, "/library/metadata/17/theme/99", "tmdb://48866"));
        Assert.Equal(ThemeFetchStatus.Found, (await p.FetchAsync(new ThemeIds("000", "48866"), default)).Status);
    }

    [Fact]
    public async Task ShowWithoutAThemeOrNotInPlexIsNotFound()
    {
        var (p, _, _) = Make(Show(1, null, "tvdb://5"));
        Assert.Equal(ThemeFetchStatus.NotFound, (await p.FetchAsync(new ThemeIds("5", null), default)).Status);
        Assert.Equal(ThemeFetchStatus.NotFound, (await p.FetchAsync(new ThemeIds("6", "7"), default)).Status);
    }

    /// <summary>The library is read once per run, not once per series.</summary>
    [Fact]
    public async Task TheLibraryIsReadOncePerRun()
    {
        var (p, plex, _) = Make(Show(1, "/library/metadata/1/theme/1", "tvdb://1"), Show(2, "/library/metadata/2/theme/2", "tvdb://2"));
        for (var i = 0; i < 5; i++) await p.FetchAsync(new ThemeIds("1", null), default);
        await p.FetchAsync(new ThemeIds("2", null), default);
        Assert.Single(plex.Requests, r => r.RequestUri!.AbsolutePath == "/library/sections");
    }

    [Fact]
    public async Task LargeLibrariesAreReadInPages()
    {
        var shows = Enumerable.Range(0, PlexServerThemeProvider.PageSize + 20)
            .Select(i => Show(i, $"/library/metadata/{i}/theme/1", $"tvdb://{i}")).ToArray();
        var (p, plex, _) = Make(shows);
        var last = (PlexServerThemeProvider.PageSize + 19).ToString(System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(ThemeFetchStatus.Found, (await p.FetchAsync(new ThemeIds(last, null), default)).Status);
        Assert.Equal(2, plex.Requests.Count(r => r.RequestUri!.AbsolutePath == "/library/sections/2/all"));
    }

    /// <summary>A bad token is a settings problem, not a fact about any show: transient (no
    /// backoff), said once in the log, and the library is not asked again for every series.</summary>
    [Fact]
    public async Task ARejectedTokenIsTransientAndLoggedOnce()
    {
        var (p, plex, log) = Make();
        plex.SectionsStatus = HttpStatusCode.Unauthorized;
        for (var i = 0; i < 3; i++)
        {
            var r = await p.FetchAsync(new ThemeIds("1", null), default);
            Assert.Equal(ThemeFetchStatus.Transient, r.Status);
            Assert.Contains("token", r.Reason, StringComparison.Ordinal);
        }

        Assert.Single(plex.Requests);
        Assert.Single(log.AtLevel(LogLevel.Warning));
    }

    [Fact]
    public async Task TheTokenIsSentAsAHeaderAndNeverInAUrl()
    {
        var (p, plex, log) = Make(Show(1, "/library/metadata/1/theme/1", "tvdb://1"));
        await p.FetchAsync(new ThemeIds("1", null), default);
        Assert.All(plex.Requests, r =>
        {
            Assert.DoesNotContain(Token, r.RequestUri!.ToString(), StringComparison.Ordinal);
            Assert.Equal(Token, r.Headers.GetValues("X-Plex-Token").Single());
        });
        Assert.DoesNotContain(log.Entries, e => e.Message.Contains(Token, StringComparison.Ordinal));
    }

    [Fact]
    public async Task AThemeThatVanishedIsNotFoundAndAServerErrorIsTransient()
    {
        var (p, plex, _) = Make(Show(1, "/library/metadata/1/theme/1", "tvdb://1"));
        plex.ThemeStatus = HttpStatusCode.NotFound;
        Assert.Equal(ThemeFetchStatus.NotFound, (await p.FetchAsync(new ThemeIds("1", null), default)).Status);
        plex.ThemeStatus = HttpStatusCode.InternalServerError;
        Assert.Equal(ThemeFetchStatus.Transient, (await p.FetchAsync(new ThemeIds("1", null), default)).Status);
    }

    [Theory]
    [InlineData("http://192.168.1.10:32400", true)]
    [InlineData("https://plex.example.com", true)]
    [InlineData("192.168.1.10:32400", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyHttpUrlsAreUsable(string? url, bool ok) => Assert.Equal(ok, PlexServerThemeProvider.IsUsableUrl(url));

    /// <summary>Security review: .NET keeps custom headers across redirects, so following one
    /// would send the token to another host. The production client must not follow them.</summary>
    [Fact]
    public void TheProductionClientDoesNotFollowRedirects()
    {
        using var handler = PlexServerThemeProvider.CreateHandler();
        Assert.False(handler.AllowAutoRedirect);
    }

    [Fact]
    public async Task ARedirectIsReportedNotFollowed()
    {
        var (p, plex, _) = Make();
        plex.Everything = HttpStatusCode.Found;
        var r = await p.FetchAsync(new ThemeIds("1", null), default);
        Assert.Equal(ThemeFetchStatus.Transient, r.Status);
        Assert.Contains("redirects are not followed", r.Reason, StringComparison.Ordinal);
        Assert.Single(plex.Requests);
    }
}
