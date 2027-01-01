using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Host;
using AgentRunAtlas.Host.State;
using AgentRunAtlas.Node;
using AgentRunAtlas.Security;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Hub.Auth;

public enum NodeState { Pending, Approved, Revoked }
public sealed record RegisteredNode(string Id, Guid Device, string Name, byte[] PublicKey, NodeState State, string Version, DateTimeOffset EnrolledAt, DateTimeOffset? LastSeenAt)
{
    public string Fingerprint => NodeSignature.Fingerprint(PublicKey);
}
/// <param name="Acknowledged">Every event up to this node sequence is committed here.</param>
public sealed record HubProjectRecord(string Id, Guid Device, string Node, long Acknowledged, long High, int Gaps, ProjectSummaryDto Summary);

/// <summary>Durable membership, positions and used nonces of one hub. Commands open the same file as
/// the running hub, so an approval or a revocation takes effect with the next request.</summary>
public sealed class NodeRegistry
{
    public const int MaxNodes = 256, MaxProjects = 1024;
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(15);
    private readonly string connection;
    private readonly TimeProvider clock;

    public NodeRegistry(AtlasState state, TimeProvider? clock = null)
    {
        this.clock = clock ?? TimeProvider.System;
        connection = new SqliteConnectionStringBuilder { DataSource = PrivateFiles.Reserve(Path.Combine(state.Home, "hub.sqlite")), Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        Execute(db, null, """
            CREATE TABLE IF NOT EXISTS node(id TEXT PRIMARY KEY,device TEXT NOT NULL,name TEXT NOT NULL,key BLOB NOT NULL UNIQUE,state INTEGER NOT NULL,version TEXT NOT NULL,enrolled INTEGER NOT NULL,seen INTEGER);
            CREATE TABLE IF NOT EXISTS code(digest TEXT PRIMARY KEY,expires INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS nonce(node TEXT NOT NULL,value TEXT NOT NULL,expires INTEGER NOT NULL,PRIMARY KEY(node,value)) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS nonce_expires ON nonce(expires);
            CREATE TABLE IF NOT EXISTS project(id TEXT PRIMARY KEY,device TEXT NOT NULL,node TEXT NOT NULL,acknowledged INTEGER NOT NULL,high INTEGER NOT NULL,gaps INTEGER NOT NULL,summary BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS deleted_session(project TEXT NOT NULL,session TEXT NOT NULL,PRIMARY KEY(project,session)) WITHOUT ROWID;
            """);
    }

    public string CreateCode()
    {
        var code = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        using var db = Open();
        var now = Now();
        Execute(db, null, "DELETE FROM code WHERE expires<=$n", ("$n", now));
        Execute(db, null, "INSERT INTO code VALUES($d,$e)", ("$d", Digest(code)), ("$e", now + (long)CodeLifetime.TotalMilliseconds));
        return code;
    }

    /// <summary>Uses a code once and records a node that waits for approval. The result is null and a
    /// stable problem code when the request is refused.</summary>
    public (RegisteredNode? Node, string? Problem) Enroll(string code, string name, Guid device, byte[] publicKey, string version)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        var now = Now();
        // The code is used up even if the rest is refused, so it cannot be tried for other values.
        bool valid = code.Length == 64 && Execute(db, tx, "DELETE FROM code WHERE digest=$d AND expires>$n", ("$d", Digest(code)), ("$n", now)) == 1;
        string? problem = !valid ? "invalid-code" :
            Scalar(db, tx, "SELECT count(*) FROM node WHERE device=$d AND state<>$r", ("$d", device.ToString("D")), ("$r", (int)NodeState.Revoked)) is > 0 ? "device-already-enrolled" :
            Scalar(db, tx, "SELECT count(*) FROM node WHERE key=$k", ("$k", publicKey)) is > 0 ? "key-already-used" :
            Scalar(db, tx, "SELECT count(*) FROM node") is >= MaxNodes ? "node-capacity" : null;
        var node = new RegisteredNode(Guid.NewGuid().ToString("N"), device, name, publicKey, NodeState.Pending, version, clock.GetUtcNow(), null);
        if (problem is null)
            Execute(db, tx, "INSERT INTO node VALUES($i,$d,$n,$k,$s,$v,$e,NULL)", ("$i", node.Id), ("$d", device.ToString("D")), ("$n", name), ("$k", publicKey),
                ("$s", (int)node.State), ("$v", version), ("$e", now));
        tx.Commit();
        return problem is null ? (node, null) : (null, problem);
    }

