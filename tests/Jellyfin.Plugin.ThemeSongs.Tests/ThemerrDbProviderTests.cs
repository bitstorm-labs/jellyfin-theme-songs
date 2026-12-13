using System.Net;
using System.Runtime.InteropServices;
using System.Text;

namespace Jellyfin.Plugin.ThemeSongs.Tests;

public class ThemerrDbProviderTests
{
    private sealed class StubHandler(HttpStatusCode code, string body) : HttpMessageHandler
    {
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }

    private sealed class RecordingDownloader(ThemeFetchResult result) : IAudioDownloader
    {
        public List<string> VideoIds { get; } = [];

        public Task<ThemeFetchResult> DownloadAsync(string videoId, CancellationToken ct)
        {
            VideoIds.Add(videoId);
            return Task.FromResult(result);
        }
    }

    private static readonly ThemeFetchResult Found = ThemeFetchResult.Found(new byte[] { 1 });

    private static (ThemerrDbProvider p, StubHandler h, RecordingDownloader d) Make(HttpStatusCode code, string body, ThemeFetchResult? dl = null)
    {
        var h = new StubHandler(code, body);
        var d = new RecordingDownloader(dl ?? Found);
        return (new ThemerrDbProvider(new HttpClient(h), d), h, d);
    }

    [Fact]
    public async Task DownloadsTheLinkedVideoById()
    {
        var (p, h, d) = Make(HttpStatusCode.OK, """{"name":"Game of Thrones","youtube_theme_url":"https://www.youtube.com/watch?v=uXZd_W5B7N0"}""");
        var r = await p.FetchAsync(new ThemeIds("121361", "1399"), default);
        Assert.Equal(ThemeFetchStatus.Found, r.Status);
        Assert.Equal("https://raw.githubusercontent.com/LizardByte/ThemerrDB/gh-pages/tv_shows/themoviedb/1399.json", Assert.Single(h.Requests).ToString());
        Assert.Equal("uXZd_W5B7N0", Assert.Single(d.VideoIds));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12/../34")]
    public async Task NoUsableTmdbIdIsNotFoundWithoutARequest(string? tmdb)
    {
        var (p, h, _) = Make(HttpStatusCode.OK, "{}");
        Assert.Equal(ThemeFetchStatus.NotFound, (await p.FetchAsync(new ThemeIds("1", tmdb), default)).Status);
        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task ShowMissingFromThemerrDbIsNotFound()
    {
        var (p, _, d) = Make(HttpStatusCode.NotFound, "<html>404</html>");
        Assert.Equal(ThemeFetchStatus.NotFound, (await p.FetchAsync(new ThemeIds("1", "2"), default)).Status);
        Assert.Empty(d.VideoIds);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.OK, "not json {")]
    public async Task BrokenThemerrDbIsTransient(HttpStatusCode code, string body)
    {
        var (p, _, _) = Make(code, body);
        Assert.Equal(ThemeFetchStatus.Transient, (await p.FetchAsync(new ThemeIds("1", "2"), default)).Status);
    }

    [Theory]
    [InlineData("""{"name":"x"}""")]
    [InlineData("""{"youtube_theme_url":null}""")]
    [InlineData("""{"youtube_theme_url":"https://vimeo.com/123"}""")]
    [InlineData("""{"youtube_theme_url":"https://www.youtube.com/watch?v=abc; rm -rf /"}""")]
    [InlineData("[]")]
    public async Task EntryWithoutAPlainYouTubeLinkIsNotFound(string body)
    {
        var (p, _, d) = Make(HttpStatusCode.OK, body);
        Assert.Equal(ThemeFetchStatus.NotFound, (await p.FetchAsync(new ThemeIds("1", "2"), default)).Status);
        Assert.Empty(d.VideoIds);
    }

    [Theory]
    [InlineData("https://www.youtube.com/watch?v=uXZd_W5B7N0", "uXZd_W5B7N0")]
    [InlineData("https://youtube.com/watch?feature=share&v=uXZd_W5B7N0&t=3", "uXZd_W5B7N0")]
    [InlineData("https://youtu.be/uXZd_W5B7N0", "uXZd_W5B7N0")]
    [InlineData("http://m.youtube.com/watch?v=a-B_c1234567", null)]
    [InlineData("https://evil.example/watch?v=uXZd_W5B7N0", null)]
    [InlineData("https://www.youtube.com/watch?v=uXZd_W5B7N0X", null)]
    public void VideoIdOnlyAcceptsPlainYouTubeLinks(string url, string? expected)
        => Assert.Equal(expected, ThemerrDbProvider.VideoId(url));

    [Fact]
    public async Task DownloaderVerdictIsPassedThrough()
    {
        var (p, _, _) = Make(HttpStatusCode.OK, """{"youtube_theme_url":"https://youtu.be/uXZd_W5B7N0"}""", ThemeFetchResult.Transient("yt-dlp: 429"));
        Assert.Equal(ThemeFetchStatus.Transient, (await p.FetchAsync(new ThemeIds("1", "2"), default)).Status);
    }
}

public class YtDlpTests
{
    [Theory]
    [InlineData("LINUX", Architecture.X64, false, "yt-dlp_linux")]
    [InlineData("LINUX", Architecture.Arm64, false, "yt-dlp_linux_aarch64")]
    [InlineData("LINUX", Architecture.X64, true, "yt-dlp_musllinux")]
    [InlineData("LINUX", Architecture.Arm64, true, "yt-dlp_musllinux_aarch64")]
    [InlineData("LINUX", Architecture.Arm, false, null)]
    [InlineData("OSX", Architecture.Arm64, false, "yt-dlp_macos")]
    [InlineData("WINDOWS", Architecture.X64, false, "yt-dlp.exe")]
    [InlineData("WINDOWS", Architecture.Arm64, false, "yt-dlp_arm64.exe")]
    [InlineData("FREEBSD", Architecture.X64, false, null)]
    public void PicksTheReleaseAssetForThisMachine(string os, Architecture arch, bool musl, string? expected)
        => Assert.Equal(expected, YtDlpBinary.AssetFor(OSPlatform.Create(os), arch, musl));

