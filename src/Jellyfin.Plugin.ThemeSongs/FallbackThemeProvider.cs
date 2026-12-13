namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Asks the primary source first and the fallback only when the primary has no theme.
/// One instance lives for one run (a sweep or a single added series).</summary>
/// <remarks>When the fallback answers, its verdict wins: a definite "no theme" from ThemerrDB is
/// recorded even if Plex was unreachable. Otherwise a Plex that refuses everything (issue #22)
/// would make every show transient forever and the sweep's failure streak would stop it before
/// it reached the shows ThemerrDB does have.</remarks>
public sealed class FallbackThemeProvider(
    IThemeProvider primary, IThemeProvider fallback, string primaryName = "Plex", string fallbackName = "ThemerrDB") : IThemeProvider
{
    /// <summary>After this many primary failures in a row, stop asking the primary for the rest
    /// of the run. A blocked source answers instantly but still costs a request per show.</summary>
    public const int PrimaryGiveUpAfter = 5;

    private int _primaryStreak;

    public bool PrimaryGivenUp => _primaryStreak >= PrimaryGiveUpAfter;

    public async Task<ThemeFetchResult> FetchAsync(ThemeIds ids, CancellationToken ct)
    {
        ThemeFetchResult? first = null;
        if (!PrimaryGivenUp)
        {
            first = await Guarded(primary, ids, ct).ConfigureAwait(false);
            if (first.Status == ThemeFetchStatus.Found) return first;
            _primaryStreak = first.Status == ThemeFetchStatus.Transient ? _primaryStreak + 1 : 0;
        }

        var second = await Guarded(fallback, ids, ct).ConfigureAwait(false);
        if (second.Status == ThemeFetchStatus.Found) return second;

        var reason = first is null
            ? $"{fallbackName}: {second.Reason} ({primaryName} skipped after {PrimaryGiveUpAfter} failures in a row)"
            : $"{primaryName}: {first.Reason}; {fallbackName}: {second.Reason}";
        return second.Status == ThemeFetchStatus.NotFound
            ? ThemeFetchResult.NotFound(reason)
            : ThemeFetchResult.Transient(reason);
    }

    /// <summary>A source that times out or drops the connection throws rather than returning a
    /// status. That is the same "could not answer" as a 403, and must not stop the other source
    /// from being asked or keep the give-up count from moving.</summary>
    private static async Task<ThemeFetchResult> Guarded(IThemeProvider source, ThemeIds ids, CancellationToken ct)
    {
        try
        {
            return await source.FetchAsync(ids, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            return ThemeFetchResult.Transient(ex.Message);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ThemeFetchResult.Transient("request timed out");
        }
    }
}
