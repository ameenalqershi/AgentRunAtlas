using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Monitoring;

public sealed record MonitorPage(SessionKey Session, AtlasId Feed, long After, long Next,
    IReadOnlyList<MonitorEvent> Events);
public enum MonitorCommit { Applied, Replayed }
/// <summary>One committed observation in project-wide order. Metadata only.</summary>
public sealed record MonitorActivity(SessionKey Session, MonitorSignal Signal, DateTimeOffset? SourceAt,
    DateTimeOffset ObservedAt, bool Historical, AtlasId? CallId = null, string? Tool = null, IReadOnlyList<AtlasId>? Paths = null);
public sealed record MonitorActivityEntry(long Sequence, MonitorActivity Activity);
/// <summary>A reader whose position is below <paramref name="Floor"/> missed compacted rows and must
/// reload a snapshot instead of continuing.</summary>
public sealed record MonitorActivityPage(long Floor, long HighWatermark, long Next, IReadOnlyList<MonitorActivityEntry> Entries);
public sealed record MonitorSnapshot(long Sequence, IReadOnlyList<SessionProjectionState> Sessions);

/// <summary>Private local metadata storage. Projection, deduplication and consumer
/// checkpoint are committed together. A caller must supply a committed provider page.</summary>
public sealed class SessionMonitorStore : IDisposable
{
    public const int MaxEventsPerPage = 1024, MaxEventsPerSession = 262144, MaxSessions = 4096,
        MaxActivityPage = 1024, DefaultActivityRetention = 100_000;
    private const int MaxPayload = 1024 * 1024, MaxActivityPayload = 8192, PruneSlack = 1024;
    private readonly string connection;
    private readonly byte[] key;
    private readonly object gate = new();
    private readonly Action<bool>? commitProbe;
    private readonly int activityRetention;
    private bool disposed;

    public SessionMonitorStore(string privateDatabase, ReadOnlySpan<byte> ownerKey, int activityRetention = DefaultActivityRetention)
        : this(privateDatabase, ownerKey, null, activityRetention) { }

