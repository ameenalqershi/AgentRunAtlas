using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Providers.Claude;

public enum JournalStatus { Committed, Replayed, Conflict, Capacity }
public enum ClaudeGapKind { EmptyRecord, InvalidJson, InvalidEncoding, OversizedRecord }
public sealed record ClaudeCheckpoint(long Offset, bool DiscardingOversizedRecord);
public sealed record ClaudeReceipt(long Start, long End, ClaudeRowResult Result);
public sealed record ClaudeReceiptPage(long HighWatermark, long NextOffset, IReadOnlyList<ClaudeReceipt> Records);
public sealed record ClaudeCommit(JournalStatus Status, long Cursor, ClaudeRowResult? Result);

/// <summary>Provider-local durable candidate journal, not the shared EVT-01 event store.
/// A caller supplies complete framed rows from one authorized generation, in order.
/// Owner must provision a private database outside the transcript directory.</summary>
public sealed class ClaudeJournal : IDisposable
{
    private const int MaxPayload = 4 * 1024 * 1024, MaxRecords = 32768;
    private readonly string connection, scope, binding, root;
    private readonly SessionKey session;
    private readonly AtlasId generation;
    private readonly Guid providerSession;
    private readonly byte[] ownerKey, macKey;
    private readonly object gate = new();
    private readonly Action<bool>? commitProbe;
    private readonly int recordBudget, payloadBudget;
    private bool disposed;

