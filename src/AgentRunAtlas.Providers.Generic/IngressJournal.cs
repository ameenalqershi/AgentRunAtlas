using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Providers.Generic;

public enum IngressCommit { Committed, Replayed, Conflict, Capacity }
public sealed record IngressPage(long Next, IReadOnlyList<MonitorEvent> Events);

/// <summary>Durable queue of accepted, already normalized observations for one project. An event is
/// acknowledged only after its commit. The same event identity is stored once.</summary>
public sealed class IngressJournal : IDisposable
{
    public const int DefaultCapacity = 200_000, MaxPage = 256;
    private const int MaxPayload = 4096;
    private readonly string connection;
    private readonly byte[] key;
    private readonly AtlasId device, project;
    private readonly int capacity;
    private readonly object gate = new();
    private bool disposed;

    public IngressJournal(string privateDatabase, AtlasId device, AtlasId project, ReadOnlySpan<byte> ownerKey, int capacity = DefaultCapacity)
    {
        ArgumentNullException.ThrowIfNull(device);
        ArgumentNullException.ThrowIfNull(project);
        if (!Path.IsPathFullyQualified(privateDatabase) || ownerKey.Length != 32 || capacity is < 1 or > 1_000_000)
            throw new ArgumentException("Private absolute database, 32-byte owner key and bounded capacity required.");
        (this.device, this.project, this.capacity) = (device, project, capacity);
        key = HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes($"atlas-ingress-journal-v1|{device}|{project}"));
        SourceBinding = Convert.ToHexString(HMACSHA256.HashData(key, "feed"u8));
        connection = new SqliteConnectionStringBuilder { DataSource = privateDatabase, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var schema = Command(db, null, """
            CREATE TABLE IF NOT EXISTS ingress_event(sequence INTEGER PRIMARY KEY AUTOINCREMENT,session TEXT NOT NULL,id TEXT NOT NULL,
                payload BLOB NOT NULL,mac BLOB NOT NULL,UNIQUE(session,id));
            CREATE INDEX IF NOT EXISTS ingress_event_session ON ingress_event(session,sequence);
            """);
        schema.ExecuteNonQuery();
    }

    public string SourceBinding { get; }

    public IngressCommit Append(IngressObservation observation)
    {
        ArgumentNullException.ThrowIfNull(observation);
        var session = Scope(observation.Session);
        var payload = JsonSerializer.SerializeToUtf8Bytes(observation.Event);
        if (payload.Length > MaxPayload)
            throw new ArgumentException("Observation exceeds its budget.");
        var tag = Tag(session, payload);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using (var existing = Command(db, tx, "SELECT payload FROM ingress_event WHERE session=$s AND id=$i", ("$s", session), ("$i", observation.Event.Id.ToString())))
                if (existing.ExecuteScalar() is byte[] prior)
                    return Same(prior, observation.Event) ? IngressCommit.Replayed : IngressCommit.Conflict;
            using (var count = Command(db, tx, "SELECT count(*) FROM ingress_event"))
                if (Convert.ToInt64(count.ExecuteScalar()) >= capacity)
                    return IngressCommit.Capacity;
            using (var insert = Command(db, tx, "INSERT INTO ingress_event(session,id,payload,mac) VALUES($s,$i,$p,$m)",
                ("$s", session), ("$i", observation.Event.Id.ToString()), ("$p", payload), ("$m", tag)))
                insert.ExecuteNonQuery();
            tx.Commit();
            return IngressCommit.Committed;
        }
    }

    public IReadOnlyList<SessionKey> ReadSessions()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var query = Command(db, null, "SELECT DISTINCT session FROM ingress_event ORDER BY session LIMIT 4096");
            using var row = query.ExecuteReader();
            var sessions = new List<SessionKey>();
            while (row.Read())
            {
                var parts = row.GetString(0).Split('|');
                if (parts.Length != 2 || !Enum.TryParse<AgentProvider>(parts[0], out var provider) || !Enum.IsDefined(provider))
                    throw new InvalidDataException("Invalid ingress session.");
                sessions.Add(new(device, project, provider, AtlasId.Parse(parts[1])));
            }
            return sessions;
        }
    }

    public IngressPage ReadCommitted(SessionKey session, long after, int limit = MaxPage)
    {
        if (after < 0 || limit is < 1 or > MaxPage)
            throw new ArgumentOutOfRangeException(nameof(limit));
        var scope = Scope(session);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var query = Command(db, null, "SELECT sequence,length(payload),payload,mac FROM ingress_event WHERE session=$s AND sequence>$a ORDER BY sequence LIMIT $l",
                ("$s", scope), ("$a", after), ("$l", limit));
            using var row = query.ExecuteReader();
            var events = new List<MonitorEvent>();
            long next = after;
            while (row.Read())
            {
                if (row.GetInt64(1) is < 1 or > MaxPayload)
                    throw new InvalidDataException("Invalid ingress size.");
                var payload = (byte[])row.GetValue(2);
                if (!CryptographicOperations.FixedTimeEquals((byte[])row.GetValue(3), Tag(scope, payload)))
                    throw new InvalidDataException("Ingress authentication failed.");
                events.Add(JsonSerializer.Deserialize<MonitorEvent>(payload) ?? throw new InvalidDataException("Missing ingress event."));
                next = row.GetInt64(0);
            }
            return new(next, events);
        }
    }

    public int Delete(SessionKey session)
    {
        var scope = Scope(session);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var delete = Command(db, null, "DELETE FROM ingress_event WHERE session=$s", ("$s", scope));
            return delete.ExecuteNonQuery();
        }
    }

    // A retry may carry a new delivery time for the same call; only its meaning must match.
    private static bool Same(byte[] stored, MonitorEvent incoming) =>
        JsonSerializer.Deserialize<MonitorEvent>(stored) is { } prior && prior.Signal == incoming.Signal && prior.CallId == incoming.CallId &&
        prior.TurnId == incoming.TurnId && prior.Parent == incoming.Parent && prior.TaskId == incoming.TaskId && prior.TaskStatus == incoming.TaskStatus;
    private string Scope(SessionKey session)
    {
        ArgumentNullException.ThrowIfNull(session);
        if (session.DeviceId != device || session.ProjectId != project)
            throw new UnauthorizedAccessException("Ingress scope rejected.");
        return $"{session.Provider}|{session.SessionId}";
    }
    private byte[] Tag(string scope, byte[] payload)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
        hash.AppendData(Encoding.UTF8.GetBytes(scope + "|event|"));
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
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
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] values)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
    public void Dispose()
    {
        lock (gate)
        { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(key); }
    }
}
