namespace AgentRunAtlas.FileSystem;

/// <summary>Single-owner polling lifecycle with bounded retry. A failed delivery retains the
/// same immutable refresh and does not advance the loop to a newer snapshot. The sink must
/// be idempotent because its response may be lost after a successful write.</summary>
public sealed class MonitorLoop(ProjectFileMonitor monitor, TimeProvider? clock = null)
{
    private int running;
    public async Task RunDurableJournalAsync(FileActivityJournal journal, Guid generation, TimeSpan debounce,
        TimeSpan reconciliationInterval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (generation == Guid.Empty || debounce < TimeSpan.FromMilliseconds(20) || debounce > TimeSpan.FromSeconds(5) ||
            reconciliationInterval < debounce || reconciliationInterval > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(debounce));
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("Loop already running.");
        var time = clock ?? TimeProvider.System;
        try
        {
            var last = time.GetTimestamp();
            bool retry = true;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (retry || monitor.NeedsRefresh || time.GetElapsedTime(last) >= reconciliationInterval)
                {
                    try
                    { retry = !monitor.RefreshDurable(journal, generation).Complete; }
                    catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 13) { retry = true; }
                    last = time.GetTimestamp();
                }
                await Task.Delay(debounce, time, cancellationToken);
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }

    public Task RunJournalAsync(FileActivityJournal journal, TimeSpan debounce, TimeSpan reconciliationInterval,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(journal);
        return RunAsync((batch, ct) => ValueTask.FromResult(TryDeliver(journal, batch, ct)), debounce, reconciliationInterval, cancellationToken);
    }

    internal static bool TryDeliver(FileActivityJournal journal, WatchRefresh batch, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var status = journal.Write(batch);
            if (status == JournalWrite.Conflict)
                throw new InvalidDataException("Activity batch identity conflict.");
            return true;
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 or 13)
        {
            // Busy, locked or full: keep the pending batch and retry without acknowledging it.
            return false;
        }
    }

    public async Task RunAsync(Func<WatchRefresh, CancellationToken, ValueTask<bool>> deliver,
        TimeSpan debounce, TimeSpan reconciliationInterval, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deliver);
        if (debounce < TimeSpan.FromMilliseconds(20) || debounce > TimeSpan.FromSeconds(5) ||
            reconciliationInterval < debounce || reconciliationInterval > TimeSpan.FromMinutes(5))
            throw new ArgumentOutOfRangeException(nameof(debounce));
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("Loop already running.");
        var time = clock ?? TimeProvider.System;
        try
        {
            WatchRefresh? pending = null;
            var last = time.GetTimestamp();
            bool first = true;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (pending is null && (first || monitor.NeedsRefresh || time.GetElapsedTime(last) >= reconciliationInterval))
                {
                    first = false;
                    pending = monitor.Refresh();
                    last = time.GetTimestamp();
                }
                if (pending is not null)
                {
                    // A negative acknowledgement is explicit; never silently discard it.
                    if (await deliver(pending, cancellationToken))
                        pending = null;
                }
                await Task.Delay(debounce, time, cancellationToken);
            }
        }
        finally { Volatile.Write(ref running, 0); }
    }
}
