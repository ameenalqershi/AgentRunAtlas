using System.Text.Json;
using AgentRunAtlas.Providers.Claude;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Eventing;

public enum ProjectionStatus { Applied, CaughtUp, Contended }
public sealed record ProjectionProgress(ProjectionStatus Status, long Offset, int Receipts, int Effects);

/// <summary>Trusted local consumer of authenticated Claude receipts. The whole receipt,
/// effect-ID index and consumer checkpoint commit together. Retains provider semantics:
/// does not fabricate generic run/turn/tool identities or execute external side effects.
/// Database and source journal must be provisioned by the owner.</summary>
public sealed class ClaudeReceiptProjection
{
    private readonly string connection, scope, binding;
    private readonly ClaudeJournal journal;
    private readonly Action<bool>? commitProbe;
    public ClaudeReceiptProjection(string database, ClaudeJournal journal) : this(database, journal, null) { }
    internal ClaudeReceiptProjection(string database, ClaudeJournal journal, Action<bool>? commitProbe)
    {
        ArgumentNullException.ThrowIfNull(journal);
        if (!Path.IsPathFullyQualified(database))
            throw new ArgumentException("Private absolute database required.");
        this.journal = journal;
        this.commitProbe = commitProbe;
        var session = journal.Session;
        scope = $"{session.DeviceId}|{session.ProjectId}|{(int)session.Provider}|{session.SessionId}|{journal.Generation}";
        binding = journal.ReceiptSourceBinding;
        connection = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS claude_projection_cursor(scope TEXT PRIMARY KEY,binding TEXT NOT NULL,position INTEGER NOT NULL CHECK(position>=0));
            CREATE TABLE IF NOT EXISTS claude_projection_receipt(scope TEXT NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL CHECK(end>start),payload BLOB NOT NULL,PRIMARY KEY(scope,start));
            CREATE TABLE IF NOT EXISTS claude_projection_effect(scope TEXT NOT NULL,id TEXT NOT NULL,start INTEGER NOT NULL,ordinal INTEGER NOT NULL CHECK(ordinal>=0),PRIMARY KEY(scope,id),UNIQUE(scope,start,ordinal),FOREIGN KEY(scope,start) REFERENCES claude_projection_receipt(scope,start));
            """);
        schema.ExecuteNonQuery();
        tx.Commit();
    }
    public long Offset
    {
        get { using var db = Open(); return Cursor(db, null); }
    }
    public ProjectionProgress ApplyNext(int limit = 32, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        long start = Offset;
        // No write transaction is held while accessing the source journal. In
        // particular, this also works when both stores share the same database.
        var page = journal.ReadCommitted(start, limit);
        cancellationToken.ThrowIfCancellationRequested();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        long current = Cursor(db, tx);
        if (current != start)
            return new(ProjectionStatus.Contended, current, 0, 0);
        if (page.Records.Count == 0)
        {
            if (page.NextOffset != start || page.HighWatermark != start)
                throw new InvalidDataException("Empty receipt page before watermark.");
            return new(ProjectionStatus.CaughtUp, start, 0, 0);
        }
        long next = start;
        int effects = 0;
        foreach (var receipt in page.Records)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (receipt.Start != next || receipt.End <= next || receipt.End > page.HighWatermark)
                throw new InvalidDataException("Invalid receipt order.");
            var payload = JsonSerializer.SerializeToUtf8Bytes(receipt.Result);
            using (var row = Command(db, tx, "INSERT INTO claude_projection_receipt VALUES($s,$a,$b,$p)", ("$s", scope), ("$a", receipt.Start), ("$b", receipt.End), ("$p", payload)))
                row.ExecuteNonQuery();
            int ordinal = 0;
            foreach (var effect in receipt.Result.Effects)
            {
                using var add = Command(db, tx, "INSERT INTO claude_projection_effect VALUES($s,$i,$a,$n)",
                    ("$s", scope), ("$i", effect.Id.ToString()), ("$a", receipt.Start), ("$n", ordinal++));
                // Duplicate IDs across different authenticated receipts are a
                // contract conflict, not silently suppressed as successful work.
                add.ExecuteNonQuery();
                effects++;
            }
            next = receipt.End;
        }
        if (next != page.NextOffset)
            throw new InvalidDataException("Receipt checkpoint mismatch.");
        using (var save = Command(db, tx, """
            INSERT INTO claude_projection_cursor VALUES($s,$b,$p)
            ON CONFLICT(scope) DO UPDATE SET position=excluded.position
            """, ("$s", scope), ("$b", binding), ("$p", next)))
            save.ExecuteNonQuery();
        cancellationToken.ThrowIfCancellationRequested();
        commitProbe?.Invoke(false);
        tx.Commit();
        commitProbe?.Invoke(true);
        return new(ProjectionStatus.Applied, next, page.Records.Count, effects);
    }
    private long Cursor(SqliteConnection db, SqliteTransaction? tx)
    {
        using var command = Command(db, tx, "SELECT binding,position FROM claude_projection_cursor WHERE scope=$s", ("$s", scope));
        using var r = command.ExecuteReader();
        if (!r.Read())
            return 0;
        if (r.GetString(0) != binding)
            throw new UnauthorizedAccessException("Projection source binding mismatch.");
        return r.GetInt64(1);
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        { db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;"; cmd.ExecuteNonQuery(); return db; }
        catch { db.Dispose(); throw; }
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (key, value) in args)
            cmd.Parameters.AddWithValue(key, value);
        return cmd;
    }
}
