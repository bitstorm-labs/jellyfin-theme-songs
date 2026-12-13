using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Runs yt-dlp to fetch one video's audio as MP3, into a private temp folder.</summary>
public sealed class YtDlpDownloader(Func<CancellationToken, Task<string>> resolveYtDlp, string? ffmpegPath) : IAudioDownloader
{
    /// <summary>Theme videos are a minute or two. Anything longer is an extended or looped cut
    /// that nobody wants playing on a series page.</summary>
    internal const int MaxDurationSeconds = 600;

    private static readonly TimeSpan RunTimeout = TimeSpan.FromMinutes(3);

    /// <summary>Messages that mean this video will never download, as opposed to yt-dlp or
    /// YouTube having a bad day.</summary>
    private static readonly string[] PermanentErrors =
    [
        "Video unavailable", "Private video", "This video has been removed", "This video is no longer available",
        "account associated with this video has been terminated", "not available in your country",
        "Sign in to confirm your age"
    ];

    /// <summary>Phrases YouTube uses when it is throttling or challenging this server. Checked
    /// before <see cref="PermanentErrors"/>: the throttle message also starts "Video unavailable",
    /// and recording it as permanent would back off every show for days after one bad night.</summary>
    private static readonly string[] TransientErrors =
    [
        "try again later", "rate-limit", "rate limit", "HTTP Error 429", "not a bot", "Too Many Requests"
    ];

    private Task<string>? _ytDlp;

    public async Task<ThemeFetchResult> DownloadAsync(string videoId, CancellationToken ct)
    {
        string ytDlp;
        try
        {
            ytDlp = await (_ytDlp ??= resolveYtDlp(ct)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Reset so the next series tries again instead of rethrowing this cached failure.
            _ytDlp = null;
            return ThemeFetchResult.Transient("yt-dlp unavailable: " + ex.Message);
        }

        var dir = Directory.CreateTempSubdirectory("themesongs-yt-").FullName;
        try
        {
            var psi = new ProcessStartInfo(ytDlp)
            {
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                UseShellExecute = false,
                WorkingDirectory = dir
            };
            // The standalone build unpacks itself under TMPDIR; keep that inside the folder we
            // delete, so a killed run leaves nothing behind and a noexec /tmp does not matter
            // as long as the plugin's temp folder is executable.
            psi.Environment["TMPDIR"] = dir;
            psi.Environment["TMP"] = dir;
            psi.Environment["TEMP"] = dir;
            foreach (var a in Arguments(videoId, dir, ffmpegPath)) psi.ArgumentList.Add(a);

            using var process = new Process { StartInfo = psi };
            var stderr = new StringBuilder();
            process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };
            process.OutputDataReceived += (_, _) => { };
            try
            {
                process.Start();
            }
            catch (System.ComponentModel.Win32Exception ex)
            {
                _ytDlp = null;
                return ThemeFetchResult.Transient($"could not start yt-dlp at {ytDlp}: {ex.Message}");
            }

            process.BeginErrorReadLine();
            process.BeginOutputReadLine();

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(RunTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                // Let it actually exit before the finally deletes the folder it is writing to.
                using (var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5)))
                {
                    try { await process.WaitForExitAsync(grace.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { }
                }

                ct.ThrowIfCancellationRequested();
                return ThemeFetchResult.Transient("yt-dlp took longer than 3 minutes");
            }

            string err;
            lock (stderr) err = stderr.ToString();
            return Classify(process.ExitCode, err, Path.Combine(dir, "theme.mp3"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    internal static IReadOnlyList<string> Arguments(string videoId, string dir, string? ffmpegPath)
    {
        var args = new List<string>
        {
            "--ignore-config", "--no-playlist", "--no-cache-dir", "--no-progress", "--no-warnings", "--quiet",
            "--extract-audio", "--audio-format", "mp3",
            "--max-filesize", "20M",
            "--match-filter", string.Format(CultureInfo.InvariantCulture, "duration <= {0}", MaxDurationSeconds),
            "--output", Path.Combine(dir, "theme.%(ext)s")
        };
        if (!string.IsNullOrEmpty(ffmpegPath))
        {
            args.Add("--ffmpeg-location");
            args.Add(ffmpegPath);
        }

        args.Add("--");
        args.Add("https://www.youtube.com/watch?v=" + videoId);
        return args;
    }

    internal static ThemeFetchResult Classify(int exitCode, string stderr, string mp3Path)
    {
        if (exitCode != 0)
        {
            var last = stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault() ?? $"exit code {exitCode}";
            if (last.Length > 300) last = last[..300];
            if (TransientErrors.Any(p => stderr.Contains(p, StringComparison.OrdinalIgnoreCase)))
                return ThemeFetchResult.Transient("yt-dlp: " + last);
            return PermanentErrors.Any(p => stderr.Contains(p, StringComparison.OrdinalIgnoreCase))
                ? ThemeFetchResult.NotFound("YouTube: " + last)
                : ThemeFetchResult.Transient("yt-dlp: " + last);
        }

        if (!File.Exists(mp3Path))
        {
            // A clean exit with no file is yt-dlp skipping the video on purpose: longer than the
            // duration filter or bigger than the size cap.
            return ThemeFetchResult.NotFound(string.Format(
                CultureInfo.InvariantCulture, "theme video is longer than {0} minutes or larger than 20 MB", MaxDurationSeconds / 60));
        }

        var body = File.ReadAllBytes(mp3Path);
        return ThemeFile.IsValidMp3(body, "audio/mpeg")
            ? ThemeFetchResult.Found(body)
            : ThemeFetchResult.Transient($"yt-dlp produced {body.Length} bytes that are not a valid MP3");
    }
}
