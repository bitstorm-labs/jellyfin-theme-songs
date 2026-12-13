using Jellyfin.Plugin.ThemeSongs;

namespace Jellyfin.Plugin.ThemeSongs.Tests;

public class AttemptStoreTests
{
    private static string TempPath() =>
        Path.Combine(Directory.CreateTempSubdirectory().FullName, "attempts.json");

    private static readonly DateTimeOffset Now = new(2026, 8, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void TriesShowNeverAttempted()
        => Assert.True(new AttemptStore(TempPath()).ShouldTry("371572", 7, Now));

    [Fact]
    public void SkipsShowInsideBackoffWindow()
    {
        var s = new AttemptStore(TempPath());
        s.RecordFailure("444904", Now.AddDays(-2));
        Assert.False(s.ShouldTry("444904", 7, Now));
    }

    [Fact]
    public void RetriesShowPastBackoffWindow()
    {
        var s = new AttemptStore(TempPath());
        s.RecordFailure("444904", Now.AddDays(-8));
        Assert.True(s.ShouldTry("444904", 7, Now));
    }

    [Fact]
    public async Task PersistsAcrossReload()
    {
        var path = TempPath();
        var a = new AttemptStore(path);
        a.RecordFailure("444904", Now);
        await a.SaveAsync(CancellationToken.None);

        var b = new AttemptStore(path);
        await b.LoadAsync(CancellationToken.None);
        Assert.False(b.ShouldTry("444904", 7, Now));
    }

    [Fact]
    public async Task LoadOfMissingFileIsNotAnError()
    {
        var s = new AttemptStore(TempPath());
        await s.LoadAsync(CancellationToken.None);
        Assert.True(s.ShouldTry("anything", 7, Now));
    }

    [Fact]
    public async Task LoadOfCorruptFileIsNotAnError()
    {
        var path = TempPath();
        await File.WriteAllTextAsync(path, "{ this is not json");
        var s = new AttemptStore(path);
        await s.LoadAsync(CancellationToken.None);
        Assert.True(s.ShouldTry("anything", 7, Now));
    }

    /// <summary>I1. An unparseable file must not simply be overwritten by the empty store the
    /// failed load produced — the bytes are the user's backoff history and may have been
    /// hand-edited. They are moved aside instead, which also stops a corrupt file from wedging
    /// the store into never saving again.</summary>
    [Fact]
    public async Task CorruptHistoryIsPreservedRatherThanOverwritten()
    {
        var path = TempPath();
        const string original = "{ this is not json";
        await File.WriteAllTextAsync(path, original);

        var s = new AttemptStore(path);
        await s.LoadAsync(CancellationToken.None);
        s.RecordFailure("444904", Now);
        await s.SaveAsync(CancellationToken.None);

        Assert.Equal(original, await File.ReadAllTextAsync(path + ".invalid"));

        var reloaded = new AttemptStore(path);
        await reloaded.LoadAsync(CancellationToken.None);
        Assert.False(reloaded.ShouldTry("444904", 7, Now));
    }

    /// <summary>I1. A read that fails for a reason unrelated to the contents (locked by a backup
    /// agent, an NFS hiccup, a permission problem) says nothing about the file being bad. Saving
    /// the empty in-memory store over it would destroy a perfectly good history, so the save is
    /// skipped and the file is left exactly as it was.</summary>
    [Fact]
    public async Task SaveIsSkippedWhenTheHistoryCouldNotBeRead()
    {
        var path = TempPath();
        var good = new AttemptStore(path);
        good.RecordFailure("444904", Now);
        await good.SaveAsync(CancellationToken.None);
        var onDisk = await File.ReadAllTextAsync(path);

        var s = new AttemptStore(path);
        using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            await s.LoadAsync(CancellationToken.None);
            Assert.True(s.ShouldTry("444904", 7, Now)); // load failed -> empty history this run
        }

        s.RecordFailure("new-id", Now);
        await s.SaveAsync(CancellationToken.None);

        Assert.Equal(onDisk, await File.ReadAllTextAsync(path));
        Assert.False(File.Exists(path + ".invalid"));
    }

