using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.FileSystem;

public sealed record DurableWatchRefresh(Guid? BatchId, long Revision, bool Complete, WatchCoverage Coverage, int WatchCount,
    bool ObservationGap, int ActivityCount);
public sealed record JournalRevision(long Revision, Guid BatchId, bool ObservationGap);

public sealed partial class FileActivityJournal
{
    // A persisted keyed baseline makes net changes during a restart or write failure
    // recoverable. It cannot reconstruct transient activity between observations.
    internal DurableWatchRefresh ReconcileSnapshot(Guid generation, string root, ProjectSnapshot snapshot, WatchRefresh refresh)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!refresh.Complete || snapshot.Files.Count > 200000)
                throw new ArgumentException("Complete bounded snapshot required.");
            string source = generation.ToString("D");
            string Mac(string value) => Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(value)));
            string binding = Mac("baseline-v1\n" + scope + "\n" + source + "\n" + root);
            var current = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (path, stamp) in snapshot.Files)
            {
                var id = Mac("path-v1\n" + scope + "\n" + source + "\n" + path);
                current.Add(id, Mac(FormattableString.Invariant($"stamp-v1\n{stamp.Length}|{stamp.LastWriteTicks}|{stamp.CreationTicks}")));
            }
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            long revision = 0;
            using (var lookup = Command(db, tx, "SELECT binding,revision FROM fs_baselines WHERE project=$p AND generation=$g;",
                ("$p", scope), ("$g", source)))
            using (var reader = lookup.ExecuteReader())
                if (reader.Read())
                {
                    if (!string.Equals(binding, reader.GetString(0), StringComparison.Ordinal))
                        throw new UnauthorizedAccessException("Baseline scope/key/root binding changed; explicit new generation required.");
                    revision = reader.GetInt64(1);
                    if (revision < 1)
                        throw new InvalidDataException("Invalid baseline revision.");
                }
            var previous = new Dictionary<string, string>(StringComparer.Ordinal);
            using (var query = Command(db, tx, "SELECT path_id,stamp FROM fs_baseline_rows WHERE project=$p AND generation=$g LIMIT 200001;",
                ("$p", scope), ("$g", source)))
            using (var reader = query.ExecuteReader())
                while (reader.Read())
                {
                    if (previous.Count >= 200000)
                        throw new InvalidDataException("Baseline exceeds budget.");
                    previous.Add(reader.GetString(0), reader.GetString(1));
                }
            if (revision == 0 && previous.Count != 0)
                throw new InvalidDataException("Orphan baseline rows.");
            var changes = new List<JournalActivity>();
            if (revision > 0)
            {
                foreach (var (id, stamp) in current)
                    if (!previous.TryGetValue(id, out var old))
                        changes.Add(new(id, FileChangeKind.Created));
                    else if (old != stamp)
                        changes.Add(new(id, FileChangeKind.Modified));
                foreach (var id in previous.Keys)
                    if (!current.ContainsKey(id))
                        changes.Add(new(id, FileChangeKind.Deleted));
            }
            changes.Sort((a, b) => StringComparer.Ordinal.Compare(a.PathId, b.PathId));
            var batch = refresh.BatchId.ToString("D");
            var gap = refresh.OverflowRecovery || refresh.ObservationGap;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (var row in changes)
                hash.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{row.PathId}|{(int)row.Kind}\n")));
            using (var receipt = Command(db, tx, "INSERT INTO fs_batches VALUES($p,$b,$d,1,$v,$w,$r);",
                ("$p", scope), ("$b", batch), ("$d", hash.GetHashAndReset()), ("$v", (int)refresh.Coverage), ("$w", refresh.WatchCount), ("$r", gap ? 1 : 0)))
                receipt.ExecuteNonQuery();
            using (var add = Command(db, tx, "INSERT INTO fs_activities VALUES($p,$b,$o,$h,$k);", ("$p", scope), ("$b", batch), ("$o", 0), ("$h", ""), ("$k", 0)))
                for (int i = 0; i < changes.Count; i++)
                {
                    add.Parameters["$o"].Value = i;
                    add.Parameters["$h"].Value = changes[i].PathId;
                    add.Parameters["$k"].Value = (int)changes[i].Kind;
                    add.ExecuteNonQuery();
                }
            // Incremental baseline update: avoid rewriting every unchanged file.
            using (var remove = Command(db, tx, "DELETE FROM fs_baseline_rows WHERE project=$p AND generation=$g AND path_id=$h;",
                ("$p", scope), ("$g", source), ("$h", "")))
                foreach (var id in previous.Keys)
                    if (!current.ContainsKey(id))
                    { remove.Parameters["$h"].Value = id; remove.ExecuteNonQuery(); }
            using (var upsert = Command(db, tx, "INSERT INTO fs_baseline_rows VALUES($p,$g,$h,$s) ON CONFLICT(project,generation,path_id) DO UPDATE SET stamp=excluded.stamp;",
                ("$p", scope), ("$g", source), ("$h", ""), ("$s", "")))
                foreach (var (id, stamp) in current)
                    if (!previous.TryGetValue(id, out var old) || old != stamp)
                    { upsert.Parameters["$h"].Value = id; upsert.Parameters["$s"].Value = stamp; upsert.ExecuteNonQuery(); }
            revision = checked(revision + 1);
            using (var state = Command(db, tx, "INSERT INTO fs_baselines VALUES($p,$g,$k,$r,$b) ON CONFLICT(project,generation) DO UPDATE SET revision=excluded.revision,last_batch=excluded.last_batch;",
                ("$p", scope), ("$g", source), ("$k", binding), ("$r", revision), ("$b", batch)))
                state.ExecuteNonQuery();
            using (var index = Command(db, tx, "INSERT INTO fs_revisions VALUES($p,$g,$r,$b,$o);",
                ("$p", scope), ("$g", source), ("$r", revision), ("$b", batch), ("$o", gap ? 1 : 0)))
                index.ExecuteNonQuery();
            commitProbe?.Invoke(false);
            tx.Commit();
            commitProbe?.Invoke(true);
            return new(refresh.BatchId, revision, true, refresh.Coverage, refresh.WatchCount, gap, changes.Count);
        }
    }

    public IReadOnlyList<JournalRevision> ReadRevisions(Guid generation, long after = 0, int limit = 128)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (generation == Guid.Empty || after < 0 || limit is < 1 or > 1024)
                throw new ArgumentOutOfRangeException(nameof(limit));
            using var db = Open();
            using var cmd = Command(db, null, "SELECT revision,batch,restart_gap FROM fs_revisions WHERE project=$p AND generation=$g AND revision>$r ORDER BY revision LIMIT $n;",
                ("$p", scope), ("$g", generation.ToString("D")), ("$r", after), ("$n", limit));
            using var reader = cmd.ExecuteReader();
            var revisions = new List<JournalRevision>();
            while (reader.Read())
                revisions.Add(new(reader.GetInt64(0), Guid.Parse(reader.GetString(1)), reader.GetInt32(2) != 0));
            return revisions.AsReadOnly();
        }
    }
}
