using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs;

public class ThemeDownloadService(
    ILibraryManager libraryManager,
    IProviderManager providerManager,
    IThemeProvider themeProvider,
    AttemptStore attempts,
    IFileSystem fileSystem,
    ILogger<ThemeDownloadService> logger)
{
    private static readonly TimeSpan Throttle = TimeSpan.FromSeconds(1);

    /// <summary>The wait between upstream requests. Production leaves this as
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>; the tests substitute a recorder so
    /// they can assert the pacing — how many waits happen, how long each one is, and which
    /// outcomes pay for one — without actually sleeping through 305 of them. The default is the
    /// real delay, so nothing about the shipped behaviour depends on a test having set it.</summary>
    internal Func<TimeSpan, CancellationToken, Task> DelayAsync { get; init; } = Task.Delay;

    /// <summary>One instance is constructed per run (nightly sweep or single item-added
    /// series), so this gives "log the write failure once per run, not once per item" without
    /// the two trigger paths having to agree on it separately.</summary>
    private bool _writeFailureLogged;

    /// <summary>How many lookups in a row may fail without an answer before the sweep gives up
    /// for the night. A source that refuses everyone (issue #22: a Cloudflare 403 on every
    /// request) would otherwise be asked once per series, each paying the throttle and logging a
    /// warning, to learn nothing the first few did not already say.</summary>
    public const int ConsecutiveUnavailableLimit = 5;

    /// <summary>Reason from the most recent unavailable lookup, for the stop message.</summary>
    private string? _lastUnavailableReason;

    public async Task<int> RunAsync(IProgress<double>? progress, CancellationToken ct)
    {
        await attempts.LoadAsync(ct).ConfigureAwait(false);

        var series = libraryManager.GetItemList(new InternalItemsQuery
        {
            IncludeItemTypes = [BaseItemKind.Series],
            Recursive = true
        }).OfType<Series>().ToList();

        var written = 0;
        var unavailableStreak = 0;

        try
        {
            for (var i = 0; i < series.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Report(i * 100.0 / series.Count);

                Outcome result;
                try
                {
                    result = await TryOneAsync(series[i], ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // Real cancellation of THIS run must still stop the sweep. Without the
                    // filter, a TaskCanceledException from an HttpClient timeout (which derives
                    // from OperationCanceledException) would be misclassified as cancellation
                    // and abort the run instead of falling through to the catch below.
                    throw;
                }
                catch (Exception ex)
                {
                    // One sick series (e.g. a refresh failure on locked/corrupt metadata,
                    // or an HttpClient timeout) must not take down the rest of the sweep.
                    logger.LogWarning(ex, "Unexpected error processing {Series}", series[i].Name);
                    continue;
                }

                if (result == Outcome.Written) written++;
                if (result == Outcome.Unavailable)
                {
                    if (++unavailableStreak >= ConsecutiveUnavailableLimit)
                    {
                        logger.LogWarning(
                            "The theme source failed {Count} lookups in a row (last: {Reason}). Stopping this run; the remaining series will be tried on the next run.{Hint}",
                            unavailableStreak, _lastUnavailableReason,
                            ThemeSongsPlugin.Instance?.Configuration.EnableYouTubeFallback == true
                                ? string.Empty
                                : " If tvthemes.plexapp.com keeps refusing requests, turn on the YouTube backup (ThemerrDB) in the plugin settings.");
                        break;
                    }
                }
                else if (result != Outcome.Skipped)
                {
                    unavailableStreak = 0;
                }

                if (i < series.Count - 1 && result != Outcome.Skipped) await DelayAsync(Throttle, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            // Save even if the run was cancelled or a series threw past the catch above,
            // so recorded failures aren't lost and the backoff is honoured next run.
            // Use CancellationToken.None: if ct is already cancelled, the save must still succeed.
            // Guarded because an exception out of a finally block *replaces* whatever was
            // propagating — a disk-full here would masquerade as the cause of a clean shutdown.
            try
            {
                await attempts.SaveAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not persist attempt history; backoff may be re-tried next run.");
            }
        }

        progress?.Report(100);
        logger.LogInformation("Theme sweep complete: {Written} themes written.", written);
        return written;
    }

    /// <summary>Runs a single series through the same fetch/write/refresh pipeline as the nightly
    /// sweep. Returns the full outcome rather than a bool: callers need
    /// <c>!= <see cref="Outcome.Skipped"/></c> to decide whether to pay the upstream throttle
    /// (a series that was skipped - no TVDB id, theme already present, inside the backoff
    /// window - made no request and must not pay one), but they also need to be able to see
    /// <see cref="Outcome.Unwritable"/>, which collapsing to a bool discards entirely.</summary>
    public async Task<Outcome> RunForSeriesAsync(Series series, CancellationToken ct)
        => await TryOneAsync(series, ct).ConfigureAwait(false);

    /// <summary><see cref="Fetched"/>: the upstream answered (no theme). <see cref="Unavailable"/>:
    /// a request was made but the upstream could not answer; nothing is recorded.</summary>
    public enum Outcome { Skipped, Written, Fetched, Unwritable, Unavailable }

    private async Task<Outcome> TryOneAsync(Series series, CancellationToken ct)
    {
        var tvdbId = series.GetProviderId(MetadataProvider.Tvdb);
        // No TVDB id is normal (e.g. YouTube channel "series") — not an error.
        if (string.IsNullOrEmpty(tvdbId) || string.IsNullOrEmpty(series.Path)) return Outcome.Skipped;

        var dest = Path.Combine(series.Path, "theme.mp3");
        if (File.Exists(dest)) return Outcome.Skipped;

        var config = ThemeSongsPlugin.Instance?.Configuration ?? new PluginConfiguration();
        // Belt and braces alongside the clamp in PluginConfiguration: a 0 here disables backoff.
        var retryAfterDays = Math.Max(1, config.RetryAfterDays);
        if (!attempts.ShouldTry(tvdbId, retryAfterDays, DateTimeOffset.UtcNow)) return Outcome.Skipped;

        ThemeFetchResult fetch;
        try
        {
            var ids = new ThemeIds(tvdbId, series.GetProviderId(MetadataProvider.Tmdb));
            fetch = await themeProvider.FetchAsync(ids, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            // Transient: do NOT record a failure, so it retries on the next run.
            logger.LogWarning(ex, "Theme fetch failed for {Series}", series.Name);
            _lastUnavailableReason = ex.Message;
            return Outcome.Unavailable;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            // An HttpClient timeout, not this run being cancelled. Same as any other failure to
            // answer: not recorded, and it counts toward the stop-after-a-streak rule.
            logger.LogWarning(ex, "Theme lookup for {Series} timed out; will retry on the next run.", series.Name);
            _lastUnavailableReason = "request timed out";
            return Outcome.Unavailable;
        }

        if (fetch.Status == ThemeFetchStatus.NotFound)
        {
            // The only case that earns a backoff. Information, not Debug: Jellyfin does not emit
            // Debug at its default level, and "why did nothing happen?" is the question a user
            // actually has when the plugin appears idle.
            attempts.RecordFailure(tvdbId, DateTimeOffset.UtcNow);
            logger.LogInformation(
                "No theme available for {Series} (tvdb {Tvdb}): {Reason}. Will not ask again for {Days} day(s).",
                series.Name, tvdbId, fetch.Reason, retryAfterDays);
            return Outcome.Fetched;
        }

        if (fetch.Status == ThemeFetchStatus.Transient)
        {
            // Deliberately NOT recorded. A bad hour upstream must not mark the whole library
            // themeless for the length of the backoff window.
            logger.LogWarning(
                "Theme lookup for {Series} (tvdb {Tvdb}) did not succeed: {Reason}. Not recording a failure; will retry on the next run.",
                series.Name, tvdbId, fetch.Reason);
            _lastUnavailableReason = fetch.Reason;
            return Outcome.Unavailable;
        }

        var body = fetch.Body!;

        try
        {
            await ThemeFile.WriteAtomicAsync(dest, body, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            if (!_writeFailureLogged)
            {
                // Once per run, not per item: 305 identical errors buries the one that matters.
                // The exception and the path are the whole point - "library is not writable" is
                // actively misleading for a full disk or a refused overwrite.
                _writeFailureLogged = true;
                logger.LogError(
                    ex,
                    "Cannot write theme for {Series} to {Path}; no further write errors will be logged this run.",
                    series.Name, dest);
            }

            return Outcome.Unwritable;
        }

        // Jellyfin does not expose ThemeMedia until the item is refreshed — verified.
        await providerManager.RefreshSingleItem(
            series,
            new MetadataRefreshOptions(new DirectoryService(fileSystem)),
            ct).ConfigureAwait(false);

        logger.LogInformation("Saved theme for {Series}", series.Name);
        return Outcome.Written;
    }
}