    [Fact]
    public async Task LoadOfEmptyFileIsNotAnError()
    {
        var path = TempPath();
        await File.WriteAllTextAsync(path, "");
        var s = new AttemptStore(path);
        await s.LoadAsync(CancellationToken.None);
        Assert.True(s.ShouldTry("anything", 7, Now));
    }

    /// <summary>C1 regression. The temp file must be closed and flushed *before* it is renamed
    /// over the real path, so the rename is the commit point. The original code called
    /// File.Move inside the `await using` scope, which renamed a still-buffered, zero-byte
    /// file — an observer therefore saw a published-but-empty attempts.json. Spins a reader
    /// against the destination while saving repeatedly; with the atomic pattern the file
    /// only ever appears complete, so a zero-length sighting can only mean an unflushed
    /// rename.</summary>
    [Fact]
    public async Task SaveNeverPublishesAnUnflushedFile()
    {
        var path = TempPath();
        var store = new AttemptStore(path);
        for (var i = 0; i < 50; i++) store.RecordFailure($"id-{i}", Now.AddDays(-i));

        var emptySightings = 0;
        using var stop = new CancellationTokenSource();
        var observer = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length == 0) Interlocked.Increment(ref emptySightings);
                }
                catch (IOException)
                {
                    // Racing the writer; not what this test is measuring.
                }
            }
        });

        try
        {
            for (var i = 0; i < 200; i++)
            {
                await store.SaveAsync(CancellationToken.None);
                File.Delete(path);
            }
        }
        finally
        {
            stop.Cancel();
            await observer;
        }

        Assert.Equal(0, emptySightings);
    }

    [Fact]
    public async Task SaveOverwritesExistingStateFile()
    {
        var path = TempPath();
        var a = new AttemptStore(path);
        a.RecordFailure("first-id", Now);
        await a.SaveAsync(CancellationToken.None);

        var b = new AttemptStore(path);
        b.RecordFailure("second-id", Now);
        await b.SaveAsync(CancellationToken.None);

        var c = new AttemptStore(path);
        await c.LoadAsync(CancellationToken.None);
        Assert.True(c.ShouldTry("first-id", 7, Now));
        Assert.False(c.ShouldTry("second-id", 7, Now));
    }

    // ---- a change of sources makes every series eligible again ------------------------

    private static async Task<AttemptStore> SavedWith(string path, string? sources)
    {
        var a = new AttemptStore(path, sources: sources);
        a.RecordFailure("444904", Now);
        await a.SaveAsync(CancellationToken.None);
        return a;
    }

    /// <summary>Turning on a new source (your Plex server, the YouTube backup) must not leave
    /// shows the old sources lacked waiting out the retry window before the new one is asked.</summary>
    [Fact]
    public async Task ChangedSourcesClearTheHistory()
    {
        var path = TempPath();
        await SavedWith(path, "tvthemes");
        var b = new AttemptStore(path, sources: "plex-server:http://x+tvthemes");
        await b.LoadAsync(CancellationToken.None);
        Assert.True(b.ShouldTry("444904", 7, Now));
    }

    [Fact]
    public async Task SameSourcesKeepTheHistory()
    {
        var path = TempPath();
        await SavedWith(path, "tvthemes+themerrdb");
        var b = new AttemptStore(path, sources: "tvthemes+themerrdb");
        await b.LoadAsync(CancellationToken.None);
        Assert.False(b.ShouldTry("444904", 7, Now));
    }

    /// <summary>History from a version that did not record its sources: they are unknown, so
    /// treat them as changed once.</summary>
    [Fact]
    public async Task HistoryWithoutRecordedSourcesIsClearedOnce()
    {
        var path = TempPath();
        await SavedWith(path, null);
        var b = new AttemptStore(path, sources: "tvthemes");
        await b.LoadAsync(CancellationToken.None);
        Assert.True(b.ShouldTry("444904", 7, Now));
        b.RecordFailure("444904", Now);
        await b.SaveAsync(CancellationToken.None);

        var c = new AttemptStore(path, sources: "tvthemes");
        await c.LoadAsync(CancellationToken.None);
        Assert.False(c.ShouldTry("444904", 7, Now));
    }
}
