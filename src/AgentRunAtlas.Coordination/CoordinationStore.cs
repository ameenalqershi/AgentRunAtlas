using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentRunAtlas.Graph;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Coordination;

/// <param name="code">Stable code, such as task-leased or revision-stale.</param>
public sealed class CoordinationException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public enum TaskState { Open, Completed, Cancelled }
/// <param name="Agent">Name that the holder gave. Atlas cannot prove which agent used it.</param>
public sealed record TaskLease(string Agent, DateTimeOffset AcquiredAt, DateTimeOffset ExpiresAt);
/// <param name="Scope">Path patterns that the holder may change.</param>
/// <param name="Revision">Grows with every change. A writer states the revision that it read.</param>
/// <param name="Lease">Null when no lease is valid now.</param>
public sealed record CoordinatedTask(string Id, string Title, IReadOnlyList<string> Scope, TaskState State, long Revision, TaskLease? Lease, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);
/// <param name="Token">Shown once. Only its digest is stored.</param>
public sealed record LeaseGrant(CoordinatedTask Task, string Token);
public sealed record AuditEntry(long Sequence, DateTimeOffset At, string Event, string Subject, string Actor, string? Detail);
public sealed record AuditPage(IReadOnlyList<AuditEntry> Entries, bool Intact);

/// <summary>Tasks, leases, handoffs, approvals and their audit record for one project. Each operation
/// and its audit entry commit together. Nothing here starts an agent.</summary>
public sealed partial class CoordinationStore
{
    public const int MaxTasks = 2000, MaxScope = 50;
    public static readonly TimeSpan MinLease = TimeSpan.FromMinutes(1), MaxLease = TimeSpan.FromHours(12);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string connection;
    private readonly byte[] key;
    private readonly TimeProvider clock;

    public CoordinationStore(string privateDatabase, ReadOnlySpan<byte> ownerKey, Guid project, TimeProvider? clock = null)
    {
        if (!Path.IsPathFullyQualified(privateDatabase) || ownerKey.Length != 32 || project == Guid.Empty)
            throw new ArgumentException("Private absolute database, project and 32-byte owner key required.");
        this.clock = clock ?? TimeProvider.System;
        key = HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes($"atlas-coordination-v1|{project:D}"));
        connection = new SqliteConnectionStringBuilder { DataSource = privateDatabase, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        Execute(db, null, """
            CREATE TABLE IF NOT EXISTS task(id TEXT PRIMARY KEY,title TEXT NOT NULL,scope TEXT NOT NULL,state INTEGER NOT NULL,revision INTEGER NOT NULL,agent TEXT,token TEXT,acquired INTEGER,expires INTEGER,created INTEGER NOT NULL,updated INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS handoff(id TEXT PRIMARY KEY,task TEXT NOT NULL,revision INTEGER NOT NULL,state INTEGER NOT NULL,offered INTEGER NOT NULL,content TEXT NOT NULL,accepted_by TEXT,accepted INTEGER);
            CREATE INDEX IF NOT EXISTS handoff_task ON handoff(task,offered);
            CREATE TABLE IF NOT EXISTS allowed_action(kind TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS proposal(id TEXT PRIMARY KEY,task TEXT NOT NULL,revision INTEGER NOT NULL,state INTEGER NOT NULL,content TEXT NOT NULL,digest TEXT NOT NULL,proposed INTEGER NOT NULL,decided INTEGER,expires INTEGER,result TEXT);
            CREATE TABLE IF NOT EXISTS audit(sequence INTEGER PRIMARY KEY,at INTEGER NOT NULL,event TEXT NOT NULL,subject TEXT NOT NULL,actor TEXT NOT NULL,detail TEXT,mac BLOB NOT NULL);
            """);
    }

    public CoordinatedTask Add(string id, string title, IReadOnlyList<string> scope)
    {
        if (!TaskPattern().IsMatch(id))
            throw new CoordinationException("task-id-invalid", "A task identifier uses letters, digits and . _ : - only.");
        Line(title, 200, "title");
        ValidateScope(scope);
        return Write((db, tx) =>
        {
            if (Find(db, tx, id) is not null)
                throw new CoordinationException("task-exists", $"Task {id} already exists.");
            if (Scalar(db, tx, "SELECT count(*) FROM task") >= MaxTasks)
                throw new CoordinationException("task-capacity", "This project has too many tasks.");
            Execute(db, tx, "INSERT INTO task(id,title,scope,state,revision,created,updated) VALUES($i,$t,$s,0,1,$n,$n)", ("$i", id), ("$t", title), ("$s", JsonSerializer.Serialize(scope, Json)), ("$n", Now));
            Audit(db, tx, "task.added", id, "owner", string.Join(' ', scope));
            return Get(db, tx, id);
        });
    }

