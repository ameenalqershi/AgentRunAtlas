using AgentRunAtlas.Domain;
using AgentRunAtlas.Storage;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Storage.Tests;

public sealed class StorageTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("ara-storage-").FullName;
    private readonly SourceScope scope = new(new(Guid.NewGuid()), new(Guid.NewGuid()), AgentProvider.CodexCli, new(Guid.NewGuid()));
    private readonly AtlasId session = new(Guid.NewGuid());
    private string Db => Path.Combine(root, "state.db");
    private AgentEvent Event(long position, EventKind kind = EventKind.SessionStarted, int ingestionSeconds = 0, SourceScope? source = null)
    {
        var s = source ?? scope;
        return new(SchemaVersion.Current, new(new SessionKey(s.DeviceId, s.ProjectId, s.Provider, session), s.Generation, position),
            kind, new EventTimes(null, DateTimeOffset.UnixEpoch.AddSeconds(ingestionSeconds), SourceTimeKind.Unknown), new(EvidenceKind.Observed));
    }

    private static CommitResult Commit(SqliteEventStore store, SourceScope scope, long start, long end, IReadOnlyList<AgentEvent> events)
    {
        var ranges = events.Select((e, i) => new SourceRange(e.Key.Position, i + 1 < events.Count ? events[i + 1].Key.Position : end, RangeKind.Event)).ToArray();
        return store.Commit(scope, new(start), new(end), events, ranges);
    }

    [Fact]
    public void CommitRestartReplayConflictAndStale()
    {
        var store = new SqliteEventStore(Db);
        Assert.Equal(new CommitResult(CommitStatus.Committed, 20), Commit(store, scope, 0, 20, [Event(0), Event(10)]));
        store = new SqliteEventStore(Db);
        Assert.Equal(20, store.GetCursor(scope));
        Assert.Equal(2, store.GetSessionEventCount(scope, session));
        Assert.Equal(CommitStatus.Replayed, Commit(store, scope, 0, 20, [Event(0, ingestionSeconds: 5), Event(10)]).Status);
        Assert.Equal(CommitStatus.ConflictingReplay, Commit(store, scope, 0, 20, [Event(0, EventKind.SessionIdle), Event(10)]).Status);
        Assert.Equal(CommitStatus.StaleCursor, Commit(store, scope, 0, 30, [Event(0)]).Status);
        Assert.Equal(2, store.GetSessionEventCount(scope, session));
        Assert.Equal(CommitStatus.Committed, Commit(store, scope, 20, 40, [Event(20)]).Status);
        Assert.Equal(new CommitResult(CommitStatus.Replayed, 40), Commit(store, scope, 0, 20, [Event(0), Event(10)]));
        Assert.Equal(3, store.GetSessionEventCount(scope, session));
    }

    [Fact]
    public void TransactionRollsBackEventsProjectionReceiptAndCursor()
    {
        var store = new SqliteEventStore(Db);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_cursor BEFORE INSERT ON cursors BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => Commit(store, scope, 0, 20, [Event(0), Event(10)]));
        Assert.Equal(0, store.GetCursor(scope));
        Assert.Equal(0, store.GetSessionEventCount(scope, session));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT (SELECT count(*) FROM events)+(SELECT count(*) FROM batches);";
            Assert.Equal(0L, cmd.ExecuteScalar());
            cmd.CommandText = "DROP TRIGGER reject_cursor;";
            cmd.ExecuteNonQuery();
        }
        Assert.Equal(CommitStatus.Committed, Commit(new SqliteEventStore(Db), scope, 0, 20, [Event(0), Event(10)]).Status);
    }

    [Fact]
    public void RejectInvalidScopeOrderAndRange()
    {
        var store = new SqliteEventStore(Db);
        var other = new SourceScope(scope.DeviceId, new(Guid.NewGuid()), scope.Provider, scope.Generation);
        Assert.Throws<ArgumentException>(() => Commit(store, scope, 0, 20, [Event(0, source: other)]));
        Assert.Throws<ArgumentException>(() => Commit(store, scope, 0, 20, [Event(10), Event(0)]));
        Assert.Throws<ArgumentException>(() => Commit(store, scope, 0, 20, [Event(0), Event(0)]));
        Assert.Throws<ArgumentException>(() => Commit(store, scope, 0, 20, [Event(20)]));
        Assert.Throws<ArgumentException>(() => Commit(store, scope, 0, 20, []));
        Assert.Equal(0, store.GetCursor(scope));
    }

    [Fact]
    public void GenerationAndProjectIsolation()
    {
        var store = new SqliteEventStore(Db);
        var other = new SourceScope(scope.DeviceId, new(Guid.NewGuid()), scope.Provider, scope.Generation);
        var rotated = new SourceScope(scope.DeviceId, scope.ProjectId, scope.Provider, new(Guid.NewGuid()));
        Commit(store, scope, 0, 20, [Event(0)]);
        Commit(store, other, 0, 30, [Event(0, source: other)]);
        Commit(store, rotated, 0, 10, [Event(0, source: rotated)]);
        Assert.Equal(20, store.GetCursor(scope));
        Assert.Equal(30, store.GetCursor(other));
        Assert.Equal(10, store.GetCursor(rotated));
        Assert.Equal(1, store.GetSessionEventCount(scope, session));
        Assert.Equal(1, store.GetSessionEventCount(other, session));
        Assert.Equal(1, store.GetSessionEventCount(rotated, session));
    }

    [Fact]
    public async Task ConcurrentCommitHasOneWinner()
    {
        var store = new SqliteEventStore(Db);
        var results = await Task.WhenAll(Task.Run(() => Commit(store, scope, 0, 20, [Event(0)])), Task.Run(() => Commit(store, scope, 0, 20, [Event(0)])));
        Assert.Single(results, x => x.Status == CommitStatus.Committed);
        Assert.Single(results, x => x.Status == CommitStatus.Replayed);
        Assert.Equal(1, store.GetSessionEventCount(scope, session));
    }

    [Fact]
    public void ExistingCursorSurvivesFailedAdvance()
    {
        var store = new SqliteEventStore(Db);
        Commit(store, scope, 0, 10, [Event(0)]);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER reject_update BEFORE UPDATE ON cursors BEGIN SELECT RAISE(ABORT,'synthetic failure'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => Commit(store, scope, 10, 20, [Event(10)]));
        var reopened = new SqliteEventStore(Db);
        Assert.Equal(10, reopened.GetCursor(scope));
        Assert.Equal(1, reopened.GetSessionEventCount(scope, session));
    }

    [Fact]
    public async Task ConflictingConcurrentWritersDoNotDuplicate()
    {
        var store = new SqliteEventStore(Db);
        var results = await Task.WhenAll(Task.Run(() => Commit(store, scope, 0, 20, [Event(0)])),
            Task.Run(() => Commit(store, scope, 0, 20, [Event(0, EventKind.SessionIdle)])));
        Assert.Single(results, x => x.Status == CommitStatus.Committed);
        Assert.Single(results, x => x.Status == CommitStatus.ConflictingReplay);
        Assert.Equal(1, store.GetSessionEventCount(scope, session));
    }

    public void Dispose() => Directory.Delete(root, true);

    [Fact]
    public void FullCoverageAndDiscardStateSurviveRestart()
    {
        var store = new SqliteEventStore(Db);
        SourceRange[] ranges = [new(0, 10, RangeKind.Event), new(10, 15, RangeKind.InvalidJson), new(15, 30, RangeKind.OversizedRecord)];
        var commit = store.Commit(scope, new(0), new(30, true), [Event(0)], ranges);
        Assert.Equal(new CommitResult(CommitStatus.Committed, 30, true), commit);
        store = new SqliteEventStore(Db);
        Assert.Equal(new SourceCheckpoint(30, true), store.GetCheckpoint(scope));
        Assert.Equal(ranges, store.GetRanges(scope, 0, 10));
        Assert.Equal(CommitStatus.Replayed, store.Commit(scope, new(0), new(30, true), [Event(0)], ranges).Status);
        Assert.Equal(CommitStatus.ConflictingReplay, store.Commit(scope, new(0), new(30, true), [Event(0)],
            [new(0, 10, RangeKind.Event), new(10, 15, RangeKind.InvalidEncoding), new(15, 30, RangeKind.OversizedRecord)]).Status);
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(30, true), new(40), [], [new(30, 40, RangeKind.InvalidJson)]));
        Assert.Equal(CommitStatus.StaleCursor, store.Commit(scope, new(30), new(40), [], [new(30, 40, RangeKind.OversizedRecord)]).Status);
        Assert.Equal(CommitStatus.Committed, store.Commit(scope, new(30, true), new(40), [], [new(30, 40, RangeKind.OversizedRecord)]).Status);
        Assert.Equal(new SourceCheckpoint(40), store.GetCheckpoint(scope));
        Assert.Equal(1, store.GetSessionEventCount(scope, session));
    }

    [Fact]
    public void NoSilentGapsOverlapsOrUnmatchedEvents()
    {
        var store = new SqliteEventStore(Db);
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(10), [], [new(1, 10, RangeKind.InvalidJson)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(10), [], [new(0, 6, RangeKind.InvalidJson), new(5, 10, RangeKind.InvalidJson)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(10), [], [new(0, 9, RangeKind.InvalidJson)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(10), [Event(0)], [new(0, 10, RangeKind.InvalidJson)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(10), [], [new(0, 10, RangeKind.Event)]));
        Assert.Equal(0, store.GetCursor(scope));
    }

    [Fact]
    public void LateEventsCannotOverwriteLatestExplicitObservation()
    {
        var store = new SqliteEventStore(Db);
        AgentEvent Timed(long pos, int seconds, EventKind kind) => new(SchemaVersion.Current,
            new(new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session), scope.Generation, pos),
            kind, new(DateTimeOffset.UnixEpoch.AddSeconds(seconds), DateTimeOffset.UnixEpoch.AddSeconds(100), SourceTimeKind.ProviderReported),
            new(EvidenceKind.Reported));
        Commit(store, scope, 0, 10, [Timed(0, 20, EventKind.SessionStopped)]);
        Commit(store, scope, 10, 20, [Timed(10, 10, EventKind.SessionStarted)]);
        Commit(store, scope, 20, 30, [Event(20, EventKind.SessionIdle)]);
        var observed = store.GetSessionObservation(scope, session);
        Assert.Equal("session.stopped", observed!.Kind);
        Assert.Equal("reported", observed.Evidence);
        Assert.Equal(0, observed.Position);
        Assert.Equal(3, store.GetSessionEventCount(scope, session));
    }

    [Fact]
    public void SqliteFullRollsBackEntireBatch()
    {
        var store = new SqliteEventStore(Db, 32);
        Commit(store, scope, 0, 10, [Event(0)]);
        var events = Enumerable.Range(10, 1024).Select(i => Event(i)).ToArray();
        var failure = Assert.Throws<SqliteException>(() => Commit(store, scope, 10, 1034, events));
        Assert.Equal(13, failure.SqliteErrorCode); // SQLITE_FULL, not a simulated exception
        var reopened = new SqliteEventStore(Db);
        Assert.Equal(10, reopened.GetCursor(scope));
        Assert.Equal(1, reopened.GetSessionEventCount(scope, session));
        Assert.Single(reopened.GetRanges(scope, 0, 100));
        Assert.Equal(CommitStatus.Committed, Commit(reopened, scope, 10, 20, [Event(10)]).Status);
    }

    [Theory]
    [InlineData("before", 0)]
    [InlineData("after", 10)]
    public async Task ProcessDeathBeforeOrAfterCommitRecovers(string timing, long expected)
    {
        var marker = Path.Combine(root, "checkpoint.txt");
        var host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet";
        var start = new System.Diagnostics.ProcessStartInfo(host) { UseShellExecute = false, ArgumentList = { typeof(CrashHarness).Assembly.Location, "crash-fixture", Db, timing, marker } };
        using var process = System.Diagnostics.Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await process.WaitForExitAsync(timeout.Token); }
        finally { if (!process.HasExited) process.Kill(true); }
        Assert.NotEqual(0, process.ExitCode);
        Assert.Equal(timing, File.ReadAllText(marker));
        var childScope = new SourceScope(AtlasId.Parse("10000000-0000-0000-0000-000000000001"),
            AtlasId.Parse("10000000-0000-0000-0000-000000000002"), AgentProvider.CodexCli,
            AtlasId.Parse("10000000-0000-0000-0000-000000000003"));
        var childSession = AtlasId.Parse("10000000-0000-0000-0000-000000000004");
        var recovered = new SqliteEventStore(Db);
        Assert.Equal(expected, recovered.GetCursor(childScope));
        Assert.Equal(expected == 0 ? 0 : 1, recovered.GetSessionEventCount(childScope, childSession));
        Assert.Equal(expected == 0 ? 0 : 1, recovered.GetRanges(childScope, 0, 10).Count);
    }

    [Fact]
    public void CommittedFeedHasConsistentWatermarkAndIncludesRejections()
    {
        var store = new SqliteEventStore(Db);
        store.Commit(scope, new(0), new(30), [Event(0), Event(20)],
            [new(0, 10, RangeKind.Event), new(10, 20, RangeKind.InvalidJson), new(20, 30, RangeKind.Event)]);
        var first = store.ReadCommittedPage(scope, 0, 2);
        Assert.Equal(new SourceCheckpoint(30), first.HighWatermark);
        Assert.Equal(20, first.NextOffset);
        Assert.Equal(Event(0), first.Records[0].Event);
        Assert.Null(first.Records[1].Event);
        var second = store.ReadCommittedPage(scope, first.NextOffset, 2);
        Assert.Equal(30, second.NextOffset);
        Assert.Equal(Event(20), Assert.Single(second.Records).Event);
        Assert.Empty(store.ReadCommittedPage(scope, 30, 2).Records);
        Assert.Throws<InvalidDataException>(() => store.ReadCommittedPage(scope, 5, 2));
        Assert.Throws<ArgumentException>(() => store.ReadCommittedPage(scope, 31, 2));
        var other = new SourceScope(scope.DeviceId, new(Guid.NewGuid()), scope.Provider, scope.Generation);
        Assert.Empty(store.ReadCommittedPage(other, 0, 2).Records);
        Assert.True(store.VerifySessionCounts(scope));
    }

    [Fact]
    public void FeedDoesNotExposeUncommittedRowsAndDetectsCorruption()
    {
        var reader = new SqliteEventStore(Db);
        Commit(reader, scope, 0, 10, [Event(0)]);
        var writer = new SqliteEventStore(Db, null, after =>
        {
            if (after)
                return;
            var page = reader.ReadCommittedPage(scope, 0, 10);
            Assert.Equal(10, page.HighWatermark.Offset);
            Assert.Single(page.Records);
        });
        Commit(writer, scope, 10, 20, [Event(10)]);
        Assert.Equal(2, reader.ReadCommittedPage(scope, 0, 10).Records.Count);
        Assert.True(reader.VerifySessionCounts(scope));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE session_counts SET event_count=99; DELETE FROM events WHERE position=10;";
            cmd.ExecuteNonQuery();
        }
        Assert.False(reader.VerifySessionCounts(scope));
        Assert.Throws<InvalidDataException>(() => reader.ReadCommittedPage(scope, 0, 10));
    }

    [Fact]
    public void RunAndTurnObservationsStayScopedAndOrderedAcrossRestart()
    {
        var run = new RunKey(new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session), new(Guid.NewGuid()));
        var turn = new TurnKey(run, new(Guid.NewGuid()));
        AgentEvent TimedWork(long pos, int? seconds, EventKind kind, TurnKey? context = null) => new(SchemaVersion.Current,
            new(run.Session, scope.Generation, pos), kind,
            new(seconds is { } v ? DateTimeOffset.UnixEpoch.AddSeconds(v) : null, DateTimeOffset.UnixEpoch.AddSeconds(100),
                seconds.HasValue ? SourceTimeKind.ProviderReported : SourceTimeKind.Unknown),
            new(EvidenceKind.Reported), run: run, turn: context);
        var store = new SqliteEventStore(Db);
        Commit(store, scope, 0, 10, [TimedWork(0, 20, EventKind.RunCompleted)]);
        Commit(store, scope, 10, 20, [TimedWork(10, 10, EventKind.RunStarted)]);
        Commit(store, scope, 20, 30, [TimedWork(20, 25, EventKind.TurnCompleted, turn)]);
        Commit(store, scope, 30, 40, [TimedWork(30, 15, EventKind.TurnStarted, turn)]);
        Commit(store, scope, 40, 50, [TimedWork(40, null, EventKind.RunFailed)]);
        store = new SqliteEventStore(Db);
        Assert.Equal("run.completed", store.GetWorkObservation(scope, run)!.Kind);
        Assert.Equal("reported", store.GetWorkObservation(scope, run)!.Evidence);
        Assert.Equal("turn.completed", store.GetWorkObservation(scope, run, turn.TurnId)!.Kind);
        Assert.Null(store.GetWorkObservation(scope, run, new(Guid.NewGuid())));
        var otherGeneration = new SourceScope(scope.DeviceId, scope.ProjectId, scope.Provider, new(Guid.NewGuid()));
        Assert.Null(store.GetWorkObservation(otherGeneration, run));
        var otherProject = new SourceScope(scope.DeviceId, new(Guid.NewGuid()), scope.Provider, scope.Generation);
        Assert.Throws<ArgumentException>(() => store.GetWorkObservation(otherProject, run));
    }

    [Fact]
    public void WorkObservationRollsBackWithFailedCursorUpdate()
    {
        var run = new RunKey(new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session), new(Guid.NewGuid()));
        var value = new AgentEvent(SchemaVersion.Current, new(run.Session, scope.Generation, 0), EventKind.RunStarted,
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, SourceTimeKind.HostObserved), new(EvidenceKind.Observed), run: run);
        var store = new SqliteEventStore(Db);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "CREATE TRIGGER refuse_cursor BEFORE INSERT ON cursors BEGIN SELECT RAISE(ABORT,'fixture'); END;";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<SqliteException>(() => Commit(store, scope, 0, 10, [value]));
        store = new SqliteEventStore(Db);
        Assert.Null(store.GetWorkObservation(scope, run));
        Assert.Equal(0, store.GetCursor(scope));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void V2MigrationRebuildsProjectionOrRollsBackOnCorruption(bool corrupt)
    {
        var run = new RunKey(new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session), new(Guid.NewGuid()));
        var value = new AgentEvent(SchemaVersion.Current, new(run.Session, scope.Generation, 0), EventKind.RunCompleted,
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, SourceTimeKind.HostObserved), new(EvidenceKind.Reported), run: run);
        var store = new SqliteEventStore(Db);
        Commit(store, scope, 0, 10, [value]);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "DROP TABLE work_observations; PRAGMA user_version=2;";
            cmd.ExecuteNonQuery();
            if (corrupt)
            {
                cmd.CommandText = "UPDATE events SET payload=x'7b';";
                cmd.ExecuteNonQuery();
            }
        }
        if (corrupt)
        {
            Assert.Throws<InvalidDataException>(() => new SqliteEventStore(Db));
            using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA user_version;";
            Assert.Equal(2L, cmd.ExecuteScalar());
            cmd.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name='work_observations';";
            Assert.Equal(0L, cmd.ExecuteScalar());
            cmd.CommandText = "SELECT position FROM cursors;";
            Assert.Equal(10L, cmd.ExecuteScalar());
        }
        else
        {
            store = new SqliteEventStore(Db);
            Assert.Equal(10, store.GetCursor(scope));
            Assert.Equal("run.completed", store.GetWorkObservation(scope, run)!.Kind);
            Assert.Equal(1, store.GetSessionEventCount(scope, session));
            Assert.Equal(CommitStatus.Replayed, Commit(store, scope, 0, 10, [value]).Status);
            Assert.Single(store.GetRanges(scope, 0, 10));
        }
    }

    [Theory]
    [InlineData("DELETE FROM ranges WHERE start=10;")]
    [InlineData("UPDATE ranges SET kind=3 WHERE start=0;")]
    [InlineData("DELETE FROM batches WHERE start=0;")]
    [InlineData("UPDATE cursors SET position=50;")]
    [InlineData("UPDATE events SET position=12 WHERE position=0;")]
    public void CoverageReconciliationDetectsCorruption(string mutation)
    {
        var store = new SqliteEventStore(Db);
        store.Commit(scope, new(0), new(20), [Event(0)], [new(0, 10, RangeKind.Event), new(10, 20, RangeKind.InvalidJson)]);
        Assert.True(store.VerifyCoverage(scope));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = mutation;
            cmd.ExecuteNonQuery();
        }
        Assert.False(store.VerifyCoverage(scope));
        var other = new SourceScope(scope.DeviceId, scope.ProjectId, scope.Provider, new(Guid.NewGuid()));
        Assert.True(store.VerifyCoverage(other));
    }

    [Fact]
    public void CommittedFeedRejectsOversizedCorruptPayload()
    {
        var store = new SqliteEventStore(Db);
        Commit(store, scope, 0, 10, [Event(0)]);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE events SET payload=zeroblob(1048576);";
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => store.ReadCommittedPage(scope, 0, 10));
    }

    [Theory]
    [InlineData("DELETE FROM events;")]
    [InlineData("DELETE FROM ranges;")]
    [InlineData("UPDATE batches SET fingerprint=x'01';")]
    [InlineData("UPDATE events SET payload=zeroblob(1048576);")]
    [InlineData("UPDATE cursors SET position=0;")]
    public void MatchingReplayMustNotAcknowledgeCorruptDurableRows(string mutation)
    {
        var store = new SqliteEventStore(Db);
        var value = Event(0);
        Commit(store, scope, 0, 10, [value]);
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = mutation;
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => Commit(store, scope, 0, 10, [value]));
    }

    [Fact]
    public void ReceiptBoundaryMustMatchCoverageBoundary()
    {
        var store = new SqliteEventStore(Db);
        Commit(store, scope, 0, 10, [Event(0)]);
        Commit(store, scope, 10, 20, [Event(10)]);
        Assert.True(store.VerifyCoverage(scope));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE batches SET end=5 WHERE start=0; UPDATE batches SET start=5 WHERE start=10;";
            cmd.ExecuteNonQuery();
        }
        Assert.False(store.VerifyCoverage(scope));
    }
    [Fact]
    public void EmptyProjectionInvalidBoundsAndDatabaseOpenFailureAreExplicit()
    {
        var store = new SqliteEventStore(Db);
        Assert.Null(store.GetSessionObservation(scope, session));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SourceScope(scope.DeviceId, scope.ProjectId, (AgentProvider)99, scope.Generation));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqliteEventStore(Db, 15));
        Assert.Throws<ArgumentException>(() => new SqliteEventStore("relative.sqlite"));
        Assert.Throws<SqliteException>(() => new SqliteEventStore(Path.Combine(root, "missing", "db.sqlite")));
        foreach (var (from, limit) in new[] { (-1L, 1), (0L, 0), (0L, 4097) })
            Assert.Throws<ArgumentOutOfRangeException>(() => store.GetRanges(scope, from, limit));
        foreach (var (from, limit) in new[] { (-1L, 1), (0L, 0), (0L, 1025) })
            Assert.Throws<ArgumentOutOfRangeException>(() => store.ReadCommittedPage(scope, from, limit));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(-1), new(1), [], [new(-1, 1, RangeKind.InvalidJson)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(0), [], []));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0, true), new(1), [], [new(0, 1, RangeKind.OversizedRecord)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(16L * 1024 * 1024 + 1), [], [new(0, 16L * 1024 * 1024 + 1, RangeKind.InvalidJson)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1), Enumerable.Repeat(Event(0), 1025).ToArray(), [new(0, 1, RangeKind.Event)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1), [], Enumerable.Repeat(new SourceRange(0, 1, RangeKind.InvalidJson), 4097).ToArray()));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1), [], [new(0, 1, (RangeKind)99)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1, true), [], [new(0, 1, RangeKind.InvalidJson)]));
        Assert.Equal(0, store.GetCursor(scope));
    }

    [Theory]
    [InlineData("UPDATE events SET payload=x'7b7d'")]
    [InlineData("UPDATE events SET event_key='bad'")]
    [InlineData("UPDATE events SET session_id='bad'")]
    [InlineData("UPDATE ranges SET kind=2 WHERE start=0")]
    [InlineData("DELETE FROM ranges WHERE start=10")]
    [InlineData("UPDATE ranges SET end=30 WHERE start=10")]
    [InlineData("UPDATE ranges SET kind=99 WHERE start=10")]
    [InlineData("UPDATE ranges SET end=10 WHERE start=10")]
    public void CorruptCommittedRowsNeverReachClient(string mutation)
    {
        var store = new SqliteEventStore(Db);
        var ranges = new SourceRange[] { new(0, 10, RangeKind.Event), new(10, 20, RangeKind.InvalidJson) };
        Assert.Equal(CommitStatus.Committed, store.Commit(scope, new(0), new(20), [Event(0)], ranges).Status);
        ExecuteQualificationSql(mutation);
        Assert.Throws<InvalidDataException>(() => store.ReadCommittedPage(scope, 0, 32));
        Assert.Throws<InvalidDataException>(() => store.Commit(scope, new(0), new(20), [Event(0)], ranges));
        Assert.Equal(20, store.GetCursor(scope));
    }
    [Fact]
    public void InvalidLegacyOversizedPayloadRollsBackSchemaMigration()
    {
        var store = new SqliteEventStore(Db);
        Commit(store, scope, 0, 10, [Event(0)]);
        ExecuteQualificationSql("DROP TABLE work_observations; PRAGMA user_version=2; UPDATE events SET payload=zeroblob(100000);");
        Assert.Throws<InvalidDataException>(() => new SqliteEventStore(Db));
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "PRAGMA user_version";
        Assert.Equal(2L, cmd.ExecuteScalar());
    }
    private void ExecuteQualificationSql(string sql)
    {
        using var db = new SqliteConnection($"Data Source={Db};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }
    [Fact]
    public void RejectsNullEventAndUnknownSchema()
    {
        var store = new SqliteEventStore(Db);
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(10), [null!], [new(0, 10, RangeKind.Event)]));
        Assert.Equal(0, store.GetCursor(scope));
        ExecuteQualificationSql("PRAGMA user_version=999");
        Assert.Throws<InvalidOperationException>(() => new SqliteEventStore(Db));
    }
    [Fact]
    public void ExistingDatabaseCannotBeOpenedBelowItsAllocatedPageCount()
    {
        var store = new SqliteEventStore(Db);
        ExecuteQualificationSql("CREATE TABLE fixture_padding(data BLOB); INSERT INTO fixture_padding VALUES(zeroblob(1048576));");
        Assert.Throws<InvalidOperationException>(() => new SqliteEventStore(Db, 16));
        Assert.Equal(0, store.GetCursor(scope));
    }
    [Fact]
    public void ReplayRejectsExtraRangesAndEventOnRejectedRange()
    {
        var store = new SqliteEventStore(Db);
        SourceRange[] ranges = [new(0, 10, RangeKind.Event), new(10, 20, RangeKind.InvalidJson)];
        store.Commit(scope, new(0), new(20), [Event(0)], ranges);
        ExecuteQualificationSql("INSERT INTO ranges SELECT scope,15,20,3 FROM cursors");
        Assert.Throws<InvalidDataException>(() => store.Commit(scope, new(0), new(20), [Event(0)], ranges));
        ExecuteQualificationSql("DELETE FROM ranges WHERE start=15; INSERT INTO events SELECT 'extra',scope,session_id,10,payload FROM events WHERE position=0");
        Assert.Throws<InvalidDataException>(() => store.Commit(scope, new(0), new(20), [Event(0)], ranges));
    }
    [Fact]
    public void ReplayRejectsValidButAlteredNormalizedPayload()
    {
        var store = new SqliteEventStore(Db);
        var original = Event(0);
        Commit(store, scope, 0, 10, [original]);
        var altered = AgentRunAtlas.Contracts.EventJson.Serialize(AgentRunAtlas.Application.EventNormalizer.ToContract(Event(0, EventKind.SessionIdle)));
        using (var db = new SqliteConnection($"Data Source={Db};Pooling=False"))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "UPDATE events SET payload=$p";
            cmd.Parameters.AddWithValue("$p", altered);
            cmd.ExecuteNonQuery();
        }
        Assert.Throws<InvalidDataException>(() => Commit(store, scope, 0, 10, [original]));
    }
    [Fact]
    public void ActualEnumerationIsBoundedEvenIfCountIsStale()
    {
        var store = new SqliteEventStore(Db);
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1),
            new ChangedList<AgentEvent>(0, Enumerable.Repeat(Event(0), 1025)), [new(0, 1, RangeKind.Event)]));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1), [],
            new ChangedList<SourceRange>(1, Enumerable.Repeat(new SourceRange(0, 1, RangeKind.InvalidJson), 4097))));
        Assert.Throws<ArgumentException>(() => store.Commit(scope, new(0), new(1), [],
            new ChangedList<SourceRange>(1, [])));
        Assert.Equal(0, store.GetCursor(scope));
    }
    private sealed class ChangedList<T>(int count, IEnumerable<T> values) : IReadOnlyList<T>
    {
        public int Count => count;
        public T this[int index] => values.ElementAt(index);
        public IEnumerator<T> GetEnumerator() => values.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
    [Fact]
    public void OwnerMetadataQuotaDoesNotChangeCursorOrHideExistingEvents()
    {
        var value = Event(0);
        var store = new SqliteEventStore(Db, maxEventBytes: 32);
        Assert.Throws<ArgumentException>(() => Commit(store, scope, 0, 10, [value]));
        Assert.Equal(0, store.GetCursor(scope));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqliteEventStore(Db, maxEventBytes: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SqliteEventStore(Db, maxEventBytes: 16385));
        Assert.Equal(CommitStatus.Committed, Commit(new SqliteEventStore(Db), scope, 0, 10, [value]).Status);
        Assert.Single(store.ReadCommittedPage(scope, 0, 10).Records);
    }
    [Fact]
    public void NonLifecycleEventWithRunDoesNotProduceWorkObservation()
    {
        var sk = new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session);
        var run = new RunKey(sk, new(Guid.NewGuid()));
        var value = new AgentEvent(SchemaVersion.Current, new(sk, scope.Generation, 0), EventKind.Unknown,
            new(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, SourceTimeKind.HostObserved), new(EvidenceKind.Reported), run: run);
        var store = new SqliteEventStore(Db);
        Assert.Equal(CommitStatus.Committed, Commit(store, scope, 0, 10, [value]).Status);
        Assert.Null(store.GetWorkObservation(scope, run));
    }
}
