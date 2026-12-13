using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ThemeSongs;

/// <summary>Keeps a copy of the official standalone yt-dlp build in the plugin's data folder, so
/// users have nothing to install. YouTube changes often and old yt-dlp builds stop working, so
/// the copy is refreshed weekly. Every download is checked against the release's SHA2-256SUMS.</summary>
public sealed class YtDlpBinary(HttpClient client, string directory, ILogger logger)
{
    private const string ReleaseBase = "https://github.com/yt-dlp/yt-dlp/releases/latest/download/";
    internal static readonly TimeSpan RefreshAfter = TimeSpan.FromDays(7);

    /// <summary>One download at a time across the sweep and the item-added hook.</summary>
    private static readonly SemaphoreSlim Lock = new(1, 1);

    /// <summary>The release asset for this machine, or null when yt-dlp ships no standalone build
    /// for it (the user can still point <see cref="PluginConfiguration.YtDlpPath"/> at one).</summary>
    public static string? AssetFor(OSPlatform os, Architecture arch, bool musl)
    {
        if (os == OSPlatform.Linux)
        {
            return arch switch
            {
                Architecture.X64 => musl ? "yt-dlp_musllinux" : "yt-dlp_linux",
                Architecture.Arm64 => musl ? "yt-dlp_musllinux_aarch64" : "yt-dlp_linux_aarch64",
                _ => null
            };
        }

        if (os == OSPlatform.OSX) return "yt-dlp_macos";
        if (os == OSPlatform.Windows)
        {
            return arch switch
            {
                Architecture.X64 => "yt-dlp.exe",
                Architecture.Arm64 => "yt-dlp_arm64.exe",
                Architecture.X86 => "yt-dlp_x86.exe",
                _ => null
            };
        }

        return null;
    }

    public static string? CurrentAsset()
    {
        var os = RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? OSPlatform.Linux
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? OSPlatform.OSX
            : RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? OSPlatform.Windows
            : OSPlatform.Create("other");
        var musl = RuntimeInformation.RuntimeIdentifier.Contains("musl", StringComparison.OrdinalIgnoreCase);
        return AssetFor(os, RuntimeInformation.ProcessArchitecture, musl);
    }

    /// <summary>The expected hex SHA-256 for <paramref name="asset"/> from a SHA2-256SUMS file.</summary>
    public static string? ExpectedSha256(string sums, string asset)
    {
        foreach (var line in sums.Split('\n'))
        {
            var parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 2 && parts[1].TrimStart('*') == asset && parts[0].Length == 64)
                return parts[0].ToLowerInvariant();
        }

        return null;
    }

    /// <summary>Path to a usable yt-dlp, downloading or refreshing it first when needed. Throws
    /// <see cref="InvalidOperationException"/> when there is none and it cannot be fetched.</summary>
    public async Task<string> EnsureAsync(CancellationToken ct)
    {
        var asset = CurrentAsset()
            ?? throw new InvalidOperationException(
                $"yt-dlp has no standalone build for {RuntimeInformation.OSDescription} ({RuntimeInformation.ProcessArchitecture}); set a yt-dlp path in the plugin settings.");
        var path = Path.Combine(directory, asset);

        await Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (File.Exists(path) && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < RefreshAfter) return path;
            try
            {
                await DownloadAsync(asset, path, ct).ConfigureAwait(false);
                logger.LogInformation("Downloaded yt-dlp ({Asset}) to {Path}.", asset, path);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                if (!File.Exists(path))
                    throw new InvalidOperationException($"Could not download yt-dlp: {ex.Message}", ex);
                logger.LogWarning(ex, "Could not refresh yt-dlp; using the existing copy at {Path}.", path);
                // Try again in a day rather than on every fetch. Best effort: a file we cannot
                // touch (owned by another user) is still runnable.
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow - RefreshAfter + TimeSpan.FromDays(1)); }
                catch (Exception touchEx) when (touchEx is IOException or UnauthorizedAccessException) { }
            }

            return path;
        }
        finally
        {
            Lock.Release();
        }
    }

    private async Task DownloadAsync(string asset, string path, CancellationToken ct)
    {
        Directory.CreateDirectory(directory);
        var sums = await client.GetStringAsync(ReleaseBase + "SHA2-256SUMS", ct).ConfigureAwait(false);
        var expected = ExpectedSha256(sums, asset)
            ?? throw new InvalidOperationException($"{asset} is not listed in the release checksums");

        var tmp = path + ".download";
        try
        {
            using (var response = await client.GetAsync(ReleaseBase + asset, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var file = File.Create(tmp);
                await source.CopyToAsync(file, ct).ConfigureAwait(false);
            }

            string actual;
            await using (var check = File.OpenRead(tmp))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(check, ct).ConfigureAwait(false)).ToLowerInvariant();
            }

            if (actual != expected)
                throw new InvalidOperationException($"checksum mismatch for {asset}");

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(tmp,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                    | UnixFileMode.GroupRead | UnixFileMode.GroupExecute
                    | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            }

            File.Move(tmp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(tmp)) File.Delete(tmp);
        }
    }

    /// <summary>For the managed copy: a client without the theme client's 8 MB response cap
    /// (the binary is ~40 MB) and with a longer timeout.</summary>
    public static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(PlexThemeProvider.UserAgent);
        return http;
    }
}
