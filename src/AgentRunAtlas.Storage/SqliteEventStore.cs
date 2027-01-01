using System.Security.Cryptography;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Storage;

public sealed record SourceScope
{
    public AtlasId DeviceId { get; }
    public AtlasId ProjectId { get; }
    public AgentProvider Provider { get; }
    public AtlasId Generation { get; }
    public SourceScope(AtlasId deviceId, AtlasId projectId, AgentProvider provider, AtlasId generation)
    {
        ArgumentNullException.ThrowIfNull(deviceId);
        ArgumentNullException.ThrowIfNull(projectId);
        ArgumentNullException.ThrowIfNull(generation);
        if (!Enum.IsDefined(provider))
            throw new ArgumentOutOfRangeException(nameof(provider));
        (DeviceId, ProjectId, Provider, Generation) = (deviceId, projectId, provider, generation);
    }
    internal string Key => FormattableString.Invariant($"{DeviceId}|{ProjectId}|{(int)Provider}|{Generation}");
    internal bool Contains(EventKey key) => key.SourceId == Generation && key.Session.DeviceId == DeviceId &&
        key.Session.ProjectId == ProjectId && key.Session.Provider == Provider;
}

public enum CommitStatus { Committed, Replayed, StaleCursor, ConflictingReplay }
public sealed record CommitResult(CommitStatus Status, long PersistedCursor, bool DiscardingOversizedRecord = false);

/// <summary>Transactional normalized storage. Caller must authorize the source and supply a contiguous
/// content-free coverage ledger. Actual provider reader wiring is separate.
/// The local database path must be provisioned in a private, trusted directory.</summary>
public sealed class SqliteEventStore
{
    private const int MaxEvents = 1024;
    private readonly string connectionString;
    private readonly int? maxPages;
    private readonly int maxEventBytes;
    private readonly Action<bool>? commitProbe;

    public SqliteEventStore(string databasePath, int? maxPages = null, int maxEventBytes = EventJson.MaxBytes) : this(databasePath, maxPages, null, maxEventBytes) { }

