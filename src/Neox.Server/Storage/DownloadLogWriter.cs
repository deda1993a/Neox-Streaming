using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Neox.Server.Data;

namespace Neox.Server.Storage;

/// <summary>Writes the download log to the server's log and, in batches, to the database.</summary>
public sealed class DownloadLogWriter(IDbContextFactory<NeoxDb> factory, SettingsStore settings, ILogger<DownloadLogWriter> logger)
    : BackgroundService, IDownloadLogger
{
    private readonly Channel<DownloadLog> _queue = Channel.CreateUnbounded<DownloadLog>();

    public void Log(DownloadLog entry)
    {
        if (entry.Error is null)
            logger.LogInformation("Downloaded {File} of {Title} for {User}: {Bytes} bytes in {Ms} ms ({Reason})",
                entry.File, entry.Title, entry.UserName, entry.Bytes, entry.Milliseconds, entry.Reason);
        else
            logger.LogWarning("Download of {File} of {Title} for {User} failed: {Error}", entry.File, entry.Title, entry.UserName, entry.Error);
        _queue.Writer.TryWrite(entry);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var nextPrune = DateTime.UtcNow;
        while (await _queue.Reader.WaitToReadAsync(ct))
        {
            var batch = new List<DownloadLog>();
            while (batch.Count < 200 && _queue.Reader.TryRead(out var entry))
                batch.Add(entry);
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                db.Downloads.AddRange(batch);
                await db.SaveChangesAsync(ct);
                if (DateTime.UtcNow >= nextPrune)
                {
                    var oldest = DateTime.UtcNow.AddDays(-settings.Get<CacheSettings>().LogDays);
                    await db.Downloads.Where(d => d.At < oldest).ExecuteDeleteAsync(ct);
                    nextPrune = DateTime.UtcNow.AddHours(6);
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Could not save {Count} download log entries", batch.Count);
            }
        }
    }
}

/// <summary>Closes the gate when the last viewer is gone and removes old chunks.</summary>
public sealed class Housekeeper(ActivityGate gate, ChunkStore store) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(ct))
        {
            gate.Sweep();
            store.CleanUp();
        }
    }
}
