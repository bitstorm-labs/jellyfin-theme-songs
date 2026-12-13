namespace Jellyfin.Plugin.ThemeSongs.Tests;

public class FallbackThemeProviderTests
{
    private static readonly ThemeIds Ids = new("121361", "1399");

    private static byte[] Mp3() { var b = new byte[40_000]; b[0] = (byte)'I'; b[1] = (byte)'D'; b[2] = (byte)'3'; return b; }

    private static (FallbackThemeProvider chain, FakeThemeProvider plex, FakeThemeProvider themerr) Chain(
        ThemeFetchResult plex, ThemeFetchResult themerr)
    {
        var p = new FakeThemeProvider(_ => plex);
        var t = new FakeThemeProvider(_ => themerr);
        return (new FallbackThemeProvider(p, t), p, t);
    }

    [Fact]
    public async Task PlexThemeIsUsedAndThemerrIsNotAsked()
    {
        var (chain, _, themerr) = Chain(ThemeFetchResult.Found(Mp3()), ThemeFetchResult.Found(Mp3()));
        Assert.Equal(ThemeFetchStatus.Found, (await chain.FetchAsync(Ids, default)).Status);
        Assert.Empty(themerr.Requested);
    }

    [Theory]
    [InlineData(ThemeFetchStatus.NotFound)]
    [InlineData(ThemeFetchStatus.Transient)]
    public async Task ThemerrFillsInWhenPlexHasNothing(ThemeFetchStatus plexStatus)
    {
        var plex = plexStatus == ThemeFetchStatus.NotFound ? ThemeFetchResult.NotFound("404") : ThemeFetchResult.Transient("HTTP 403");
        var (chain, _, themerr) = Chain(plex, ThemeFetchResult.Found(Mp3()));
        Assert.Equal(ThemeFetchStatus.Found, (await chain.FetchAsync(Ids, default)).Status);
        Assert.Equal("1399", Assert.Single(themerr.RequestedIds).Tmdb);
    }

    /// <summary>The reason the fallback's verdict wins: with Plex blocked (issue #22), a show
    /// missing from ThemerrDB must still earn a backoff, or every such show stays transient and
    /// the sweep's failure streak stops the run before it reaches the shows ThemerrDB has.</summary>
    [Fact]
    public async Task ThemerrNotFoundIsNotFoundEvenWhenPlexWasBlocked()
    {
        var (chain, _, _) = Chain(ThemeFetchResult.Transient("HTTP 403"), ThemeFetchResult.NotFound("not in ThemerrDB"));
        var r = await chain.FetchAsync(Ids, default);
        Assert.Equal(ThemeFetchStatus.NotFound, r.Status);
        Assert.Contains("HTTP 403", r.Reason, StringComparison.Ordinal);
        Assert.Contains("not in ThemerrDB", r.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ThemerrTransientStaysTransient()
    {
        var (chain, _, _) = Chain(ThemeFetchResult.NotFound("404"), ThemeFetchResult.Transient("yt-dlp: HTTP Error 429"));
        Assert.Equal(ThemeFetchStatus.Transient, (await chain.FetchAsync(Ids, default)).Status);
    }

    [Fact]
    public async Task ABlockedPlexStopsBeingAskedForTheRestOfTheRun()
    {
        var (chain, plex, themerr) = Chain(ThemeFetchResult.Transient("HTTP 403"), ThemeFetchResult.Found(Mp3()));
        for (var i = 0; i < FallbackThemeProvider.PrimaryGiveUpAfter + 10; i++) await chain.FetchAsync(Ids, default);
        Assert.Equal(FallbackThemeProvider.PrimaryGiveUpAfter, plex.Requested.Count);
        Assert.Equal(FallbackThemeProvider.PrimaryGiveUpAfter + 10, themerr.Requested.Count);
    }

    [Fact]
    public async Task APlexAnswerResetsTheGiveUpCount()
    {
        var n = 0;
        var plex = new FakeThemeProvider(_ => ++n % FallbackThemeProvider.PrimaryGiveUpAfter == 0
            ? ThemeFetchResult.NotFound("404")
            : ThemeFetchResult.Transient("HTTP 503"));
        var chain = new FallbackThemeProvider(plex, new FakeThemeProvider(_ => ThemeFetchResult.NotFound("x")));
        for (var i = 0; i < 30; i++) await chain.FetchAsync(Ids, default);
        Assert.Equal(30, plex.Requested.Count);
    }

    /// <summary>Review finding: a tarpitted or reset connection throws instead of returning
    /// 403. That must still reach ThemerrDB and count toward giving up on Plex.</summary>
    [Fact]
    public async Task APlexThatThrowsStillFallsBackAndCountsTowardGivingUp()
    {
        var calls = 0;
        var plex = new FakeThemeProvider(_ => ++calls % 2 == 0
            ? throw new HttpRequestException("connection reset")
            : throw new TaskCanceledException("timeout"));
        var themerr = new FakeThemeProvider(_ => ThemeFetchResult.Found(Mp3()));
        var chain = new FallbackThemeProvider(plex, themerr);
        for (var i = 0; i < FallbackThemeProvider.PrimaryGiveUpAfter + 3; i++)
            Assert.Equal(ThemeFetchStatus.Found, (await chain.FetchAsync(Ids, default)).Status);
        Assert.Equal(FallbackThemeProvider.PrimaryGiveUpAfter, plex.Requested.Count);
    }

    [Fact]
    public async Task RealCancellationStillPropagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var plex = new FakeThemeProvider(_ => throw new OperationCanceledException(cts.Token));
        var chain = new FallbackThemeProvider(plex, new FakeThemeProvider(_ => ThemeFetchResult.Found(Mp3())));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => chain.FetchAsync(Ids, cts.Token));
    }
}