    internal SessionMonitorStore(string privateDatabase, ReadOnlySpan<byte> ownerKey, Action<bool>? commitProbe,
        int activityRetention = DefaultActivityRetention)
    {
        if (activityRetention is < 1 or > 1_000_000)
            throw new ArgumentOutOfRangeException(nameof(activityRetention));
        this.activityRetention = activityRetention;
        if (!Path.IsPathFullyQualified(privateDatabase) || ownerKey.Length != 32)
            throw new ArgumentException("Private absolute database and 32-byte owner key required.");
        key = HMACSHA256.HashData(ownerKey, "atlas-session-monitor-v1"u8);
        this.commitProbe = commitProbe;
        connection = new SqliteConnectionStringBuilder { DataSource = privateDatabase, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS monitor_session(scope TEXT PRIMARY KEY,payload BLOB NOT NULL,mac BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS monitor_feed(scope TEXT NOT NULL,feed TEXT NOT NULL,position INTEGER NOT NULL,mac BLOB NOT NULL,PRIMARY KEY(scope,feed));
            CREATE TABLE IF NOT EXISTS monitor_seen(scope TEXT NOT NULL,id TEXT NOT NULL,digest BLOB NOT NULL,PRIMARY KEY(scope,id));
            CREATE TABLE IF NOT EXISTS monitor_page(scope TEXT NOT NULL,feed TEXT NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL,digest BLOB NOT NULL,PRIMARY KEY(scope,feed,start));
            CREATE TABLE IF NOT EXISTS monitor_activity(sequence INTEGER PRIMARY KEY AUTOINCREMENT,scope TEXT NOT NULL,payload BLOB NOT NULL,mac BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS monitor_activity_scope ON monitor_activity(scope,sequence);
            """);
        schema.ExecuteNonQuery();
        tx.Commit();
    }

    public long ReadPosition(SessionKey session, AtlasId feed)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            long position = Position(db, tx, Scope(session), feed);
            _ = Load(db, tx, session, position > 0);
            return position;
        }
    }

    public SessionProjectionState ReadState(SessionKey session)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            return Load(db, tx, session);
        }
    }

    /// <summary>All sessions plus the activity sequence they include, from one transaction, so a
    /// client can load this and then follow activity without a hole or an overlap.</summary>
    public MonitorSnapshot ReadSnapshot()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            var (_, high) = ActivityBounds(db, tx);
            var states = new List<SessionProjectionState>();
            using var query = Command(db, tx, "SELECT scope,length(payload),payload,mac FROM monitor_session ORDER BY scope LIMIT $l", ("$l", MaxSessions + 1));
            using var row = query.ExecuteReader();
            while (row.Read())
            {
                if (states.Count == MaxSessions)
                    throw new InvalidDataException("Monitor session budget exceeded.");
                states.Add(ReadState(row.GetString(0), row.GetInt64(1), (byte[])row.GetValue(2), (byte[])row.GetValue(3)));
            }
            return new(high, states.AsReadOnly());
        }
    }

    public MonitorActivityPage ReadActivity(long after, int limit = 256, SessionKey? session = null)
    {
        if (after < 0 || limit is < 1 or > MaxActivityPage)
            throw new ArgumentOutOfRangeException(nameof(limit));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            var (floor, high) = ActivityBounds(db, tx);
            var entries = new List<MonitorActivityEntry>();
            using var query = session is null
                ? Command(db, tx, "SELECT sequence,scope,length(payload),payload,mac FROM monitor_activity WHERE sequence>$a ORDER BY sequence LIMIT $l", ("$a", after), ("$l", limit))
                : Command(db, tx, "SELECT sequence,scope,length(payload),payload,mac FROM monitor_activity WHERE scope=$s AND sequence>$a ORDER BY sequence LIMIT $l",
                    ("$s", Scope(session)), ("$a", after), ("$l", limit));
            using var row = query.ExecuteReader();
            while (row.Read())
            {
                if (row.GetInt64(2) is < 1 or > MaxActivityPayload)
                    throw new InvalidDataException("Invalid monitor activity size.");
                var payload = (byte[])row.GetValue(3);
                Authenticate((byte[])row.GetValue(4), Tag(row.GetString(1), "activity", payload));
                var activity = JsonSerializer.Deserialize<MonitorActivity>(payload) ?? throw new InvalidDataException("Missing monitor activity.");
                if (Scope(activity.Session) != row.GetString(1) || !Enum.IsDefined(activity.Signal))
                    throw new InvalidDataException("Invalid monitor activity scope.");
                entries.Add(new(row.GetInt64(0), activity));
            }
            return new(floor, high, entries.Count == limit ? entries[^1].Sequence : Math.Max(after, high), entries.AsReadOnly());
        }
    }

    /// <summary>Deletes everything that this store derived for one session. Returns false when it
    /// holds nothing. The caller also removes provider journals and stops the feed, or the
    /// session is projected again from them.</summary>
    public bool Delete(SessionKey session)
    {
        var scope = Scope(session);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            int removed = 0;
            foreach (var table in (string[])["monitor_session", "monitor_feed", "monitor_seen", "monitor_page", "monitor_activity"])
            {
                using var delete = Command(db, tx, $"DELETE FROM {table} WHERE scope=$s", ("$s", scope));
                removed += delete.ExecuteNonQuery();
            }
            tx.Commit();
            return removed != 0;
        }
    }

    public SessionMonitorView Read(SessionKey session, DateTimeOffset now, TimeSpan staleAfter) =>
        SessionProjection.View(ReadState(session), now, staleAfter);

    public MonitorCommit Apply(MonitorPage page, DateTimeOffset observedAt, bool historical = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(page);
        ArgumentNullException.ThrowIfNull(page.Feed);
        if (page.After < 0 || page.Next <= page.After || page.Events is null ||
            page.Events.Count > MaxEventsPerPage || observedAt == default)
            throw new ArgumentException("Bounded committed page with advancing position required.");
        // Snapshot caller-owned collections before validating or entering the transaction.
        page = page with { Events = page.Events.ToArray() };
        if (page.Events.Any(e => e is null || e.Id is null || !Enum.IsDefined(e.Signal)))
            throw new ArgumentException("Normalized events required.");
        var scope = Scope(page.Session);
        var digest = Tag(scope, "page", JsonSerializer.SerializeToUtf8Bytes(page));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            long position = Position(db, tx, scope, page.Feed);
            var state = Load(db, tx, page.Session, position > 0);
            if (position != page.After)
            {
                using var replay = Command(db, tx,
                    "SELECT digest FROM monitor_page WHERE scope=$s AND feed=$f AND start=$a AND end=$e",
                    ("$s", scope), ("$f", page.Feed.ToString()), ("$a", page.After), ("$e", page.Next));
                if (position >= page.Next && replay.ExecuteScalar() is byte[] prior && Equal(prior, digest))
                    return MonitorCommit.Replayed;
                throw new InvalidOperationException("Stale or conflicting monitor page; reread the durable position.");
            }
            if (Count(db, tx, "SELECT count(*) FROM monitor_page WHERE scope=$s", scope) >= MaxEventsPerSession)
                throw new InvalidOperationException("Monitor receipt capacity reached; archive before continuing.");
            if (position == 0 && Count(db, tx, "SELECT count(*) FROM monitor_feed WHERE scope=$s", scope) >= 128)
                throw new InvalidOperationException("Monitor feed capacity reached.");
            long seen = Count(db, tx, "SELECT count(*) FROM monitor_seen WHERE scope=$s", scope);
            foreach (var observation in page.Events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var fingerprint = Tag(scope, "event", JsonSerializer.SerializeToUtf8Bytes(observation));
                using var existing = Command(db, tx, "SELECT digest FROM monitor_seen WHERE scope=$s AND id=$i",
                    ("$s", scope), ("$i", observation.Id.ToString()));
                if (existing.ExecuteScalar() is byte[] previous)
                {
                    if (!Equal(previous, fingerprint))
                        throw new InvalidDataException("Conflicting monitor event identity.");
                    continue;
                }
                if (++seen > MaxEventsPerSession)
                    throw new InvalidOperationException("Monitor event capacity reached.");
                state = SessionProjection.Apply(state, page.Feed, observation, observedAt, historical);
                using var remember = Command(db, tx, "INSERT INTO monitor_seen VALUES($s,$i,$d)",
                    ("$s", scope), ("$i", observation.Id.ToString()), ("$d", fingerprint));
                remember.ExecuteNonQuery();
                var activity = JsonSerializer.SerializeToUtf8Bytes(new MonitorActivity(page.Session, observation.Signal,
                    observation.SourceAt, observedAt, historical, observation.CallId, observation.Tool, observation.Paths));
                if (activity.Length > MaxActivityPayload)
                    throw new InvalidOperationException("Monitor activity payload exceeds its budget.");
                using var record = Command(db, tx, "INSERT INTO monitor_activity(scope,payload,mac) VALUES($s,$p,$m)",
                    ("$s", scope), ("$p", activity), ("$m", Tag(scope, "activity", activity)));
                record.ExecuteNonQuery();
            }
            var payload = JsonSerializer.SerializeToUtf8Bytes(state);
            if (payload.Length > MaxPayload)
                throw new InvalidOperationException("Monitor projection capacity reached.");
            using (var present = Command(db, tx, "SELECT 1 FROM monitor_session WHERE scope=$s", ("$s", scope)))
                if (present.ExecuteScalar() is null && Count(db, tx, "SELECT count(*) FROM monitor_session", scope) >= MaxSessions)
                    throw new InvalidOperationException("Monitor session capacity reached.");
            using (var save = Command(db, tx,
                "INSERT INTO monitor_session VALUES($s,$p,$m) ON CONFLICT(scope) DO UPDATE SET payload=$p,mac=$m",
                ("$s", scope), ("$p", payload), ("$m", Tag(scope, "state", payload))))
                save.ExecuteNonQuery();
            using (var save = Command(db, tx,
                "INSERT INTO monitor_feed VALUES($s,$f,$p,$m) ON CONFLICT(scope,feed) DO UPDATE SET position=$p,mac=$m",
                ("$s", scope), ("$f", page.Feed.ToString()), ("$p", page.Next),
                ("$m", PositionTag(scope, page.Feed, page.Next))))
                save.ExecuteNonQuery();
            using (var save = Command(db, tx, "INSERT INTO monitor_page VALUES($s,$f,$a,$e,$d)",
                ("$s", scope), ("$f", page.Feed.ToString()), ("$a", page.After), ("$e", page.Next), ("$d", digest)))
                save.ExecuteNonQuery();
            var (floor, high) = ActivityBounds(db, tx);
            if (high - floor > activityRetention + PruneSlack)
            {
                using var prune = Command(db, tx, "DELETE FROM monitor_activity WHERE sequence<=$f", ("$f", high - activityRetention));
                prune.ExecuteNonQuery();
            }
            cancellationToken.ThrowIfCancellationRequested();
            commitProbe?.Invoke(false);
            tx.Commit();
            commitProbe?.Invoke(true);
            return MonitorCommit.Applied;
        }
    }

    private SessionProjectionState Load(SqliteConnection db, SqliteTransaction tx, SessionKey session, bool required = false)
    {
        var scope = Scope(session);
        using var query = Command(db, tx, "SELECT length(payload),payload,mac FROM monitor_session WHERE scope=$s", ("$s", scope));
        using var row = query.ExecuteReader();
        if (!row.Read())
        {
            if (required)
                throw new InvalidDataException("Monitor projection missing for committed position.");
            return SessionProjectionState.Discovered(session);
        }
        return ReadState(scope, row.GetInt64(0), (byte[])row.GetValue(1), (byte[])row.GetValue(2));
    }
    private SessionProjectionState ReadState(string scope, long length, byte[] payload, byte[] mac)
    {
        if (length is < 1 or > MaxPayload)
            throw new InvalidDataException("Invalid monitor state size.");
        Authenticate(mac, Tag(scope, "state", payload));
        var state = JsonSerializer.Deserialize<SessionProjectionState>(payload) ?? throw new InvalidDataException("Missing monitor state.");
        if (Scope(state.Session) != scope || state.Work is null || state.Work.Count > SessionProjection.MaxWorkItems)
            throw new InvalidDataException("Invalid monitor state scope.");
        return state;
    }
    private long Position(SqliteConnection db, SqliteTransaction tx, string scope, AtlasId feed)
    {
        ArgumentNullException.ThrowIfNull(feed);
        using var query = Command(db, tx, "SELECT position,mac FROM monitor_feed WHERE scope=$s AND feed=$f",
            ("$s", scope), ("$f", feed.ToString()));
        using var row = query.ExecuteReader();
        if (!row.Read())
            return 0;
        long position = row.GetInt64(0);
        if (position <= 0)
            throw new InvalidDataException("Invalid monitor position.");
        Authenticate((byte[])row.GetValue(1), PositionTag(scope, feed, position));
        return position;
    }
    // AUTOINCREMENT never reuses a sequence, so the floor is the last pruned or deleted-from-front row.
    private static (long Floor, long High) ActivityBounds(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = Command(db, tx, """
            SELECT (SELECT min(sequence) FROM monitor_activity),
                   coalesce((SELECT seq FROM sqlite_sequence WHERE name='monitor_activity'),0)
            """);
        using var row = query.ExecuteReader();
        row.Read();
        long high = row.GetInt64(1);
        return (row.IsDBNull(0) ? high : row.GetInt64(0) - 1, high);
    }
    private static long Count(SqliteConnection db, SqliteTransaction tx, string sql, string scope)
    {
        using var query = Command(db, tx, sql, ("$s", scope));
        return Convert.ToInt64(query.ExecuteScalar());
    }
    private static string Scope(SessionKey session)
    {
        ArgumentNullException.ThrowIfNull(session);
        return $"{session.DeviceId}|{session.ProjectId}|{session.Provider}|{session.SessionId}";
    }
    private byte[] PositionTag(string scope, AtlasId feed, long position) =>
        Tag(scope, "position", JsonSerializer.SerializeToUtf8Bytes(new { feed, position }));
    private byte[] Tag(string scope, string kind, ReadOnlySpan<byte> payload)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hash.AppendData(Encoding.UTF8.GetBytes(scope + "|" + kind + "|"));
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
    private static bool Equal(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);
    private static void Authenticate(byte[] actual, byte[] expected)
    { if (!Equal(actual, expected)) throw new InvalidDataException("Monitor authentication failed."); }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        {
            db.Open();
            using var settings = db.CreateCommand();
            settings.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;";
            settings.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql,
        params (string Name, object Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
    public void Dispose()
    {
        lock (gate)
        { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(key); }
    }
}