    [Fact]
    public void ReadsTheChecksumForExactlyTheRightAsset()
    {
        var a = new string('a', 64);
        var b = new string('B', 64);
        var sums = $"{a}  yt-dlp_linux.zip\n{b}  yt-dlp_linux\n{a}  yt-dlp_linux_aarch64\n";
        Assert.Equal(new string('b', 64), YtDlpBinary.ExpectedSha256(sums, "yt-dlp_linux"));
        Assert.Null(YtDlpBinary.ExpectedSha256(sums, "yt-dlp_macos"));
    }

    [Fact]
    public void TheVideoUrlComesLastAfterTheOptionTerminator()
    {
        var args = YtDlpDownloader.Arguments("uXZd_W5B7N0", "/tmp/x", "/usr/lib/jellyfin-ffmpeg");
        Assert.Equal("--", args[^2]);
        Assert.Equal("https://www.youtube.com/watch?v=uXZd_W5B7N0", args[^1]);
        Assert.Contains("--ignore-config", args);
        Assert.Equal("/usr/lib/jellyfin-ffmpeg", args[args.ToList().IndexOf("--ffmpeg-location") + 1]);
        Assert.DoesNotContain("--ffmpeg-location", YtDlpDownloader.Arguments("uXZd_W5B7N0", "/tmp/x", null));
    }

    [Theory]
    [InlineData("ERROR: [youtube] abc: Video unavailable. This video has been removed by the uploader", ThemeFetchStatus.NotFound)]
    [InlineData("ERROR: [youtube] abc: Private video. Sign in if you've been granted access", ThemeFetchStatus.NotFound)]
    [InlineData("ERROR: unable to download video data: HTTP Error 403: Forbidden", ThemeFetchStatus.Transient)]
    [InlineData("ERROR: [youtube] abc: Sign in to confirm you're not a bot", ThemeFetchStatus.Transient)]
    [InlineData("ERROR: [youtube] abc: Video unavailable. This content isn't available, try again later.", ThemeFetchStatus.Transient)]
    [InlineData("ERROR: [youtube] abc: HTTP Error 429: Too Many Requests", ThemeFetchStatus.Transient)]
    public void FailedRunsAreClassifiedByMessage(string stderr, ThemeFetchStatus expected)
        => Assert.Equal(expected, YtDlpDownloader.Classify(1, stderr, "/nonexistent/theme.mp3").Status);

    [Fact]
    public void CleanExitWithoutAFileMeansTheVideoWasFilteredOut()
        => Assert.Equal(ThemeFetchStatus.NotFound, YtDlpDownloader.Classify(0, "", "/nonexistent/theme.mp3").Status);

    [Fact]
    public void ProducedFileIsValidated()
    {
        var dir = Directory.CreateTempSubdirectory("ytdlp-classify-").FullName;
        try
        {
            var path = Path.Combine(dir, "theme.mp3");
            File.WriteAllBytes(path, new byte[100]);
            Assert.Equal(ThemeFetchStatus.Transient, YtDlpDownloader.Classify(0, "", path).Status);
            var mp3 = new byte[40_000]; mp3[0] = (byte)'I'; mp3[1] = (byte)'D'; mp3[2] = (byte)'3';
            File.WriteAllBytes(path, mp3);
            Assert.Equal(ThemeFetchStatus.Found, YtDlpDownloader.Classify(0, "", path).Status);
        }
        finally { Directory.Delete(dir, true); }
    }
}
