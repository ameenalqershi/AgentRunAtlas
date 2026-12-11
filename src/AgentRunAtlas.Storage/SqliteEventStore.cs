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
        if (!Enum.IsDefined(provider)) throw new ArgumentOutOfRangeException(nameof(provider));
        (DeviceId, ProjectId, Provider, Generation) = (deviceId, projectId, provider, generation);
    }
    internal string Key => FormattableString.Invariant($"{DeviceId}|{ProjectId}|{(int)Provider}|{Generation}");
    internal bool Contains(EventKey key) => key.SourceId == Generation && key.Session.DeviceId == DeviceId &&
        key.Session.ProjectId == ProjectId && key.Session.Provider == Provider;
}

public enum CommitStatus { Committed, Replayed, StaleCursor, ConflictingReplay }
public sealed record CommitResult(CommitStatus Status, long PersistedCursor);

/// <summary>First storage slice. Caller must authorize the source, supply normalized metadata,
/// and account for all source bytes before commit. Rejection receipts and reader wiring are pending.
/// The local database path must be provisioned in a private, trusted directory.</summary>
public sealed class SqliteEventStore
{
    private const int MaxEvents = 1024;
    private readonly string connectionString;

    public SqliteEventStore(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        if (!Path.IsPathFullyQualified(databasePath)) throw new ArgumentException("A trusted absolute database path is required.");
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath, Pooling = false, Mode = SqliteOpenMode.ReadWriteCreate, DefaultTimeout = 5
        }.ToString();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var version = Command(db, tx, "PRAGMA user_version;");
        var value = Convert.ToInt32(version.ExecuteScalar());
        if (value == 0)
        {
            using var schema = Command(db, tx, """
                CREATE TABLE cursors (scope TEXT PRIMARY KEY, position INTEGER NOT NULL CHECK(position >= 0));
                CREATE TABLE events (event_key TEXT PRIMARY KEY, scope TEXT NOT NULL, session_id TEXT NOT NULL, position INTEGER NOT NULL, payload BLOB NOT NULL);
                CREATE TABLE session_counts (scope TEXT NOT NULL, session_id TEXT NOT NULL, event_count INTEGER NOT NULL, PRIMARY KEY(scope, session_id));
                CREATE TABLE batches (scope TEXT NOT NULL, start INTEGER NOT NULL, end INTEGER NOT NULL, fingerprint BLOB NOT NULL, PRIMARY KEY(scope, start, end));
                PRAGMA user_version = 1;
                """);
            schema.ExecuteNonQuery();
        }
        else if (value != 1) throw new InvalidOperationException("Unsupported storage schema.");
        tx.Commit();
    }

    public long GetCursor(SourceScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        using var db = Open();
        return ReadCursor(db, null, scope.Key);
    }

    public long GetSessionEventCount(SourceScope scope, AtlasId sessionId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(sessionId);
        using var db = Open();
        using var cmd = Command(db, null, "SELECT event_count FROM session_counts WHERE scope=$s AND session_id=$i;", ("$s",scope.Key),("$i",sessionId.ToString()));
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    public CommitResult Commit(SourceScope scope, long expectedCursor, long nextCursor, IReadOnlyList<AgentEvent> events)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(events);
        if (expectedCursor < 0 || nextCursor <= expectedCursor) throw new ArgumentException("Invalid source range.");
        if (events.Count is < 1 or > MaxEvents) throw new ArgumentException("Batch event count outside bounds.");
        var snapshot = events.ToArray();
        if (snapshot.Length is < 1 or > MaxEvents) throw new ArgumentException("Batch event count outside bounds.");
        long previous = -1;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var rows = new List<(AgentEvent Event, byte[] Payload)>(snapshot.Length);
        foreach (var value in snapshot)
        {
            if (value is null || !scope.Contains(value.Key) || value.Key.Position < expectedCursor ||
                value.Key.Position >= nextCursor || value.Key.Position <= previous)
                throw new ArgumentException("Event identity, order or position is outside the source range.");
            previous = value.Key.Position;
            var dto = EventNormalizer.ToContract(value);
            var payload = EventJson.Serialize(dto);
            if (payload.Length > EventJson.MaxBytes) throw new ArgumentException("Metadata exceeds storage bound.");
            // Retry may use a new ingestion clock. The first committed ingestion timestamp wins.
            hash.AppendData(EventJson.Serialize(dto with { IngestedAt = DateTimeOffset.UnixEpoch }));
            hash.AppendData(new byte[] { 10 });
            rows.Add((value, payload));
        }
        var fingerprint = hash.GetHashAndReset();
        var key = scope.Key;
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var cursor = ReadCursor(db, tx, key);
        using (var lookup = Command(db, tx, "SELECT fingerprint FROM batches WHERE scope=$s AND start=$a AND end=$b;",
                   ("$s",key),("$a",expectedCursor),("$b",nextCursor)))
        {
            if (lookup.ExecuteScalar() is byte[] stored)
                return new(CryptographicOperations.FixedTimeEquals(stored, fingerprint) ? CommitStatus.Replayed : CommitStatus.ConflictingReplay, cursor);
        }
        if (cursor != expectedCursor) return new(CommitStatus.StaleCursor, cursor);
        foreach (var (value, payload) in rows)
        {
            var session = value.Key.Session.SessionId.ToString();
            using var insert = Command(db, tx, "INSERT INTO events VALUES ($k,$s,$i,$p,$v);",
                ("$k",value.Key.DedupeKey),("$s",key),("$i",session),("$p",value.Key.Position),("$v",payload));
            insert.ExecuteNonQuery();
            using var projection = Command(db, tx, """
                INSERT INTO session_counts VALUES ($s,$i,1)
                ON CONFLICT(scope,session_id) DO UPDATE SET event_count=event_count+1;
                """,("$s",key),("$i",session));
            projection.ExecuteNonQuery();
        }
        using (var receipt = Command(db, tx, "INSERT INTO batches VALUES ($s,$a,$b,$f);",
            ("$s",key),("$a",expectedCursor),("$b",nextCursor),("$f",fingerprint)))
            receipt.ExecuteNonQuery();
        using (var advance = Command(db, tx, """
            INSERT INTO cursors VALUES ($s,$p)
            ON CONFLICT(scope) DO UPDATE SET position=excluded.position;
            """,("$s",key),("$p",nextCursor)))
            advance.ExecuteNonQuery();
        tx.Commit();
        return new(CommitStatus.Committed,nextCursor);
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var cmd = Command(db,null,"PRAGMA synchronous=FULL;");
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static long ReadCursor(SqliteConnection db, SqliteTransaction? tx, string key)
    {
        using var cmd = Command(db,tx,"SELECT position FROM cursors WHERE scope=$s;",("$s",key));
        return Convert.ToInt64(cmd.ExecuteScalar() ?? 0L);
    }

    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name,value) in values) cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }
}