    /// <summary>Changes the title or scope. The holder's lease stays valid, but a handoff or approval
    /// that was made for the earlier revision does not.</summary>
    public CoordinatedTask Update(string id, long revision, string? title, IReadOnlyList<string>? scope)
    {
        if (title is not null)
            Line(title, 200, "title");
        if (scope is not null)
            ValidateScope(scope);
        return Write((db, tx) =>
        {
            var task = Current(db, tx, id, revision);
            Execute(db, tx, "UPDATE task SET title=$t,scope=$s,revision=revision+1,updated=$n WHERE id=$i", ("$i", id), ("$t", title ?? task.Title), ("$s", JsonSerializer.Serialize(scope ?? task.Scope, Json)), ("$n", Now));
            if (scope is not null && task.Lease is not null)
                RefuseOverlap(db, tx, id, scope);
            Audit(db, tx, "task.changed", id, "owner", null);
            return Get(db, tx, id);
        });
    }

    public CoordinatedTask Close(string id, long revision, TaskState state, string actor)
    {
        if (state == TaskState.Open)
            throw new ArgumentOutOfRangeException(nameof(state));
        return Write((db, tx) =>
        {
            _ = Current(db, tx, id, revision);
            CloseTask(db, tx, id, state, actor);
            return Get(db, tx, id);
        });
    }
    private void CloseTask(SqliteConnection db, SqliteTransaction tx, string id, TaskState state, string actor)
    {
        Execute(db, tx, "UPDATE task SET state=$s,revision=revision+1,agent=NULL,token=NULL,acquired=NULL,expires=NULL,updated=$n WHERE id=$i", ("$i", id), ("$s", (int)state), ("$n", Now));
        Audit(db, tx, state == TaskState.Completed ? "task.completed" : "task.cancelled", id, actor, null);
    }