    internal SqliteEventStore(string databasePath, int? maxPages, Action<bool>? commitProbe, int maxEventBytes = EventJson.MaxBytes)
    {
        if (maxPages is < 16)
            throw new ArgumentOutOfRangeException(nameof(maxPages));
        this.maxPages = maxPages;
        if (maxEventBytes is < 1 or > EventJson.MaxBytes)
            throw new ArgumentOutOfRangeException(nameof(maxEventBytes));
        this.maxEventBytes = maxEventBytes;
        this.commitProbe = commitProbe;
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        if (!Path.IsPathFullyQualified(databasePath))
            throw new ArgumentException("A trusted absolute database path is required.");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Pooling = false,
            Mode = SqliteOpenMode.ReadWriteCreate,
            DefaultTimeout = 5
        }.ToString();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var version = Command(db, tx, "PRAGMA user_version;");
        var value = Convert.ToInt32(version.ExecuteScalar());
        if (value == 0)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE cursors (scope TEXT PRIMARY KEY, position INTEGER NOT NULL CHECK(position >= 0), discarding INTEGER NOT NULL CHECK(discarding IN (0,1)));
                CREATE TABLE events (event_key TEXT PRIMARY KEY, scope TEXT NOT NULL, session_id TEXT NOT NULL, position INTEGER NOT NULL, payload BLOB NOT NULL);
                CREATE TABLE session_counts (scope TEXT NOT NULL, session_id TEXT NOT NULL, event_count INTEGER NOT NULL, PRIMARY KEY(scope, session_id));
                CREATE TABLE batches (scope TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, fingerprint BLOB NOT NULL, PRIMARY KEY(scope, start, end));
                CREATE TABLE ranges (scope TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, kind INTEGER NOT NULL, PRIMARY KEY(scope,start));
                CREATE TABLE session_observations (scope TEXT NOT NULL, session_id TEXT NOT NULL, kind TEXT NOT NULL, occurred_ticks INTEGER NOT NULL, position INTEGER NOT NULL, evidence TEXT NOT NULL, PRIMARY KEY(scope,session_id));
                CREATE TABLE work_observations (scope TEXT NOT NULL, session_id TEXT NOT NULL, run_id TEXT NOT NULL, turn_id TEXT NOT NULL, kind TEXT NOT NULL, occurred_ticks INTEGER NOT NULL, position INTEGER NOT NULL, evidence TEXT NOT NULL, PRIMARY KEY(scope,session_id,run_id,turn_id));
                PRAGMA user_version = 3;
                """);
            schema.ExecuteNonQuery();
        }
        else if (value == 2)
        {
            // v2 already contains normalized event payloads and complete coverage. Rebuild the
            // new derived work projection in the same transaction, without changing receipts/cursors.
            using (var schema = Command(db, tx, """
                CREATE TABLE work_observations (scope TEXT NOT NULL, session_id TEXT NOT NULL, run_id TEXT NOT NULL, turn_id TEXT NOT NULL, kind TEXT NOT NULL, occurred_ticks INTEGER NOT NULL, position INTEGER NOT NULL, evidence TEXT NOT NULL, PRIMARY KEY(scope,session_id,run_id,turn_id));
                """))
                schema.ExecuteNonQuery();
            using (var rows = Command(db, tx, "SELECT scope,session_id,position,event_key,payload FROM events ORDER BY scope,position;"))
            using (var reader = rows.ExecuteReader())
            {
                while (reader.Read())
                {
                    if (reader.IsDBNull(4) || reader.GetBytes(4, 0, null, 0, 0) > EventJson.MaxBytes)
                        throw new InvalidDataException("Legacy event payload invalid.");
                    var normalized = EventNormalizer.Read((byte[])reader.GetValue(4));
                    if (!normalized.Accepted || normalized.Event is not { } e ||
                        new SourceScope(e.Key.Session.DeviceId, e.Key.Session.ProjectId, e.Key.Session.Provider, e.Key.SourceId).Key != reader.GetString(0) ||
                        e.Key.Session.SessionId.ToString() != reader.GetString(1) ||
                        e.Key.Position != reader.GetInt64(2) || e.Key.DedupeKey != reader.GetString(3))
                        throw new InvalidDataException("Legacy event identity or payload invalid.");
                    WriteWorkObservation(db, tx, reader.GetString(0), reader.GetString(1), e);
                }
            }
            using var upgrade = Command(db, tx, "PRAGMA user_version = 3;");
            upgrade.ExecuteNonQuery();
        }
        else if (value != 3)
            throw new InvalidOperationException("Unsupported storage schema; v1 lacks coverage receipts.");
        using (var index = Command(db, tx, "CREATE UNIQUE INDEX IF NOT EXISTS events_source_position ON events(scope,position);"))
            index.ExecuteNonQuery();
        tx.Commit();
    }

    public long GetCursor(SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        using var db = Open();
        return ReadCheckpoint(db, null, scope.Key).Offset;
    }

    public long GetSessionEventCount(SourceScope scope, AtlasId sessionId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(sessionId);
        using var db = Open();
        using var cmd = Command(db, null, "SELECT event_count FROM session_counts WHERE scope=$s AND session_id=$i;", ("$s", scope.Key), ("$i", sessionId.ToString()));
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    public SourceCheckpoint GetCheckpoint(SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        using var db = Open();
        return ReadCheckpoint(db, null, scope.Key);
    }

    public IReadOnlyList<SourceRange> GetRanges(SourceScope scope, long from, int limit)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (from < 0 || limit is < 1 or > 4096)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Open();
        using var cmd = Command(db, null, "SELECT start,end,kind FROM ranges WHERE scope=$s AND start >= $a ORDER BY start LIMIT $n;", ("$s", scope.Key), ("$a", from), ("$n", limit));
        using var reader = cmd.ExecuteReader();
        var result = new List<SourceRange>();
        while (reader.Read())
            result.Add(new(reader.GetInt64(0), reader.GetInt64(1), (RangeKind)reader.GetInt32(2)));
        return result.AsReadOnly();
    }

    public SessionObservation? GetSessionObservation(SourceScope scope, AtlasId session)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(session);
        using var db = Open();
        using var cmd = Command(db, null, "SELECT kind,occurred_ticks,position,evidence FROM session_observations WHERE scope=$s AND session_id=$i;", ("$s", scope.Key), ("$i", session.ToString()));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero), reader.GetInt64(2), reader.GetString(3)) : null;
    }

    /// <summary>Latest explicit observation for a run or turn, not a verified lifecycle state.</summary>
    public SessionObservation? GetWorkObservation(SourceScope scope, RunKey run, AtlasId? turnId = null)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(run);
        if (run.Session.DeviceId != scope.DeviceId || run.Session.ProjectId != scope.ProjectId ||
            run.Session.Provider != scope.Provider)
            throw new ArgumentException("Work identity outside source scope.");
        using var db = Open();
        using var cmd = Command(db, null, "SELECT kind,occurred_ticks,position,evidence FROM work_observations WHERE scope=$s AND session_id=$i AND run_id=$r AND turn_id=$t;",
            ("$s", scope.Key), ("$i", run.Session.SessionId.ToString()), ("$r", run.RunId.ToString()), ("$t", turnId?.ToString() ?? ""));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetString(0), new DateTimeOffset(reader.GetInt64(1), TimeSpan.Zero), reader.GetInt64(2), reader.GetString(3)) : null;
    }

    /// <summary>Consistent, bounded, committed-only pull feed. Authorization is a caller responsibility.
    /// The next offset includes rejected ranges; never infer durable progress from HTTP admission.</summary>
    public CommittedPage ReadCommittedPage(SourceScope scope, long from, int limit)
    {
        ArgumentNullException.ThrowIfNull(scope);
        if (from < 0 || limit is < 1 or > 1024)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var checkpoint = ReadCheckpoint(db, tx, scope.Key);
        if (from > checkpoint.Offset)
            throw new ArgumentException("Offset exceeds committed checkpoint.");
        var result = new List<CommittedRange>();
        var position = from;
        using (var cmd = Command(db, tx, """
            SELECT r.start,r.end,r.kind,e.event_key,e.session_id,e.payload FROM ranges r
            LEFT JOIN events e ON e.scope=r.scope AND e.position=r.start
            WHERE r.scope=$s AND r.start >= $a AND r.start < $b
            ORDER BY r.start LIMIT $n;
            """, ("$s", scope.Key), ("$a", from), ("$b", checkpoint.Offset), ("$n", limit)))
        using (var reader = cmd.ExecuteReader())
        {
            while (reader.Read())
            {
                var range = new SourceRange(reader.GetInt64(0), reader.GetInt64(1), (RangeKind)reader.GetInt32(2));
                if (range.Start != position || range.End <= position || range.End > checkpoint.Offset || !Enum.IsDefined(range.Kind))
                    throw new InvalidDataException("Committed coverage is inconsistent or offset is not a boundary.");
                AgentEvent? value = null;
                if (range.Kind == RangeKind.Event)
                {
                    if (reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5))
                        throw new InvalidDataException("Committed event is missing.");
                    if (reader.GetBytes(5, 0, null, 0, 0) > EventJson.MaxBytes)
                        throw new InvalidDataException("Committed payload exceeds the bounded metadata contract.");
                    var payload = (byte[])reader.GetValue(5);
                    var normalized = EventNormalizer.Read(payload);
                    value = normalized.Event;
                    if (!normalized.Accepted || value is null || !scope.Contains(value.Key) ||
                       value.Key.Position != range.Start || value.Key.DedupeKey != reader.GetString(3) ||
                       value.Key.Session.SessionId.ToString() != reader.GetString(4))
                        throw new InvalidDataException("Committed event identity or payload is inconsistent.");
                }
                else if (!reader.IsDBNull(3))
                    throw new InvalidDataException("Rejected range contains an event.");
                result.Add(new(range, value));
                position = range.End;
            }
        }
        if (result.Count < limit && position != checkpoint.Offset)
            throw new InvalidDataException("Committed coverage has a gap.");
        tx.Commit();
        return new(checkpoint, position, result.AsReadOnly());
    }

    /// <summary>Maintenance-only count reconciliation; fails closed rather than silently repairing evidence.</summary>
    public bool VerifySessionCounts(SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        using var cmd = Command(db, tx, """
            WITH actual AS (SELECT session_id,count(*) AS event_count FROM events WHERE scope=$s GROUP BY session_id),
            saved AS (SELECT session_id,event_count FROM session_counts WHERE scope=$s),
            missing AS (SELECT * FROM actual EXCEPT SELECT * FROM saved),
            extra AS (SELECT * FROM saved EXCEPT SELECT * FROM actual)
            SELECT NOT EXISTS(SELECT 1 FROM missing UNION ALL SELECT 1 FROM extra);
            """, ("$s", scope.Key));
        var valid = Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        tx.Commit();
        return valid;
    }

    /// <summary>Read-only, snapshot-consistent structural reconciliation of cursor,
    /// range coverage, receipts and event associations; never changes evidence.</summary>
    public bool VerifyCoverage(SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var checkpoint = ReadCheckpoint(db, tx, scope.Key);
        using var cmd = Command(db, tx, """
            WITH ordered AS (
                SELECT start,end,kind,lag(end,1,0) OVER (ORDER BY start) AS prior
                FROM ranges WHERE scope=$s
            ), receipts AS (
                SELECT start,end,length(fingerprint) AS fingerprint_size,lag(end,1,0) OVER (ORDER BY start) AS prior
                FROM batches WHERE scope=$s
            )
            SELECT
                coalesce((SELECT max(end) FROM ordered),0)=$p
                AND coalesce((SELECT max(end) FROM receipts),0)=$p
                AND NOT EXISTS(SELECT 1 FROM ordered WHERE start<>prior OR end<=start OR kind<1 OR kind>7)
                AND NOT EXISTS(SELECT 1 FROM receipts WHERE start<>prior OR end<=start OR fingerprint_size<>32
                    OR NOT EXISTS(SELECT 1 FROM ordered r WHERE r.start=receipts.start)
                    OR NOT EXISTS(SELECT 1 FROM ordered r WHERE r.end=receipts.end))
                AND NOT EXISTS(
                    SELECT 1 FROM ordered r
                    LEFT JOIN events e ON e.scope=$s AND e.position=r.start
                    WHERE (r.kind=1 AND e.event_key IS NULL) OR (r.kind<>1 AND e.event_key IS NOT NULL))
                AND NOT EXISTS(
                    SELECT 1 FROM events e LEFT JOIN ordered r ON e.position=r.start
                    WHERE e.scope=$s AND (r.start IS NULL OR r.kind<>1));
            """, ("$s", scope.Key), ("$p", checkpoint.Offset));
        var valid = Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        tx.Commit();
        return valid;
    }

    public CommitResult Commit(SourceScope scope, SourceCheckpoint expected, SourceCheckpoint next,
        IReadOnlyList<AgentEvent> events, IReadOnlyList<SourceRange> coverage)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(next);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(coverage);
        var expectedCursor = expected.Offset;
        var nextCursor = next.Offset;
        if (expectedCursor < 0 || nextCursor <= expectedCursor || (expectedCursor == 0 && expected.DiscardingOversizedRecord))
            throw new ArgumentException("Invalid source range.");
        if (nextCursor - expectedCursor > 16L * 1024 * 1024 || events.Count > MaxEvents || coverage.Count is < 1 or > 4096)
            throw new ArgumentException("Batch outside bounds.");
        // Count is a hint, not a guarantee for a caller-owned mutable collection.
        var snapshot = BoundedSnapshot(events, MaxEvents);
        var ranges = BoundedSnapshot(coverage, 4096);
        if (ranges.Length == 0)
            throw new ArgumentException("Batch outside bounds.");
        long position = expectedCursor;
        int accepted = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(new byte[] { expected.DiscardingOversizedRecord ? (byte)1 : (byte)0, next.DiscardingOversizedRecord ? (byte)1 : (byte)0 });
        foreach (var range in ranges)
        {
            if (range is null || !Enum.IsDefined(range.Kind) || range.Start != position || range.End <= range.Start || range.End > nextCursor)
                throw new ArgumentException("Coverage must be contiguous and bounded.");
            position = range.End;
            if (range.Kind == RangeKind.Event)
            {
                if (accepted >= snapshot.Length || snapshot[accepted]?.Key.Position != range.Start)
                    throw new ArgumentException("Accepted range must match normalized event position.");
                accepted++;
            }
            hash.AppendData(System.Text.Encoding.UTF8.GetBytes(FormattableString.Invariant($"{range.Start}|{range.End}|{(int)range.Kind}\n")));
        }
        if (position != nextCursor || accepted != snapshot.Length ||
            (expected.DiscardingOversizedRecord && ranges[0].Kind != RangeKind.OversizedRecord) ||
            (next.DiscardingOversizedRecord && ranges[^1].Kind != RangeKind.OversizedRecord))
            throw new ArgumentException("Incomplete coverage or discard state.");
        var rows = new List<(AgentEvent Event, byte[] Payload)>(snapshot.Length);
        foreach (var value in snapshot)
        {
            if (value is null || !scope.Contains(value.Key))
                throw new ArgumentException("Event identity outside source scope.");
            var dto = EventNormalizer.ToContract(value);
            var payload = EventJson.Serialize(dto);
            if (payload.Length > maxEventBytes)
                throw new ArgumentException("Metadata exceeds storage bound.");
            hash.AppendData(EventJson.Serialize(dto with { IngestedAt = DateTimeOffset.UnixEpoch }));
            hash.AppendData(new byte[] { 10 });
            rows.Add((value, payload));
        }
        var fingerprint = hash.GetHashAndReset();
        var key = scope.Key;
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var cursor = ReadCheckpoint(db, tx, key);
        using (var lookup = Command(db, tx, "SELECT CASE WHEN length(fingerprint)=32 THEN fingerprint ELSE x'' END FROM batches WHERE scope=$s AND start=$a AND end=$b;",
                   ("$s", key), ("$a", expectedCursor), ("$b", nextCursor)))
        {
            if (lookup.ExecuteScalar() is byte[] stored)
            {
                if (stored.Length != 32)
                    throw new InvalidDataException("Invalid batch receipt fingerprint.");
                if (!CryptographicOperations.FixedTimeEquals(stored, fingerprint))
                    return new(CommitStatus.ConflictingReplay, cursor.Offset, cursor.DiscardingOversizedRecord);
                if (cursor.Offset < nextCursor || !VerifyReplayRows(db, tx, scope, ranges, rows))
                    throw new InvalidDataException("Batch receipt does not match durable rows.");
                return new(CommitStatus.Replayed, cursor.Offset, cursor.DiscardingOversizedRecord);
            }
        }
        if (cursor != expected)
            return new(CommitStatus.StaleCursor, cursor.Offset, cursor.DiscardingOversizedRecord);
        foreach (var (value, payload) in rows)
        {
            var session = value.Key.Session.SessionId.ToString();
            using var insert = Command(db, tx, "INSERT INTO events VALUES ($k,$s,$i,$p,$v);",
                ("$k", value.Key.DedupeKey), ("$s", key), ("$i", session), ("$p", value.Key.Position), ("$v", payload));
            insert.ExecuteNonQuery();
            using var projection = Command(db, tx, """
                INSERT INTO session_counts VALUES ($s,$i,1)
                ON CONFLICT(scope,session_id) DO UPDATE SET event_count=event_count+1;
                """, ("$s", key), ("$i", session));
            projection.ExecuteNonQuery();
            // Only explicit source times contribute to a latest observation; absence is not completion.
            if (value.Times.OccurredAt is { } time && value.Kind is EventKind.SessionStarted or EventKind.SessionIdle or EventKind.SessionStopped)
            {
                var dto = EventNormalizer.ToContract(value);
                using var observation = Command(db, tx, """
                    INSERT INTO session_observations VALUES ($s,$i,$k,$t,$p,$e)
                    ON CONFLICT(scope,session_id) DO UPDATE SET kind=excluded.kind,occurred_ticks=excluded.occurred_ticks,position=excluded.position,evidence=excluded.evidence
                    WHERE excluded.occurred_ticks > occurred_ticks OR (excluded.occurred_ticks=occurred_ticks AND excluded.position>position);
                    """, ("$s", key), ("$i", session), ("$k", dto.Kind), ("$t", time.UtcTicks), ("$p", value.Key.Position), ("$e", dto.Evidence));
                observation.ExecuteNonQuery();
            }
            WriteWorkObservation(db, tx, key, session, value);
        }
        foreach (var range in ranges)
        {
            using var insert = Command(db, tx, "INSERT INTO ranges VALUES ($s,$a,$b,$k);", ("$s", key), ("$a", range.Start), ("$b", range.End), ("$k", (int)range.Kind));
            insert.ExecuteNonQuery();
        }
        using (var receipt = Command(db, tx, "INSERT INTO batches VALUES ($s,$a,$b,$f);",
            ("$s", key), ("$a", expectedCursor), ("$b", nextCursor), ("$f", fingerprint)))
            receipt.ExecuteNonQuery();
        using (var advance = Command(db, tx, """
            INSERT INTO cursors VALUES ($s,$p,$d)
            ON CONFLICT(scope) DO UPDATE SET position=excluded.position,discarding=excluded.discarding;
            """, ("$s", key), ("$p", nextCursor), ("$d", next.DiscardingOversizedRecord ? 1 : 0)))
            advance.ExecuteNonQuery();
        commitProbe?.Invoke(false);
        tx.Commit();
        commitProbe?.Invoke(true);
        return new(CommitStatus.Committed, nextCursor, next.DiscardingOversizedRecord);
    }

    private static T[] BoundedSnapshot<T>(IEnumerable<T> source, int maximum)
    {
        var items = new List<T>();
        foreach (var item in source)
        {
            if (items.Count == maximum)
                throw new ArgumentException("Batch outside bounds.");
            items.Add(item);
        }
        return items.ToArray();
    }

    // Recheck the bounded replay range against the receipt's claimed contents, ignoring
    // ingestion time only as in the original idempotency fingerprint. No silent repair.
    private static bool VerifyReplayRows(SqliteConnection db, SqliteTransaction tx, SourceScope scope,
        SourceRange[] ranges, List<(AgentEvent Event, byte[] Payload)> expectedRows)
    {
        using var cmd = Command(db, tx, """
            SELECT r.start,r.end,r.kind,e.event_key,e.session_id,e.payload
            FROM ranges r LEFT JOIN events e ON e.scope=r.scope AND e.position=r.start
            WHERE r.scope=$s AND r.start >= $a AND r.start < $b ORDER BY r.start;
            """, ("$s", scope.Key), ("$a", ranges[0].Start), ("$b", ranges[^1].End));
        using var reader = cmd.ExecuteReader();
        int ri = 0, ei = 0;
        while (reader.Read())
        {
            if (ri >= ranges.Length)
                return false;
            var range = ranges[ri++];
            if (reader.GetInt64(0) != range.Start || reader.GetInt64(1) != range.End || reader.GetInt32(2) != (int)range.Kind)
                return false;
            if (range.Kind != RangeKind.Event)
            {
                if (!reader.IsDBNull(3))
                    return false;
                continue;
            }
            if (ei >= expectedRows.Count || reader.IsDBNull(3) || reader.IsDBNull(4) || reader.IsDBNull(5) ||
                reader.GetBytes(5, 0, null, 0, 0) > EventJson.MaxBytes)
                return false;
            var expected = expectedRows[ei++].Event;
            var normalized = EventNormalizer.Read((byte[])reader.GetValue(5));
            if (!normalized.Accepted || normalized.Event is not { } actual || !scope.Contains(actual.Key) ||
                actual.Key.DedupeKey != reader.GetString(3) || actual.Key.Session.SessionId.ToString() != reader.GetString(4))
                return false;
            var a = EventJson.Serialize(EventNormalizer.ToContract(actual) with { IngestedAt = DateTimeOffset.UnixEpoch });
            var b = EventJson.Serialize(EventNormalizer.ToContract(expected) with { IngestedAt = DateTimeOffset.UnixEpoch });
            if (!a.AsSpan().SequenceEqual(b))
                return false;
        }
        return ri == ranges.Length && ei == expectedRows.Count;
    }

    private static void WriteWorkObservation(SqliteConnection db, SqliteTransaction tx, string key, string session, AgentEvent value)
    {
        if (value.Times.OccurredAt is { } workTime && value.Run is { } run &&
            value.Kind is EventKind.RunStarted or EventKind.RunCompleted or EventKind.RunFailed or EventKind.TurnStarted or EventKind.TurnCompleted)
        {
            var dto = EventNormalizer.ToContract(value);
            var turnId = value.Kind is EventKind.TurnStarted or EventKind.TurnCompleted ? value.Turn!.TurnId.ToString() : "";
            using var observation = Command(db, tx, """
            INSERT INTO work_observations VALUES ($s,$i,$r,$u,$k,$t,$p,$e)
            ON CONFLICT(scope,session_id,run_id,turn_id) DO UPDATE SET kind=excluded.kind,occurred_ticks=excluded.occurred_ticks,position=excluded.position,evidence=excluded.evidence
            WHERE excluded.occurred_ticks > occurred_ticks OR (excluded.occurred_ticks=occurred_ticks AND excluded.position>position);
            """, ("$s", key), ("$i", session), ("$r", run.RunId.ToString()), ("$u", turnId), ("$k", dto.Kind),
                ("$t", workTime.UtcTicks), ("$p", value.Key.Position), ("$e", dto.Evidence));
            observation.ExecuteNonQuery();
        }
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var cmd = Command(db, null, "PRAGMA synchronous=FULL;");
            cmd.ExecuteNonQuery();
            if (maxPages is { } pages)
            {
                using var quota = Command(db, null, FormattableString.Invariant($"PRAGMA max_page_count={pages};"));
                if (Convert.ToInt64(quota.ExecuteScalar()) != pages)
                    throw new InvalidOperationException("Storage already exceeds page quota.");
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static SourceCheckpoint ReadCheckpoint(SqliteConnection db, SqliteTransaction? tx, string key)
    {
        using var cmd = Command(db, tx, "SELECT position,discarding FROM cursors WHERE scope=$s;", ("$s", key));
        using var reader = cmd.ExecuteReader();
        return reader.Read() ? new(reader.GetInt64(0), reader.GetInt32(1) != 0) : new(0);
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
}