    public IReadOnlyList<RegisteredNode> Nodes()
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT id,device,name,key,state,version,enrolled,seen FROM node ORDER BY enrolled,id");
        using var row = query.ExecuteReader();
        var nodes = new List<RegisteredNode>();
        while (row.Read())
            nodes.Add(Node(row));
        return nodes;
    }
    public RegisteredNode? Node(string id)
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT id,device,name,key,state,version,enrolled,seen FROM node WHERE id=$i", ("$i", id));
        using var row = query.ExecuteReader();
        return row.Read() ? Node(row) : null;
    }
    private static RegisteredNode Node(SqliteDataReader row) => new(row.GetString(0), Guid.Parse(row.GetString(1)), row.GetString(2), (byte[])row.GetValue(3), (NodeState)row.GetInt32(4),
        row.GetString(5), Time(row.GetInt64(6)), row.IsDBNull(7) ? null : Time(row.GetInt64(7)));

    /// <summary>A revoked node stays revoked. It can only join again as a new node.</summary>
    public bool SetState(string id, NodeState state)
    {
        using var db = Open();
        return Execute(db, null, "UPDATE node SET state=$s WHERE id=$i AND state<>$r", ("$s", (int)state), ("$i", id), ("$r", (int)NodeState.Revoked)) == 1;
    }

    /// <summary>Records one use of a nonce. False means that the request is a replay.</summary>
    public bool UseNonce(string node, string nonce)
    {
        using var db = Open();
        var now = Now();
        Execute(db, null, "DELETE FROM nonce WHERE expires<=$n", ("$n", now));
        return Execute(db, null, "INSERT OR IGNORE INTO nonce VALUES($i,$v,$e)", ("$i", node), ("$v", nonce), ("$e", now + 2 * (long)NodeSignature.Window.TotalMilliseconds)) == 1;
    }

    public void Seen(string node, string version)
    {
        using var db = Open();
        Execute(db, null, "UPDATE node SET seen=$t,version=$v WHERE id=$i", ("$t", Now()), ("$v", version), ("$i", node));
    }

    public bool ReplaceKey(string node, byte[] publicKey)
    {
        using var db = Open();
        return Execute(db, null, "UPDATE OR IGNORE node SET key=$k WHERE id=$i AND state=$a", ("$k", publicKey), ("$i", node), ("$a", (int)NodeState.Approved)) == 1;
    }

    public IReadOnlyList<HubProjectRecord> Projects()
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT id,device,node,acknowledged,high,gaps,summary FROM project ORDER BY id");
        using var row = query.ExecuteReader();
        var projects = new List<HubProjectRecord>();
        while (row.Read())
            projects.Add(new(row.GetString(0), Guid.Parse(row.GetString(1)), row.GetString(2), row.GetInt64(3), row.GetInt64(4), row.GetInt32(5),
                JsonSerializer.Deserialize<ProjectSummaryDto>((byte[])row.GetValue(6), NodeProtocol.Json)!));
        return projects;
    }
    public void Save(HubProjectRecord project)
    {
        using var db = Open();
        Execute(db, null, "INSERT INTO project VALUES($i,$d,$n,$a,$h,$g,$s) ON CONFLICT(id) DO UPDATE SET device=$d,node=$n,acknowledged=$a,high=$h,gaps=$g,summary=$s",
            ("$i", project.Id), ("$d", project.Device.ToString("D")), ("$n", project.Node), ("$a", project.Acknowledged), ("$h", project.High), ("$g", project.Gaps),
            ("$s", JsonSerializer.SerializeToUtf8Bytes(project.Summary, NodeProtocol.Json)));
    }
    public void Forget(string project)
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        Execute(db, tx, "DELETE FROM project WHERE id=$i", ("$i", project));
        Execute(db, tx, "DELETE FROM deleted_session WHERE project=$i", ("$i", project));
        tx.Commit();
    }

    public void DeleteSession(string project, string session)
    {
        using var db = Open();
        Execute(db, null, "INSERT OR IGNORE INTO deleted_session VALUES($p,$s)", ("$p", project), ("$s", session));
    }
    public IReadOnlyList<string> DeletedSessions(string project)
    {
        using var db = Open();
        using var query = Command(db, null, "SELECT session FROM deleted_session WHERE project=$p", ("$p", project));
        using var row = query.ExecuteReader();
        var sessions = new List<string>();
        while (row.Read())
            sessions.Add(row.GetString(0));
        return sessions;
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
    private long Now() => clock.GetUtcNow().ToUnixTimeMilliseconds();
    private static DateTimeOffset Time(long value) => DateTimeOffset.FromUnixTimeMilliseconds(value);
    private static string Digest(string code) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes(code)));
}
