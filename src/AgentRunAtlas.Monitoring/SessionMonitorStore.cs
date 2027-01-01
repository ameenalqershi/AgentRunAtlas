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

/// <summary>Private local metadata storage. Projection, deduplication and consumer
/// checkpoint are committed together. A caller must supply a committed provider page.</summary>
public sealed class SessionMonitorStore : IDisposable
{
    public const int MaxEventsPerPage = 1024, MaxEventsPerSession = 32768, MaxSessions = 4096;
    private const int MaxPayload = 512 * 1024;
    private readonly string connection;
    private readonly byte[] key;
    private readonly object gate = new();
    private readonly Action<bool>? commitProbe;
    private bool disposed;

    public SessionMonitorStore(string privateDatabase, ReadOnlySpan<byte> ownerKey)
        : this(privateDatabase, ownerKey, null) { }

    internal SessionMonitorStore(string privateDatabase, ReadOnlySpan<byte> ownerKey, Action<bool>? commitProbe)
    {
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
        if (row.GetInt64(0) is < 1 or > MaxPayload)
            throw new InvalidDataException("Invalid monitor state size.");
        var payload = (byte[])row.GetValue(1);
        Authenticate((byte[])row.GetValue(2), Tag(scope, "state", payload));
        var state = JsonSerializer.Deserialize<SessionProjectionState>(payload) ?? throw new InvalidDataException("Missing monitor state.");
        if (state.Session != session || state.Work is null || state.Work.Count > SessionProjection.MaxWorkItems)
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