    public ClaudeJournal(string database, SessionKey session, AtlasId generation, Guid providerSession, string approvedRoot, ReadOnlySpan<byte> key, int recordBudget = MaxRecords, int payloadBudget = MaxPayload)
        : this(database, session, generation, providerSession, approvedRoot, key, null, recordBudget, payloadBudget) { }
    internal ClaudeJournal(string database, SessionKey session, AtlasId generation, Guid providerSession, string approvedRoot,
        ReadOnlySpan<byte> key, Action<bool>? commitProbe, int recordBudget = MaxRecords, int payloadBudget = MaxPayload)
    {
        if (recordBudget is < 1 or > MaxRecords)
            throw new ArgumentOutOfRangeException(nameof(recordBudget));
        this.recordBudget = recordBudget;
        if (payloadBudget is < 1 or > MaxPayload)
            throw new ArgumentOutOfRangeException(nameof(payloadBudget));
        this.payloadBudget = payloadBudget;
        if (!Path.IsPathFullyQualified(database))
            throw new ArgumentException("Private absolute database required.");
        // Validate scope using the same adapter contract, before opening storage.
        using var validation = new ClaudeAdapter(session, generation, providerSession, approvedRoot, key);
        this.session = session;
        this.generation = generation;
        this.providerSession = providerSession;
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot));
        this.commitProbe = commitProbe;
        ownerKey = key.ToArray();
        macKey = HMACSHA256.HashData(key, "atlas-claude-journal-v1"u8);
        scope = $"{session.DeviceId}|{session.ProjectId}|{session.SessionId}|{generation}";
        binding = Convert.ToHexString(HMACSHA256.HashData(macKey, Encoding.UTF8.GetBytes(scope + "|" + providerSession.ToString("D") + "|" + root)));
        connection = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var migration = db.BeginTransaction(deferred: false);
        using var schema = db.CreateCommand();
        schema.Transaction = migration;
        schema.CommandText = """
            CREATE TABLE IF NOT EXISTS claude_cursor(scope TEXT PRIMARY KEY,binding TEXT NOT NULL,
                position INTEGER NOT NULL,records INTEGER NOT NULL,state BLOB NOT NULL,mac BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS claude_receipt(scope TEXT NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL,
                digest BLOB NOT NULL,payload BLOB NOT NULL,mac BLOB NOT NULL,PRIMARY KEY(scope,start));
            """;
        schema.ExecuteNonQuery();
        bool hasDiscard = false;
        using (var columns = Command(db, migration, "PRAGMA table_info(claude_cursor)"))
        using (var rows = columns.ExecuteReader())
            while (rows.Read())
            if (rows.GetString(1) == "discarding")
                hasDiscard = true;
        if (!hasDiscard)
        {
            using var alter = Command(db, migration, "ALTER TABLE claude_cursor ADD COLUMN discarding INTEGER NOT NULL DEFAULT 0 CHECK(discarding IN (0,1))");
            alter.ExecuteNonQuery();
        }
        using (var index = Command(db, migration, "CREATE INDEX IF NOT EXISTS claude_receipt_end ON claude_receipt(scope,end)"))
            index.ExecuteNonQuery();
        migration.Commit();
    }
    public AtlasId Generation => generation;
    public SessionKey Session => session;
    // Opaque owner-bound identity for trusted local consumers, not an access token.
    public string ReceiptSourceBinding => binding;
    public long Cursor => ReadCheckpoint().Offset;
    public ClaudeCheckpoint ReadCheckpoint()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            var current = Load(db, null);
            return new(current.Position, current.Discarding);
        }
    }
    /// <summary>Read committed metadata only, without needing the original transcript.
    /// The caller must durably apply each entire receipt and retain its byte offset.
    /// Repeated reads are allowed; this is not an exactly-once delivery guarantee.
    /// </summary>
    public ClaudeReceiptPage ReadCommitted(long offset, int limit = 32, long? through = null)
    {
        if (offset < 0 || limit is < 1 or > 64 || through < offset)
            throw new ArgumentOutOfRangeException();
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            var current = Load(db, tx);
            long high = through ?? current.Position;
            if (high > current.Position || offset > high)
                throw new ArgumentOutOfRangeException(nameof(through));
            // A supplied checkpoint must end at a real authenticated receipt.
            VerifyBoundary(db, tx, offset);
            if (high != offset)
                VerifyBoundary(db, tx, high);
            var records = new List<ClaudeReceipt>();
            long next = offset;
            long bytes = 0;
            bool byteLimit = false;
            using var command = Command(db, tx, "SELECT start,end,length(digest),length(payload),length(mac),digest,payload,mac FROM claude_receipt WHERE scope=$s AND start >= $a AND start < $b ORDER BY start LIMIT $l",
                ("$s", scope), ("$a", offset), ("$b", high), ("$l", limit));
            using var r = command.ExecuteReader();
            while (r.Read())
            {
                long start = r.GetInt64(0), end = r.GetInt64(1), length = r.GetInt64(3);
                if (start != next || end <= start || end > high)
                    throw new InvalidDataException("Receipt coverage broken.");
                if (length is < 1 or > MaxPayload)
                    throw new InvalidDataException("Receipt budget exceeded.");
                if (bytes + length > MaxPayload)
                { byteLimit = true; break; }
                records.Add(ReadReceipt(r));
                bytes += length;
                next = end;
            }
            if (next < high && records.Count < limit && !byteLimit)
                throw new InvalidDataException("Receipt coverage broken.");
            return new(high, next, records.AsReadOnly());
        }
    }
    private void VerifyBoundary(SqliteConnection db, SqliteTransaction tx, long offset)
    {
        if (offset == 0)
            return;
        using var command = Command(db, tx, "SELECT start,end,length(digest),length(payload),length(mac),digest,payload,mac FROM claude_receipt WHERE scope=$s AND end=$e LIMIT 2", ("$s", scope), ("$e", offset));
        using var r = command.ExecuteReader();
        if (!r.Read())
            throw new InvalidDataException("Receipt boundary missing.");
        _ = ReadReceipt(r);
        if (r.Read())
            throw new InvalidDataException("Ambiguous receipt boundary.");
    }
    private ClaudeReceipt ReadReceipt(SqliteDataReader r)
    {
        long start = r.GetInt64(0), end = r.GetInt64(1);
        if (start < 0 || end <= start || r.GetInt64(2) != 32 || r.GetInt64(3) is < 1 or > MaxPayload || r.GetInt64(4) != 32)
            throw new InvalidDataException("Receipt bounds invalid.");
        var digest = (byte[])r.GetValue(5);
        var payload = (byte[])r.GetValue(6);
        Authenticate((byte[])r.GetValue(7), Tag("receipt", start, end, digest, payload));
        var result = JsonSerializer.Deserialize<ClaudeRowResult>(payload) ?? throw new InvalidDataException("Receipt missing.");
        if (!Enum.IsDefined(result.Status) || result.Status == RowStatus.Capacity || result.Effects is null ||
            result.Effects.Any(e => e is null || e.Id is null || !Enum.IsDefined(e.Kind)))
            throw new InvalidDataException("Receipt effects invalid.");
        return new(start, end, result);
    }

    public ClaudeCommit Append(long start, long end, ReadOnlyMemory<byte> row)
    {
        if (start < 0 || end <= start || row.Length > ClaudeAdapter.MaxRowBytes ||
            end - start - row.Length is not (1 or 2) || row.Span.Contains((byte)10))
            throw new ArgumentException("Complete LF/CRLF-framed row required.");
        return AppendCore(start, end, row, null, false);
    }
    /// <summary>Trusted reader receipt only, never a client-supplied skip or fabricated event.</summary>
    public ClaudeCommit AppendGap(long start, long end, ClaudeGapKind kind, bool discardingOversizedRecord = false)
    {
        if (start < 0 || end <= start || end - start > 16 * 1024 * 1024 || !Enum.IsDefined(kind) ||
            (discardingOversizedRecord && kind != ClaudeGapKind.OversizedRecord))
            throw new ArgumentException("Invalid reader gap.");
        return AppendCore(start, end, ReadOnlyMemory<byte>.Empty, kind, discardingOversizedRecord);
    }
    private ClaudeCommit AppendCore(long start, long end, ReadOnlyMemory<byte> row, ClaudeGapKind? gap, bool discarding)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            var current = Load(db, tx);
            var digest = gap is { } kind ? Tag("reader-gap-" + kind + (discarding ? "-discard" : "-complete"), start, end, [], []) : HMACSHA256.HashData(macKey, row.Span);
            if (start < current.Position)
            {
                using var read = Command(db, tx, "SELECT end,digest,length(payload),payload,mac FROM claude_receipt WHERE scope=$s AND start=$a",
                    ("$s", scope), ("$a", start));
                using var r = read.ExecuteReader();
                if (!r.Read() || r.GetInt64(0) != end || !Equal((byte[])r.GetValue(1), digest))
                    return new(JournalStatus.Conflict, current.Position, null);
                if (r.GetInt64(2) is < 1 or > MaxPayload)
                    throw new InvalidDataException("Receipt budget exceeded.");
                var payload = (byte[])r.GetValue(3);
                Authenticate((byte[])r.GetValue(4), Tag("receipt", start, end, digest, payload));
                return new(JournalStatus.Replayed, current.Position, JsonSerializer.Deserialize<ClaudeRowResult>(payload)
                    ?? throw new InvalidDataException("Receipt missing."));
            }
            if (start != current.Position || (current.Discarding && gap != ClaudeGapKind.OversizedRecord))
                return new(JournalStatus.Conflict, current.Position, null);
            if (current.Records >= recordBudget)
                return new(JournalStatus.Capacity, current.Position, null);
            using var adapter = new ClaudeAdapter(session, generation, providerSession, root, ownerKey);
            if (current.State is not null)
                adapter.RestoreState(current.State);
            var result = gap is { } rejected ? adapter.InvalidateGap(start, end, rejected) : adapter.Read(row);
            if (result.Status == RowStatus.Capacity)
                return new(JournalStatus.Capacity, current.Position, result);
            var state = adapter.CaptureState();
            var effects = JsonSerializer.SerializeToUtf8Bytes(result);
            if (state.Length > payloadBudget || effects.Length > payloadBudget)
                return new(JournalStatus.Capacity, current.Position, null);
            var count = current.Records + 1;
            using (var receipt = Command(db, tx, "INSERT INTO claude_receipt VALUES($s,$a,$b,$d,$p,$m)",
                ("$s", scope), ("$a", start), ("$b", end), ("$d", digest), ("$p", effects), ("$m", Tag("receipt", start, end, digest, effects))))
                receipt.ExecuteNonQuery();
            using (var save = Command(db, tx, """
                INSERT INTO claude_cursor(scope,binding,position,records,state,mac,discarding) VALUES($s,$b,$p,$n,$v,$m,$d)
                ON CONFLICT(scope) DO UPDATE SET position=excluded.position,records=excluded.records,state=excluded.state,mac=excluded.mac,discarding=excluded.discarding
                """, ("$s", scope), ("$b", binding), ("$p", end), ("$n", count), ("$v", state), ("$m", Tag(discarding ? "state-discard" : "state", end, count, [], state)), ("$d", discarding ? 1 : 0)))
                save.ExecuteNonQuery();
            commitProbe?.Invoke(false);
            tx.Commit();
            commitProbe?.Invoke(true);
            return new(JournalStatus.Committed, end, result);
        }
    }
    private sealed record Checkpoint(long Position, int Records, byte[]? State, bool Discarding = false);
    private Checkpoint Load(SqliteConnection db, SqliteTransaction? tx)
    {
        using var cmd = Command(db, tx, "SELECT binding,position,records,length(state),state,mac,discarding FROM claude_cursor WHERE scope=$s", ("$s", scope));
        using var r = cmd.ExecuteReader();
        if (!r.Read())
            return new(0, 0, null);
        if (r.GetString(0) != binding)
            throw new UnauthorizedAccessException("Journal scope/key mismatch.");
        long offset = r.GetInt64(1);
        int records = r.GetInt32(2);
        if (offset <= 0 || records is < 1 or > MaxRecords || r.GetInt64(3) is < 1 or > MaxPayload)
            throw new InvalidDataException("Checkpoint bounds invalid.");
        var state = (byte[])r.GetValue(4);
        int discard = r.GetInt32(6);
        if (discard is not (0 or 1))
            throw new InvalidDataException("Discard state invalid.");
        Authenticate((byte[])r.GetValue(5), Tag(discard == 1 ? "state-discard" : "state", offset, records, [], state));
        return new(offset, records, state, discard == 1);
    }
    private byte[] Tag(string kind, long start, long end, byte[] digest, byte[] payload)
    {
        using var h = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        h.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{binding}|{kind}|{start}|{end}|{digest.Length}|")));
        h.AppendData(digest);
        h.AppendData(payload);
        return h.GetHashAndReset();
    }
    private static bool Equal(byte[] a, byte[] b) => CryptographicOperations.FixedTimeEquals(a, b);
    private static void Authenticate(byte[] actual, byte[] expected)
    { if (!Equal(actual, expected)) throw new InvalidDataException("Journal authentication failed."); }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        { db.Open(); using var cmd = db.CreateCommand(); cmd.CommandText = "PRAGMA synchronous=FULL;"; cmd.ExecuteNonQuery(); return db; }
        catch { db.Dispose(); throw; }
    }
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string, object)[] values)
    {
        var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        foreach (var (name, value) in values)
            cmd.Parameters.AddWithValue(name, value);
        return cmd;
    }
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(ownerKey); CryptographicOperations.ZeroMemory(macKey); } }
}
