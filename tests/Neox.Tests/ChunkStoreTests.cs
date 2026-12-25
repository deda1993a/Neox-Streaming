using System.Collections.Concurrent;
using Neox.Server.Data;
using Neox.Server.Storage;
using Neox.Tests.Support;

namespace Neox.Tests;

public sealed class ChunkStoreTests : IDisposable
{
    private readonly FakeTime _time = new();
    private readonly ActivityGate _gate;
    private readonly FakeSource _source = new();
    private readonly FakeLog _log = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "neox-tests-" + Guid.NewGuid().ToString("N"));
    private CacheSettings _settings = new();
    private readonly ChunkStore _store;

    public ChunkStoreTests()
    {
        _gate = new ActivityGate(_time);
        _store = new ChunkStore(_source, _gate, _log, () => _settings, _time, _root);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, true);
    }

    private static ChunkRequest Request(string file, bool keep = false, int user = 7, bool stream = false) =>
        new(user, $"user{user}", 3, "Film", "film-1", file, keep, DownloadReason.Playing, stream);

    private async Task<byte[]> ReadAsync(ChunkRequest request)
    {
        await using var file = await _store.OpenAsync(request, CancellationToken.None);
        var data = new byte[file.Length];
        await file.ReadExactlyAsync(data);
        return data;
    }

    [Fact]
    public async Task A_chunk_is_downloaded_and_logged_under_the_user()
    {
        _gate.Touch(7);
        _source.Files["film-1/v/00000.m4s"] = [1, 2, 3, 4, 5];

        var data = await ReadAsync(Request("v/00000.m4s", stream: true));

        Assert.Equal([1, 2, 3, 4, 5], data);
        var entry = Assert.Single(_log.Entries);
        Assert.Equal((7, "user7", 3, "Film", "v/00000.m4s", 5L, null), (entry.UserId, entry.UserName, entry.MediaId, entry.Title, entry.File, entry.Bytes, entry.Error));
        Assert.True(entry.ViaStreamLink);
        Assert.Equal(_time.UtcNow, entry.At);
    }

    [Fact]
    public async Task Viewers_of_the_same_chunk_share_one_download()
    {
        _gate.Touch(7);
        _gate.Touch(8);
        _source.Files["film-1/v/00000.m4s"] = new byte[1000];
        _source.Hold = new TaskCompletionSource();

        var first = ReadAsync(Request("v/00000.m4s", user: 7));
        var second = ReadAsync(Request("v/00000.m4s", user: 8));
        await _source.Started.Task;
        _source.Hold.SetResult();
        await Task.WhenAll(first, second);
        await ReadAsync(Request("v/00000.m4s", user: 8));

        Assert.Equal(1, _source.Downloads);
        Assert.Single(_log.Entries);
    }

    [Fact]
    public async Task Nothing_is_downloaded_while_nobody_is_logged_in()
    {
        _source.Files["film-1/v/00000.m4s"] = new byte[10];

        await Assert.ThrowsAsync<NobodyOnlineException>(() => ReadAsync(Request("v/00000.m4s")));

        Assert.Equal(0, _source.Downloads);
        Assert.Equal(0, _store.Count);
        // The refused attempt is on record too.
        Assert.NotNull(Assert.Single(_log.Entries).Error);
    }

    [Fact]
    public async Task A_running_download_stops_when_the_last_user_leaves()
    {
        _gate.Touch(7);
        _source.Files["film-1/v/00000.m4s"] = new byte[10];
        _source.Hold = new TaskCompletionSource();

        var read = ReadAsync(Request("v/00000.m4s"));
        await _source.Started.Task;
        _gate.Leave(7);

        await Assert.ThrowsAsync<NobodyOnlineException>(() => read);
        Assert.Equal(0, _store.Count);
        Assert.Empty(Directory.GetFiles(_root));
        Assert.NotNull(Assert.Single(_log.Entries).Error);
    }

    [Fact]
    public async Task A_chunk_only_stays_for_a_short_time()
    {
        _gate.Touch(7);
        _source.Files["film-1/v/00000.m4s"] = new byte[10];
        await ReadAsync(Request("v/00000.m4s"));

        _time.Advance(ChunkStore.ShortStay - TimeSpan.FromSeconds(1));
        _store.CleanUp();
        Assert.True(_store.Contains("film-1", "v/00000.m4s"));

        _time.Advance(TimeSpan.FromSeconds(2));
        _store.CleanUp();
        Assert.False(_store.Contains("film-1", "v/00000.m4s"));
        Assert.Empty(Directory.GetFiles(_root));
    }

    [Fact]
    public async Task A_chunk_stays_longer_for_a_user_who_wants_quick_jumps()
    {
        _settings = new CacheSettings { KeepHours = 2 };
        _gate.Touch(7);
        _source.Files["film-1/v/00000.m4s"] = new byte[10];
        await ReadAsync(Request("v/00000.m4s", keep: true));

        _time.Advance(TimeSpan.FromMinutes(119));
        _store.CleanUp();
        Assert.True(_store.Contains("film-1", "v/00000.m4s"));

        _time.Advance(TimeSpan.FromMinutes(2));
        _store.CleanUp();
        Assert.False(_store.Contains("film-1", "v/00000.m4s"));
    }

    [Fact]
    public async Task The_chunks_used_longest_ago_go_first_when_the_store_is_full()
    {
        _settings = new CacheSettings { MaxGigabytes = 2500 / 1e9 };
        _gate.Touch(7);
        foreach (var name in new[] { "a", "b", "c" })
            _source.Files[$"film-1/v/{name}.m4s"] = new byte[1000];

        await ReadAsync(Request("v/a.m4s"));
        _time.Advance(1);
        await ReadAsync(Request("v/b.m4s"));
        _time.Advance(1);
        await ReadAsync(Request("v/a.m4s"));
        _time.Advance(1);
        await ReadAsync(Request("v/c.m4s"));

        Assert.True(_store.Contains("film-1", "v/a.m4s"));
        Assert.False(_store.Contains("film-1", "v/b.m4s"));
        Assert.True(_store.Contains("film-1", "v/c.m4s"));
        Assert.Equal(2000, _store.TotalBytes);
    }

    [Fact]
    public async Task A_failed_download_is_logged_and_can_be_tried_again()
    {
        _gate.Touch(7);

        await Assert.ThrowsAsync<FileNotFoundException>(() => ReadAsync(Request("v/00000.m4s")));
        _source.Files["film-1/v/00000.m4s"] = [9];
        var data = await ReadAsync(Request("v/00000.m4s"));

        Assert.Equal([9], data);
        Assert.Equal(2, _log.Entries.Count);
        Assert.Contains(_log.Entries, e => e.Error is not null);
    }

    private sealed class FakeSource : IChunkSource
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = new();
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Downloads;

        public Task<List<string>> ListFoldersAsync(CancellationToken ct) => Task.FromResult(new List<string>());

        public async Task<long> CopyToAsync(string path, Stream target, CancellationToken ct)
        {
            if (!Files.TryGetValue(path, out var data))
                throw new FileNotFoundException("No such file in the storage.", path);
            Interlocked.Increment(ref Downloads);
            Started.TrySetResult();
            if (Hold is { } hold)
                await hold.Task.WaitAsync(ct);
            await target.WriteAsync(data, ct);
            return data.Length;
        }
    }

    private sealed class FakeLog : IDownloadLogger
    {
        public ConcurrentQueue<DownloadLog> Entries { get; } = new();

        public void Log(DownloadLog entry) => Entries.Enqueue(entry);
    }
}
