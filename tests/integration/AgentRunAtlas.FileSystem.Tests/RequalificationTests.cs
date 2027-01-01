using Microsoft.Data.Sqlite;
namespace AgentRunAtlas.FileSystem.Tests;

public sealed class RequalificationTests : IDisposable
{
    private readonly string temp = Directory.CreateTempSubdirectory("ara-fs-requal-").FullName;
    private string Root => OperatingSystem.IsMacOS() && temp.StartsWith("/var/", StringComparison.Ordinal) ? "/private" + temp : temp;
    private string Source => Directory.CreateDirectory(Path.Combine(Root, "source")).FullName;
    private string Db => Path.Combine(Root, "journal.sqlite");
    private readonly Guid project = Guid.NewGuid(), generation = Guid.NewGuid();
    private FileActivityJournal Journal() => new(Db, project, new byte[32]);
    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(4097, 1, 1)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 200001, 1)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, 65)]
    public void InvalidPolicyBudgetsFail(int dirs, int entries, int depth)
        => Assert.Throws<ArgumentOutOfRangeException>(() => new WatchPolicy(dirs, entries, depth));
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void ExclusionsCannotEscapeNamespace(string name)
        => Assert.Throws<ArgumentException>(() => new WatchPolicy(additionalExcluded: [name]));
    [Fact]
    public void JournalRejectsInvalidArgumentsAndPreservesEmptyHistory()
    {
        Assert.Throws<ArgumentException>(() => new FileActivityJournal("relative", project, new byte[32]));
        Assert.Throws<ArgumentException>(() => new FileActivityJournal(Db, Guid.Empty, new byte[32]));
        Assert.Throws<ArgumentException>(() => new FileActivityJournal(Db, project, new byte[31]));
        Assert.Throws<ArgumentOutOfRangeException>(() => new FileActivityJournal(Db, project, new byte[32], 15));
        using var journal = Journal();
        var valid = new WatchRefresh(true, WatchCoverage.NativeHints, 1, false, []);
        WatchRefresh[] invalid = [
            valid with {BatchId=Guid.Empty},valid with {WatchCount=-1},valid with {WatchCount=4097},
            valid with {Coverage=(WatchCoverage)99},valid with {Complete=false,Activities=[new("a",FileChangeKind.Created)]},
            valid with {Activities=[new("../x",FileChangeKind.Created)]},valid with {Activities=[new("a",(FileChangeKind)99)]},
            valid with {Activities=[new("",FileChangeKind.Created)]},valid with {Activities=[new(new string('a',4097),FileChangeKind.Created)]},
            valid with {Activities=[null!]}
        ];
        foreach (var value in invalid)
            Assert.Throws<ArgumentException>(() => journal.Write(value));
        Assert.Empty(journal.Read(valid.BatchId));
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.Read(Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.Read(valid.BatchId, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.Read(valid.BatchId, 0, 1025));
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.ReadRevisions(Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.ReadRevisions(generation, -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => journal.ReadRevisions(generation, 0, 0));
        journal.Dispose();
        journal.Dispose();
        Assert.Throws<ObjectDisposedException>(() => journal.Write(valid));
        Assert.Throws<ObjectDisposedException>(() => journal.Read(valid.BatchId));
        Assert.Throws<ObjectDisposedException>(() => journal.ReadRevisions(generation));
    }
    [Fact]
    public async Task DurableLoopCommitsNetModificationAndReleasesAdmission()
    {
        var path = Source;
        var file = Path.Combine(path, "file");
        File.WriteAllText(file, "a");
        using var journal = Journal();
        using var monitor = new ProjectFileMonitor(path);
        var loop = new MonitorLoop(monitor);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token);
        try
        {
            while (journal.ReadRevisions(generation).Count == 0)
                await Task.Delay(20, cancel.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token));
            File.WriteAllText(file, "longer value");
            while (!journal.ReadRevisions(generation).SelectMany(r => journal.Read(r.BatchId)).Any(a => a.Kind == FileChangeKind.Modified))
                await Task.Delay(20, cancel.Token);
        }
        finally { cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); }
        using var stopped = new CancellationTokenSource();
        stopped.Cancel();
        await loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), stopped.Token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunDurableJournalAsync(journal, Guid.Empty, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunDurableJournalAsync(journal, generation, TimeSpan.Zero, TimeSpan.FromMilliseconds(100), stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(7), stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20), stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(20), TimeSpan.FromMinutes(6), stopped.Token));
    }
    [Fact]
    public async Task LegacyJournalLoopPersistsRefreshAndHonorsCancellation()
    {
        using var journal = Journal();
        using var monitor = new ProjectFileMonitor(Source);
        var loop = new MonitorLoop(monitor);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = loop.RunJournalAsync(journal, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token);
        try
        {
            while (CountBatches() == 0)
                await Task.Delay(20, cancel.Token);
        }
        finally { cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); }
        Assert.True(CountBatches() > 0);
        int CountBatches()
        {
            using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT COUNT(*) FROM fs_batches";
            return Convert.ToInt32(query.ExecuteScalar());
        }
    }
    [Fact]
    public void InvalidRootAndDisposedMonitorCannotPublish()
    {
        Assert.Throws<ArgumentException>(() => new ProjectFileMonitor("relative"));
        var path = Source;
        var file = Path.Combine(path, "file");
        File.WriteAllText(file, "fixture");
        Assert.Throws<UnauthorizedAccessException>(() => new ProjectFileMonitor(file));
        using var monitor = new ProjectFileMonitor(path);
        using var journal = Journal();
        Assert.Throws<ArgumentException>(() => monitor.RefreshDurable(journal, Guid.Empty));
        monitor.Dispose();
        monitor.Dispose();
        Assert.Throws<ObjectDisposedException>(() => monitor.Refresh());
    }

    [Fact]
    public async Task IncompleteDurableScanRetriesWithoutAdvancingRevision()
    {
        var path = Source;
        using var journal = Journal();
        using var monitor = new ProjectFileMonitor(path, new(directoryBudget: 1));
        Assert.Equal(1, monitor.RefreshDurable(journal, generation).Revision);
        var extra = Directory.CreateDirectory(Path.Combine(path, "extra")).FullName;
        var loop = new MonitorLoop(monitor);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task = loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token);
        try
        {
            await Task.Delay(150, cancel.Token);
            Assert.Single(journal.ReadRevisions(generation));
            Directory.Delete(extra);
            File.WriteAllText(Path.Combine(path, "new"), "new");
            while (journal.ReadRevisions(generation).Count < 2)
                await Task.Delay(20, cancel.Token);
            var changes = journal.ReadRevisions(generation).SelectMany(r => journal.Read(r.BatchId)).ToArray();
            Assert.Single(changes);
            Assert.Equal(FileChangeKind.Created, changes[0].Kind);
        }
        finally { cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); }
    }

    [Fact]
    public async Task CallbackLoopValidatesBudgetsAndRejectsConcurrentAdmission()
    {
        using var monitor = new ProjectFileMonitor(Source);
        var loop = new MonitorLoop(monitor);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Func<WatchRefresh, CancellationToken, ValueTask<bool>> deliver = (_, _) => ValueTask.FromResult(true);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunAsync(deliver, TimeSpan.Zero, TimeSpan.FromMilliseconds(100), cancel.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunAsync(deliver, TimeSpan.FromSeconds(6), TimeSpan.FromSeconds(7), cancel.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunAsync(deliver, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20), cancel.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => loop.RunAsync(deliver, TimeSpan.FromMilliseconds(20), TimeSpan.FromMinutes(6), cancel.Token));
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = loop.RunAsync(async (_, ct) => { entered.TrySetResult(); await Task.Delay(Timeout.Infinite, ct); return true; }, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token);
        try
        {
            await entered.Task.WaitAsync(cancel.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(() => loop.RunAsync(deliver, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token));
        }
        finally { cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => active); }
        await loop.RunAsync(deliver, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token);
    }

    [Fact]
    public void JournalRejectsCorruptBaselineAndOpeningBelowAllocatedQuota()
    {
        using var journal = Journal();
        using var monitor = new ProjectFileMonitor(Source);
        File.WriteAllText(Path.Combine(Source, "fixture"), "fixture");
        Assert.Equal(1, monitor.RefreshDurable(journal, generation).Revision);
        Execute("UPDATE fs_baselines SET revision=0");
        Assert.Throws<InvalidDataException>(() => monitor.RefreshDurable(journal, generation));
        Execute("DELETE FROM fs_baselines");
        Assert.Throws<InvalidDataException>(() => monitor.RefreshDurable(journal, generation));
        Assert.Single(journal.ReadRevisions(generation));
        Execute("CREATE TABLE fixture_padding(data BLOB); INSERT INTO fixture_padding VALUES(zeroblob(1048576));");
        Assert.Throws<InvalidOperationException>(() => new FileActivityJournal(Db, project, new byte[32], 16));
        Assert.Throws<SqliteException>(() => new FileActivityJournal(Path.Combine(Root, "missing", "db.sqlite"), project, new byte[32]));
    }

    [Fact]
    public void IncompleteSnapshotIsRejectedBeforeDatabaseWrite()
    {
        using var journal = Journal();
        var snapshot = new ProjectSnapshot(new(StringComparer.Ordinal), new(StringComparer.Ordinal));
        Assert.Throws<ArgumentException>(() => journal.ReconcileSnapshot(generation, Source, snapshot,
            new WatchRefresh(false, WatchCoverage.PollingOnly, 0, false, [])));
        Assert.Empty(journal.ReadRevisions(generation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WatcherFailureFallsBackToRealMetadataReconciliation(bool failCreation)
    {
        var path = Source;
        int calls = 0;
        using var monitor = new ProjectFileMonitor(path, null, watchPath =>
        {
            if (failCreation && ++calls == 1)
                throw new IOException("Synthetic watcher allocation failure");
            return new FileSystemWatcher(watchPath);
        }, watcher =>
        {
            if (!failCreation && ++calls == 1)
                throw new IOException("Synthetic watcher activation failure");
            watcher.EnableRaisingEvents = true;
        });
        var baseline = monitor.Refresh();
        Assert.True(baseline.Complete);
        Assert.Equal(WatchCoverage.PollingOnly, baseline.Coverage);
        Assert.Equal(0, baseline.WatchCount);
        Assert.True(monitor.NeedsRefresh);
        File.WriteAllText(Path.Combine(path, "new"), "fixture");
        var recovered = monitor.Refresh();
        Assert.True(recovered.Complete);
        Assert.Equal(WatchCoverage.NativeHints, recovered.Coverage);
        Assert.Equal(FileChangeKind.Created, Assert.Single(recovered.Activities).Kind);
    }

    [Fact]
    public void DirectoryCreatedDuringWatchRegistrationRequiresRescan()
    {
        var path = Source;
        bool first = true;
        using var monitor = new ProjectFileMonitor(path, null, watchPath =>
        {
            if (first)
            { first = false; Directory.CreateDirectory(Path.Combine(path, "new-directory")); }
            return new FileSystemWatcher(watchPath);
        }, watcher => watcher.EnableRaisingEvents = true);
        Assert.False(monitor.Refresh().Complete);
        Assert.Equal(0, monitor.WatchCount);
        Assert.True(monitor.NeedsRefresh);
        var recovered = monitor.Refresh();
        Assert.True(recovered.Complete);
        Assert.True(recovered.OverflowRecovery);
        Assert.Equal(2, recovered.WatchCount);
        Assert.Empty(recovered.Activities);
    }

    [Fact]
    public async Task ActualSqliteFullRetriesDurableBaselineWithoutInventingChanges()
    {
        var path = Source;
        using var journal = new FileActivityJournal(Db, project, new byte[32], 16);
        using var monitor = new ProjectFileMonitor(path);
        Assert.Equal(1, monitor.RefreshDurable(journal, generation).Revision);
        var bulk = Directory.CreateDirectory(Path.Combine(path, "bulk")).FullName;
        File.WriteAllText(Path.Combine(path, "kept"), "fixture");
        for (int i = 0; i < 600; i++)
            File.WriteAllText(Path.Combine(bulk, "f" + i), "fixture");
        var full = Assert.Throws<SqliteException>(() => monitor.RefreshDurable(journal, generation));
        Assert.Equal(13, full.SqliteErrorCode);
        Assert.Single(journal.ReadRevisions(generation));
        var loop = new MonitorLoop(monitor);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var task = loop.RunDurableJournalAsync(journal, generation, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(100), cancel.Token);
        try
        {
            await Task.Delay(200, cancel.Token);
            Assert.Single(journal.ReadRevisions(generation));
            // One rename removes all of them, so no scan can see and store a part.
            var outside = Path.Combine(Path.GetDirectoryName(path)!, "removed-" + Guid.NewGuid().ToString("N"));
            Directory.Move(bulk, outside);
            Directory.Delete(outside, recursive: true);
            while (journal.ReadRevisions(generation).Count < 2)
                await Task.Delay(20, cancel.Token);
            var changes = journal.ReadRevisions(generation).SelectMany(r => journal.Read(r.BatchId)).ToArray();
            Assert.Single(changes);
            Assert.Equal(FileChangeKind.Created, changes[0].Kind);
        }
        finally { cancel.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); }
    }

    [Fact]
    public void RescanBudgetFailureAfterRegistrationDoesNotPublishPartialDelta()
    {
        var path = Source;
        bool mutate = true;
        using var monitor = new ProjectFileMonitor(path, new(entryBudget: 1), watchPath =>
        {
            if (mutate)
            {
                mutate = false;
                File.WriteAllText(Path.Combine(path, "one"), "one");
                File.WriteAllText(Path.Combine(path, "two"), "two");
            }
            return new FileSystemWatcher(watchPath);
        }, watcher => watcher.EnableRaisingEvents = true);
        var incomplete = monitor.Refresh();
        Assert.False(incomplete.Complete);
        Assert.Empty(incomplete.Activities);
        Assert.Equal(0, incomplete.WatchCount);
        File.Delete(Path.Combine(path, "two"));
        var recovered = monitor.Refresh();
        Assert.True(recovered.Complete);
        Assert.True(recovered.OverflowRecovery);
        Assert.Empty(recovered.Activities);
    }

    [Fact]
    public void DeliveryAcknowledgesOnlyCommittedOrExactReplayAndNeverFullDatabase()
    {
        var batch = new WatchRefresh(true, WatchCoverage.NativeHints, 1, false,
            Enumerable.Range(0, 2000).Select(i => new FileActivity("file" + i, FileChangeKind.Created)).ToArray());
        using (var limited = new FileActivityJournal(Db, project, new byte[32], 16))
        {
            Assert.False(MonitorLoop.TryDeliver(limited, batch, CancellationToken.None));
            Assert.Empty(limited.Read(batch.BatchId));
        }
        using var journal = Journal();
        Assert.True(MonitorLoop.TryDeliver(journal, batch, CancellationToken.None));
        Assert.True(MonitorLoop.TryDeliver(journal, batch, CancellationToken.None));
        Assert.Throws<InvalidDataException>(() => MonitorLoop.TryDeliver(journal, batch with { Activities = [] }, CancellationToken.None));
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => MonitorLoop.TryDeliver(journal, batch, cancel.Token));
    }

    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void ActualNativeMetadataErrorsRejectMissingEntriesAndNonDirectories()
    {
        Assert.True(OperatingSystem.IsLinux());
        var path = Source;
        var file = Path.Combine(path, "file");
        File.WriteAllText(file, "fixture");
        Assert.Throws<UnauthorizedAccessException>(() => new LinuxDirectoryIdentity(file));
        using var identity = new LinuxDirectoryIdentity(path);
        using var directory = identity.PinDirectory("");
        Assert.Throws<IOException>(() => LinuxDirectoryIdentity.ReadEntry(directory, "missing"));
        Assert.Throws<UnauthorizedAccessException>(() => identity.PinDirectory("file"));
        using var regular = File.OpenHandle(file, FileMode.Open, FileAccess.Read);
        Assert.Throws<UnauthorizedAccessException>(() => LinuxDirectoryIdentity.Identify(regular));
        using var invalid = new Microsoft.Win32.SafeHandles.SafeFileHandle(new IntPtr(-1), false);
        Assert.Throws<UnauthorizedAccessException>(() => LinuxDirectoryIdentity.Identify(invalid));
    }
    [Fact]
    public void LiveCommitObserverSeesBothBoundaries()
    {
        var observed = new List<bool>();
        using var journal = new FileActivityJournal(Db, project, new byte[32], null, observed.Add);
        using var monitor = new ProjectFileMonitor(Source);
        Assert.Equal(1, monitor.RefreshDurable(journal, generation).Revision);
        Assert.Equal(new[] { false, true }, observed);
        Assert.Single(journal.ReadRevisions(generation));
    }

    [Fact]
    [Trait("Platform", "LinuxNative")]
    public void ActualChildReplacementBetweenEnumerationAndRecheckRejectsSnapshot()
    {
        var path = Source;
        var child = Directory.CreateDirectory(Path.Combine(path, "child")).FullName;
        File.WriteAllText(Path.Combine(child, "old"), "old");
        var moved = Path.Combine(Root, "moved");
        using var identity = new LinuxDirectoryIdentity(path);
        bool replaced = false;
        var scanner = new MetadataScanner(path, new(), identity, null, relative =>
        {
            if (relative != "child" || replaced)
                return;
            Directory.Move(child, moved);
            Directory.CreateDirectory(child);
            File.WriteAllText(Path.Combine(child, "new"), "new");
            replaced = true;
        });
        Assert.Throws<UnauthorizedAccessException>(() => scanner.Capture());
        Assert.True(replaced);
        var recovered = scanner.Capture();
        Assert.Single(recovered.Files);
        Assert.True(recovered.Files.ContainsKey("child/new"));
    }

    [Fact]
    public async Task StableSnapshotDoesNotPollContinuously()
    {
        using var monitor = new ProjectFileMonitor(Source);
        var loop = new MonitorLoop(monitor);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int calls = 0;
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = loop.RunAsync((_, _) => { Interlocked.Increment(ref calls); first.TrySetResult(); return ValueTask.FromResult(true); },
            TimeSpan.FromMilliseconds(20), TimeSpan.FromSeconds(5), stop.Token);
        try
        {
            await first.Task.WaitAsync(stop.Token);
            await Task.Delay(150, stop.Token);
            Assert.Equal(1, Volatile.Read(ref calls));
        }
        finally { stop.Cancel(); await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task); }
    }

    [Fact]
    public void DurableBaselineRejectsMoreThanMaximumStoredRows()
    {
        using var journal = Journal();
        using var monitor = new ProjectFileMonitor(Source);
        Assert.Equal(1, monitor.RefreshDurable(journal, generation).Revision);
        // Real oversized historical DB, without creating 200001 physical source files.
        Execute("WITH RECURSIVE seq(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM seq WHERE n<200001) " +
            "INSERT INTO fs_baseline_rows SELECT project,generation,printf('%064x',n),'fixture' FROM fs_baselines CROSS JOIN seq");
        Assert.Throws<InvalidDataException>(() => monitor.RefreshDurable(journal, generation));
        Assert.Single(journal.ReadRevisions(generation));
    }

    private void Execute(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public void Dispose() => Directory.Delete(temp, true);
}
