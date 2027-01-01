using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.FileSystem;

public enum JournalWrite { Committed, Replayed, Conflict }
public sealed record JournalActivity(string PathId, FileChangeKind Kind);

/// <summary>Dedicated owner-provisioned SQLite journal. Only scoped HMAC path
/// identifiers and change kinds are persisted, never names/content or agent claims.
/// This is a distinct FS evidence model, not a provider event/source cursor.</summary>
public sealed partial class FileActivityJournal : IDisposable
{
    private readonly string connectionString, scope;
    private readonly byte[] key;
    private readonly object gate = new();
    private bool disposed;
    private readonly int? maxPages;
    private readonly Action<bool>? commitProbe;
    public FileActivityJournal(string privateDatabasePath, Guid project, ReadOnlySpan<byte> ownerKey, int? maxPages = null)
        : this(privateDatabasePath, project, ownerKey, maxPages, null) { }

    internal FileActivityJournal(string privateDatabasePath, Guid project, ReadOnlySpan<byte> ownerKey, int? maxPages, Action<bool>? commitProbe)
    {
        this.commitProbe = commitProbe;
        if (!Path.IsPathFullyQualified(privateDatabasePath) || project == Guid.Empty || ownerKey.Length != 32)
            throw new ArgumentException("Private absolute database, project and 32-byte key required.");
        if (maxPages is < 16)
            throw new ArgumentOutOfRangeException(nameof(maxPages));
        this.maxPages = maxPages;
        scope = project.ToString("D");
        connectionString = new SqliteConnectionStringBuilder { DataSource = privateDatabasePath, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS fs_batches(project TEXT NOT NULL,batch TEXT NOT NULL,digest BLOB NOT NULL,complete INTEGER NOT NULL,coverage INTEGER NOT NULL,watch_count INTEGER NOT NULL,recovery INTEGER NOT NULL,PRIMARY KEY(project,batch));
            CREATE TABLE IF NOT EXISTS fs_activities(project TEXT NOT NULL,batch TEXT NOT NULL,ordinal INTEGER NOT NULL,path_id TEXT NOT NULL,kind INTEGER NOT NULL,PRIMARY KEY(project,batch,ordinal),FOREIGN KEY(project,batch) REFERENCES fs_batches(project,batch));
            CREATE TABLE IF NOT EXISTS fs_baselines(project TEXT NOT NULL,generation TEXT NOT NULL,binding TEXT NOT NULL,revision INTEGER NOT NULL,last_batch TEXT NOT NULL,PRIMARY KEY(project,generation));
            CREATE TABLE IF NOT EXISTS fs_baseline_rows(project TEXT NOT NULL,generation TEXT NOT NULL,path_id TEXT NOT NULL,stamp TEXT NOT NULL,PRIMARY KEY(project,generation,path_id));
            CREATE TABLE IF NOT EXISTS fs_revisions(project TEXT NOT NULL,generation TEXT NOT NULL,revision INTEGER NOT NULL,batch TEXT NOT NULL,restart_gap INTEGER NOT NULL,PRIMARY KEY(project,generation,revision),FOREIGN KEY(project,batch) REFERENCES fs_batches(project,batch));
            """);
        schema.ExecuteNonQuery();
        tx.Commit();
        key = ownerKey.ToArray();
    }
    public JournalWrite Write(WatchRefresh refresh)
    {
        ArgumentNullException.ThrowIfNull(refresh);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (refresh.BatchId == Guid.Empty || refresh.Activities.Count > 400000 || refresh.WatchCount is < 0 or > 4096 ||
                !Enum.IsDefined(refresh.Coverage) || (!refresh.Complete && refresh.Activities.Count != 0))
                throw new ArgumentException("Invalid bounded refresh.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{refresh.Complete}|{(int)refresh.Coverage}|{refresh.WatchCount}|{refresh.OverflowRecovery}\n")));
            var rows = new List<JournalActivity>(refresh.Activities.Count);
            foreach (var activity in refresh.Activities)
            {
                if (activity is null || !Enum.IsDefined(activity.Kind) || string.IsNullOrEmpty(activity.RelativePath) ||
                    activity.RelativePath.Length > 4096 || activity.RelativePath.Split('/').Any(x => x is "" or "." or ".."))
                    throw new ArgumentException("Invalid activity.");
                var id = Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(scope + "\n" + activity.RelativePath)));
                rows.Add(new(id, activity.Kind));
                hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{id}|{(int)activity.Kind}\n")));
            }
            var digest = hash.GetHashAndReset();
            var batch = refresh.BatchId.ToString("D");
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using (var lookup = Command(db, tx, "SELECT digest FROM fs_batches WHERE project=$p AND batch=$b;", ("$p", scope), ("$b", batch)))
                if (lookup.ExecuteScalar() is byte[] old)
                    return CryptographicOperations.FixedTimeEquals(old, digest) ? JournalWrite.Replayed : JournalWrite.Conflict;
            using (var insert = Command(db, tx, "INSERT INTO fs_batches VALUES($p,$b,$d,$c,$v,$w,$r);",
                ("$p", scope), ("$b", batch), ("$d", digest), ("$c", refresh.Complete ? 1 : 0), ("$v", (int)refresh.Coverage),
                ("$w", refresh.WatchCount), ("$r", refresh.OverflowRecovery ? 1 : 0)))
                insert.ExecuteNonQuery();
            for (var i = 0; i < rows.Count; i++)
            {
                using var insert = Command(db, tx, "INSERT INTO fs_activities VALUES($p,$b,$o,$h,$k);", ("$p", scope), ("$b", batch),
                    ("$o", i), ("$h", rows[i].PathId), ("$k", (int)rows[i].Kind));
                insert.ExecuteNonQuery();
            }
            tx.Commit();
            return JournalWrite.Committed;
        }
    }

    public IReadOnlyList<JournalActivity> Read(Guid batch, int offset = 0, int limit = 256)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (batch == Guid.Empty || offset < 0 || limit is < 1 or > 1024)
                throw new ArgumentOutOfRangeException(nameof(limit));
            using var db = Open();
            using var cmd = Command(db, null, "SELECT path_id,kind FROM fs_activities WHERE project=$p AND batch=$b AND ordinal >= $o ORDER BY ordinal LIMIT $n;",
                ("$p", scope), ("$b", batch.ToString("D")), ("$o", offset), ("$n", limit));
            using var reader = cmd.ExecuteReader();
            var rows = new List<JournalActivity>();
            while (reader.Read())
                rows.Add(new(reader.GetString(0), (FileChangeKind)reader.GetInt32(1)));
            return rows.AsReadOnly();
        }
    }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        try
        {
            db.Open();
            using var cmd = Command(db, null, "PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON;");
            cmd.ExecuteNonQuery();
            if (maxPages is { } pages)
            {
                using var quota = Command(db, null, FormattableString.Invariant($"PRAGMA max_page_count={pages};"));
                if (Convert.ToInt64(quota.ExecuteScalar()) != pages)
                    throw new InvalidOperationException("Journal exceeds page quota.");
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] args)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in args)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
    public void Dispose()
    {
        lock (gate)
        { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(key); }
    }
}