    public IReadOnlyList<CoordinatedTask> Tasks()
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT id,title,scope,state,revision,agent,acquired,expires,created,updated FROM task ORDER BY state,id");
        using var row = query.ExecuteReader();
        var tasks = new List<CoordinatedTask>();
        while (row.Read())
            tasks.Add(ReadTask(row));
        return tasks;
    }

    /// <summary>Gives one agent a time-limited lease. It is refused while another lease of this task, or
    /// of a task with an overlapping scope, is valid.</summary>
    public LeaseGrant Claim(string id, string agent, TimeSpan duration, long? revision = null)
    {
        Line(agent, 80, "agent");
        CheckDuration(duration);
        return Write((db, tx) =>
        {
            var task = Current(db, tx, id, revision);
            if (task.Lease is { } lease)
                throw new CoordinationException("task-leased", $"{lease.Agent} holds {id} until {lease.ExpiresAt:u}.");
            return Grant(db, tx, task, agent, duration, "lease.claimed");
        });
    }

    public CoordinatedTask Renew(string id, string token, TimeSpan duration)
    {
        CheckDuration(duration);
        return Write((db, tx) =>
        {
            var task = Held(db, tx, id, token);
            Execute(db, tx, "UPDATE task SET expires=$e WHERE id=$i", ("$i", id), ("$e", Now + (long)duration.TotalMilliseconds));
            Audit(db, tx, "lease.renewed", id, task.Lease!.Agent, null);
            return Get(db, tx, id);
        });
    }

    public CoordinatedTask Release(string id, string token) => Write((db, tx) =>
    {
        var task = Held(db, tx, id, token);
        Execute(db, tx, "UPDATE task SET agent=NULL,token=NULL,acquired=NULL,expires=NULL,revision=revision+1,updated=$n WHERE id=$i", ("$i", id), ("$n", Now));
        Audit(db, tx, "lease.released", id, task.Lease!.Agent, null);
        return Get(db, tx, id);
    });

    /// <summary>Paths that are outside the task's scope. A refused path is recorded in the audit.</summary>
    public IReadOnlyList<string> OutsideScope(string id, string token, IReadOnlyCollection<string> paths) => Write((db, tx) =>
    {
        if (paths.Count is 0 or > 1000 || paths.Any(p => !IsProjectPath(p)))
            throw new CoordinationException("path-invalid", "Use paths inside the project, with / between names.");
        var task = Held(db, tx, id, token);
        var patterns = task.Scope.Select(s => new GlobPattern(s)).ToArray();
        string[] outside = [.. paths.Where(p => !patterns.Any(g => g.IsMatch(p)))];
        if (outside.Length != 0)
            Audit(db, tx, "scope.violation", id, task.Lease!.Agent, string.Join(' ', outside.Take(10)));
        return outside;
    });

    public AuditPage ReadAudit(int limit = 200)
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT sequence,at,event,subject,actor,detail,mac FROM audit ORDER BY sequence");
        using var row = query.ExecuteReader();
        var entries = new Queue<AuditEntry>();
        byte[] previous = [];
        bool intact = true;
        long expected = 1;
        while (row.Read())
        {
            var entry = new AuditEntry(row.GetInt64(0), Time(row.GetInt64(1)), row.GetString(2), row.GetString(3), row.GetString(4), row.IsDBNull(5) ? null : row.GetString(5));
            var mac = row.GetValue(6) as byte[] ?? [];
            intact &= entry.Sequence == expected++ && CryptographicOperations.FixedTimeEquals(mac, Link(previous, entry));
            previous = mac;
            entries.Enqueue(entry);
            if (entries.Count > limit)
                entries.Dequeue();
        }
        return new([.. entries.Reverse()], intact);
    }

    private LeaseGrant Grant(SqliteConnection db, SqliteTransaction tx, CoordinatedTask task, string agent, TimeSpan duration, string audit)
    {
        RefuseOverlap(db, tx, task.Id, task.Scope);
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        Execute(db, tx, "UPDATE task SET agent=$a,token=$t,acquired=$n,expires=$e,revision=revision+1,updated=$n WHERE id=$i", ("$i", task.Id), ("$a", agent), ("$t", Digest(token)), ("$n", Now), ("$e", Now + (long)duration.TotalMilliseconds));
        Audit(db, tx, audit, task.Id, agent, null);
        return new(Get(db, tx, task.Id), token);
    }
    private void RefuseOverlap(SqliteConnection db, SqliteTransaction tx, string id, IReadOnlyList<string> scope)
    {
        using var query = Command(db, tx, "SELECT id,title,scope,state,revision,agent,acquired,expires,created,updated FROM task WHERE id<>$i AND state=0 AND expires>$n", ("$i", id), ("$n", Now));
        using var row = query.ExecuteReader();
        while (row.Read())
            if (ReadTask(row) is var other && other.Scope.Any(o => scope.Any(s => MayOverlap(o, s))))
                throw new CoordinationException("scope-overlap", $"{other.Lease!.Agent} holds {other.Id}, whose scope overlaps this task.");
    }
    /// <summary>Compares the fixed path before the first wildcard; a pattern without a wildcard covers a
    /// whole directory. Two patterns can only match one path when one fixed part starts the other, so
    /// this may refuse too much but never too little.</summary>
    internal static bool MayOverlap(string a, string b)
    {
        string x = Fixed(a), y = Fixed(b);
        return x.StartsWith(y, StringComparison.Ordinal) || y.StartsWith(x, StringComparison.Ordinal);
        static string Fixed(string pattern) => pattern.IndexOfAny(['*', '?']) is >= 0 and var i ? pattern[..i] : pattern.TrimEnd('/') + "/";
    }

    private CoordinatedTask Held(SqliteConnection db, SqliteTransaction tx, string id, string token)
    {
        var task = Get(db, tx, id);
        // An expired lease is gone even when nobody else took the task: its holder must claim it again.
        if (task.Lease is null || Scalar(db, tx, "SELECT count(*) FROM task WHERE id=$i AND token=$t", ("$i", id), ("$t", Digest(token))) != 1)
            throw new CoordinationException("lease-invalid", $"This lease of {id} is not valid. It expired, was released or belongs to another holder.");
        return task;
    }
    private CoordinatedTask Current(SqliteConnection db, SqliteTransaction tx, string id, long? revision)
    {
        var task = Get(db, tx, id);
        if (task.State != TaskState.Open)
            throw new CoordinationException("task-closed", $"Task {id} is {task.State.ToString().ToLowerInvariant()}.");
        return revision is null || revision == task.Revision ? task : throw new CoordinationException("revision-stale", $"Task {id} is at revision {task.Revision}, not {revision}. Read it again.");
    }
    private CoordinatedTask Get(SqliteConnection db, SqliteTransaction? tx, string id) => Find(db, tx, id) ?? throw new CoordinationException("task-not-found", $"No task {id} exists.");
    private CoordinatedTask? Find(SqliteConnection db, SqliteTransaction? tx, string id)
    {
        using var query = Command(db, tx, "SELECT id,title,scope,state,revision,agent,acquired,expires,created,updated FROM task WHERE id=$i", ("$i", id));
        using var row = query.ExecuteReader();
        return row.Read() ? ReadTask(row) : null;
    }
    private CoordinatedTask ReadTask(SqliteDataReader row) => new(row.GetString(0), row.GetString(1), JsonSerializer.Deserialize<string[]>(row.GetString(2), Json)!, (TaskState)row.GetInt32(3), row.GetInt64(4),
        !row.IsDBNull(7) && row.GetInt64(7) > Now ? new(row.GetString(5), Time(row.GetInt64(6)), Time(row.GetInt64(7))) : null, Time(row.GetInt64(8)), Time(row.GetInt64(9)));

    private void Audit(SqliteConnection db, SqliteTransaction tx, string name, string subject, string actor, string? detail)
    {
        detail = detail is { Length: > 1000 } ? detail[..1000] : detail;
        byte[] previous = [];
        long sequence = 1;
        using (var last = Command(db, tx, "SELECT sequence,mac FROM audit ORDER BY sequence DESC LIMIT 1"))
        using (var row = last.ExecuteReader())
            if (row.Read())
                (sequence, previous) = (row.GetInt64(0) + 1, row.GetValue(1) as byte[] ?? []);
        var entry = new AuditEntry(sequence, Time(Now), name, subject, actor, detail);
        Execute(db, tx, "INSERT INTO audit VALUES($s,$a,$e,$u,$c,$d,$m)", ("$s", sequence), ("$a", entry.At.ToUnixTimeMilliseconds()), ("$e", name), ("$u", subject), ("$c", actor), ("$d", (object?)detail ?? DBNull.Value), ("$m", Link(previous, entry)));
    }
    private byte[] Link(byte[] previous, AuditEntry entry) => HMACSHA256.HashData(key, (byte[])[.. previous, .. JsonSerializer.SerializeToUtf8Bytes(entry, Json)]);

    internal static bool IsProjectPath(string path) => path is { Length: > 0 and <= 1024 } && path[0] != '/' && !path.Contains('\\') && !path.Contains(':') && !path.Any(char.IsControl) && path.Split('/').All(s => s is not ("" or "." or ".."));
    private static void ValidateScope(IReadOnlyList<string> scope)
    {
        if (scope.Count is 0 or > MaxScope || scope.Any(s => !IsProjectPath(s.EndsWith('/') ? s[..^1] : s)))
            throw new CoordinationException("scope-invalid", "A task needs 1 to 50 path patterns inside the project, for example src/api/**.");
        try
        {
            foreach (var pattern in scope)
                _ = new GlobPattern(pattern);
        }
        catch (ArgumentException) { throw new CoordinationException("scope-invalid", "A scope pattern is not valid."); }
    }
    private static void CheckDuration(TimeSpan duration)
    {
        if (duration < MinLease || duration > MaxLease)
            throw new CoordinationException("duration-invalid", "A lease lasts from 1 minute to 12 hours.");
    }
    /// <summary>One line of plain text without anything that looks like a credential.</summary>
    internal static string Line(string? value, int max, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > max || value.Any(char.IsControl))
            throw new CoordinationException("text-invalid", $"The {name} must be one line of 1 to {max} characters.");
        return SecretPattern().IsMatch(value) ? throw new CoordinationException("secret-refused", $"The {name} looks like it contains a credential. Refer to it by name instead.") : value;
    }
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,79}\\z")]
    internal static partial Regex TaskPattern();
    [GeneratedRegex(@"-----BEGIN|\bgh[pousr]_[A-Za-z0-9]{20,}|\bgithub_pat_|\bsk-[A-Za-z0-9_-]{16,}|\bAKIA[0-9A-Z]{16}\b|\bxox[abprs]-|\beyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.|(?i:\b(?:password|passwd|secret|api[_-]?key|access[_-]?token)\s*[=:]\s*\S{6,})", RegexOptions.CultureInvariant)]
    private static partial Regex SecretPattern();

    private T Write<T>(Func<SqliteConnection, SqliteTransaction, T> change)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var result = change(db, tx);
        tx.Commit();
        return result;
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        {
            db.Open();
            Execute(db, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;");
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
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
    private static int Execute(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object)[] values)
    {
        using var command = Command(db, tx, sql, values);
        return command.ExecuteNonQuery();
    }
    private static long Scalar(SqliteConnection db, SqliteTransaction tx, string sql, params (string, object)[] values)
    {
        using var command = Command(db, tx, sql, values);
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }
    private long Now => clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static DateTimeOffset Time(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);
    private static string Digest(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
