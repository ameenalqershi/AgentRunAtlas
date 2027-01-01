using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.LogReading;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Providers.Codex;

public sealed record CommittedCodexEffect(long Sequence, CodexEffect Effect);
public sealed record CodexEffectPage(long HighWatermark, long NextSequence, IReadOnlyList<CommittedCodexEffect> Effects);

/// <summary>Provider-local durable metadata journal. A batch atomically commits effects,
/// context, range receipts and its reader cursor. Provision the database in a private,
/// trusted directory; this journal does not publish to the shared EVT store or API.</summary>
public sealed class CodexJournal : ILogBatchCommitter, IDisposable
{
    private const int MaxStateBytes = 256 * 1024, MaxRecords = 262144;
    private readonly string connectionString, scope, approvedRoot, binding;
    private readonly byte[] ownerKey, macKey;
    private readonly AtlasId device, project;
    private readonly Guid thread;
    private readonly object gate = new();
    private bool disposed;
    public SessionKey Session { get; }
    // Stable across rollout generations, bound to the approved root and private owner key.
    public string ReceiptSourceBinding => Convert.ToHexString(Tag("consumer-feed", Encoding.UTF8.GetBytes(binding)));

    public CodexJournal(string database, AtlasId device, AtlasId project, Guid providerThread,
        string approvedWorkingRoot, ReadOnlySpan<byte> ownerKey)
    {
        using var adapter = new CodexAdapter(device, project, providerThread, approvedWorkingRoot, ownerKey);
        if (!Path.IsPathFullyQualified(database))
            throw new ArgumentException("Private absolute database required.");
        this.device = device;
        this.project = project;
        thread = providerThread;
        Session = adapter.Session;
        approvedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedWorkingRoot));
        this.ownerKey = ownerKey.ToArray();
        macKey = HMACSHA256.HashData(ownerKey, "atlas-codex-journal-v1"u8);
        scope = $"{device}|{project}|{Session.SessionId}";
        binding = Convert.ToHexString(Tag("binding", Encoding.UTF8.GetBytes(approvedRoot)));
        connectionString = new SqliteConnectionStringBuilder { DataSource = database, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using var schema = Command(db, tx, """
            CREATE TABLE IF NOT EXISTS codex_context(scope TEXT PRIMARY KEY,binding TEXT NOT NULL,payload BLOB NOT NULL,mac BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS codex_cursor(scope TEXT NOT NULL,generation TEXT NOT NULL,position INTEGER NOT NULL,discarding INTEGER NOT NULL,mac BLOB NOT NULL,PRIMARY KEY(scope,generation));
            CREATE TABLE IF NOT EXISTS codex_batch(scope TEXT NOT NULL,generation TEXT NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL,digest BLOB NOT NULL,PRIMARY KEY(scope,generation,start,end));
            CREATE TABLE IF NOT EXISTS codex_receipt(scope TEXT NOT NULL,generation TEXT NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL,status TEXT NOT NULL,PRIMARY KEY(scope,generation,start));
            CREATE TABLE IF NOT EXISTS codex_seen(scope TEXT NOT NULL,digest BLOB NOT NULL,rejected INTEGER NOT NULL,PRIMARY KEY(scope,digest));
            CREATE TABLE IF NOT EXISTS codex_effect(sequence INTEGER PRIMARY KEY AUTOINCREMENT,scope TEXT NOT NULL,id TEXT NOT NULL,payload BLOB NOT NULL,mac BLOB NOT NULL,UNIQUE(scope,id));
            CREATE INDEX IF NOT EXISTS codex_effect_scope_sequence ON codex_effect(scope,sequence);
            """);
        schema.ExecuteNonQuery();
        tx.Commit();
    }

    public LogCursor ReadCursor(AtlasId generation)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            return Cursor(db, null, generation);
        }
    }

    public ValueTask CommitAsync(LogReadBatch batch, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (batch.RequiresNewGeneration || batch.PreviousCursor.Generation != batch.ProposedCursor.Generation)
            throw new SourceGenerationRequiredException();
        var ranges = batch.Records.Select(r => new Range(r.StartOffset, r.EndOffset, r, null)).Concat(
            batch.Problems.Where(p => p.EndOffset > p.StartOffset).Select(p => new Range(p.StartOffset, p.EndOffset, null, p.Kind)))
            .OrderBy(r => r.Start).ToArray();
        long expected = batch.PreviousCursor.Offset;
        foreach (var range in ranges)
        {
            if (range.Start != expected || range.End <= range.Start)
                throw new InvalidDataException("Noncontiguous source coverage.");
            expected = range.End;
        }
        if (expected != batch.ProposedCursor.Offset || expected - batch.PreviousCursor.Offset > 16 * 1024 * 1024)
            throw new InvalidDataException("Invalid batch coverage.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            cancellationToken.ThrowIfCancellationRequested();
            if (ranges.Length == 0)
                return ValueTask.CompletedTask;
            var generation = batch.ProposedCursor.Generation;
            var digest = Fingerprint(batch);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            var current = Cursor(db, tx, generation);
            if (current != batch.PreviousCursor)
            {
                using var replay = Command(db, tx,
                    "SELECT digest FROM codex_batch WHERE scope=$s AND generation=$g AND start=$a AND end=$b",
                    ("$s", scope), ("$g", generation.ToString()), ("$a", batch.PreviousCursor.Offset), ("$b", batch.ProposedCursor.Offset));
                if (current.Offset >= batch.ProposedCursor.Offset && replay.ExecuteScalar() is byte[] prior && Equal(prior, digest))
                    return ValueTask.CompletedTask;
                throw new InvalidOperationException("Stale or conflicting Codex batch.");
            }
            using var count = Command(db, tx, "SELECT count(*) FROM codex_receipt WHERE scope=$s", ("$s", scope));
            if (Convert.ToInt64(count.ExecuteScalar()) + ranges.Length > MaxRecords)
                throw new InvalidOperationException("Codex journal capacity reached; archive before continuing.");
            using var adapter = new CodexAdapter(device, project, thread, approvedRoot, ownerKey);
            LoadState(db, tx, adapter, current.Offset > 0);
            foreach (var range in ranges)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CodexRow result;
                if (range.Record is { } record)
                {
                    var recordDigest = Tag("record", record.Utf8.Span);
                    using var seen = Command(db, tx, "SELECT rejected FROM codex_seen WHERE scope=$s AND digest=$d", ("$s", scope), ("$d", recordDigest));
                    var prior = seen.ExecuteScalar();
                    result = prior is null ? adapter.Read(record.Utf8, generation, record.StartOffset) :
                        Convert.ToInt32(prior) == 1 ? adapter.Gap(generation, range.Start) : new(CodexRowStatus.Duplicate, []);
                    if (prior is null)
                    {
                        using var remember = Command(db, tx, "INSERT INTO codex_seen(scope,digest,rejected) VALUES($s,$d,$r)",
                            ("$s", scope), ("$d", recordDigest), ("$r", result.Status == CodexRowStatus.Rejected ? 1 : 0));
                        remember.ExecuteNonQuery();
                    }
                }
                else
                    result = adapter.Gap(generation, range.Start);
                // A malformed provider row may hide a context transition. Keep an explicit gap
                // and clear pending attribution rather than carrying stale tool/turn context.
                if (result.Status == CodexRowStatus.Rejected && result.Effects.Count == 0)
                    result = adapter.Gap(generation, range.Start);
                foreach (var effect in result.Effects)
                {
                    var payload = JsonSerializer.SerializeToUtf8Bytes(effect);
                    using var insert = Command(db, tx,
                        "INSERT OR IGNORE INTO codex_effect(scope,id,payload,mac) VALUES($s,$i,$p,$m)",
                        ("$s", scope), ("$i", effect.Id.ToString()), ("$p", payload), ("$m", Tag("effect|" + effect.Id, payload)));
                    insert.ExecuteNonQuery();
                }
                using var receipt = Command(db, tx,
                    "INSERT INTO codex_receipt(scope,generation,start,end,status) VALUES($s,$g,$a,$b,$t)",
                    ("$s", scope), ("$g", generation.ToString()), ("$a", range.Start), ("$b", range.End),
                    ("$t", range.Problem?.ToString() ?? result.Diagnostic ?? result.Status.ToString()));
                receipt.ExecuteNonQuery();
            }
            var state = JsonSerializer.SerializeToUtf8Bytes(adapter.Snapshot());
            if (state.Length > MaxStateBytes)
                throw new InvalidOperationException("Codex context capacity reached.");
            using (var save = Command(db, tx,
                "INSERT INTO codex_context(scope,binding,payload,mac) VALUES($s,$b,$p,$m) ON CONFLICT(scope) DO UPDATE SET payload=$p,mac=$m",
                ("$s", scope), ("$b", binding), ("$p", state), ("$m", Tag("state|" + binding, state))))
                save.ExecuteNonQuery();
            var proposed = batch.ProposedCursor;
            using (var save = Command(db, tx,
                "INSERT INTO codex_cursor(scope,generation,position,discarding,mac) VALUES($s,$g,$p,$d,$m) ON CONFLICT(scope,generation) DO UPDATE SET position=$p,discarding=$d,mac=$m",
                ("$s", scope), ("$g", generation.ToString()), ("$p", proposed.Offset), ("$d", proposed.DiscardingOversizedRecord ? 1 : 0),
                ("$m", CursorTag(proposed))))
                save.ExecuteNonQuery();
            using (var save = Command(db, tx,
                "INSERT INTO codex_batch(scope,generation,start,end,digest) VALUES($s,$g,$a,$b,$d)",
                ("$s", scope), ("$g", generation.ToString()), ("$a", batch.PreviousCursor.Offset), ("$b", proposed.Offset), ("$d", digest)))
                save.ExecuteNonQuery();
            cancellationToken.ThrowIfCancellationRequested();
            tx.Commit();
            return ValueTask.CompletedTask;
        }
    }

    public CodexEffectPage ReadEffects(long afterSequence = 0, int limit = 128)
    {
        if (afterSequence < 0 || limit is < 1 or > 128)
            throw new ArgumentOutOfRangeException(nameof(limit));
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: true);
            using var high = Command(db, tx, "SELECT coalesce(max(sequence),0) FROM codex_effect WHERE scope=$s", ("$s", scope));
            var watermark = Convert.ToInt64(high.ExecuteScalar());
            using var adapter = new CodexAdapter(device, project, thread, approvedRoot, ownerKey);
            LoadState(db, tx, adapter, watermark > 0);
            if (afterSequence > watermark)
                throw new ArgumentOutOfRangeException(nameof(afterSequence));
            using var query = Command(db, tx,
                "SELECT sequence,id,length(payload),payload,mac FROM codex_effect WHERE scope=$s AND sequence>$a AND sequence<=$h ORDER BY sequence LIMIT $l",
                ("$s", scope), ("$a", afterSequence), ("$h", watermark), ("$l", limit));
            using var rows = query.ExecuteReader();
            var effects = new List<CommittedCodexEffect>();
            long next = afterSequence;
            while (rows.Read())
            {
                if (rows.GetInt64(2) is < 1 or > 4096)
                    throw new InvalidDataException("Invalid effect size.");
                var payload = (byte[])rows.GetValue(3);
                Authenticate((byte[])rows.GetValue(4), Tag("effect|" + rows.GetString(1), payload));
                var effect = JsonSerializer.Deserialize<CodexEffect>(payload) ?? throw new InvalidDataException("Missing effect.");
                if (effect.Id.ToString() != rows.GetString(1) || !Enum.IsDefined(effect.Kind))
                    throw new InvalidDataException("Invalid effect identity.");
                next = rows.GetInt64(0);
                effects.Add(new(next, effect));
            }
            return new(watermark, next, effects.AsReadOnly());
        }
    }

    private void LoadState(SqliteConnection db, SqliteTransaction tx, CodexAdapter adapter, bool required)
    {
        using var query = Command(db, tx, "SELECT binding,length(payload),payload,mac FROM codex_context WHERE scope=$s", ("$s", scope));
        using var row = query.ExecuteReader();
        if (!row.Read())
        { if (required) throw new InvalidDataException("Context missing for cursor."); return; }
        if (row.GetString(0) != binding || row.GetInt64(1) is < 1 or > MaxStateBytes)
            throw new InvalidDataException("Codex context binding rejected.");
        var payload = (byte[])row.GetValue(2);
        Authenticate((byte[])row.GetValue(3), Tag("state|" + binding, payload));
        adapter.Restore(JsonSerializer.Deserialize<CodexState>(payload) ?? throw new InvalidDataException("Context missing."));
    }
    private LogCursor Cursor(SqliteConnection db, SqliteTransaction? tx, AtlasId generation)
    {
        using var query = Command(db, tx, "SELECT position,discarding,mac FROM codex_cursor WHERE scope=$s AND generation=$g",
            ("$s", scope), ("$g", generation.ToString()));
        using var row = query.ExecuteReader();
        if (!row.Read())
            return new(generation);
        if (row.GetInt64(0) < 0 || row.GetInt64(1) is < 0 or > 1)
            throw new InvalidDataException("Invalid cursor.");
        var result = new LogCursor(generation, row.GetInt64(0), row.GetInt64(1) == 1);
        Authenticate((byte[])row.GetValue(2), CursorTag(result));
        return result;
    }
    private byte[] Fingerprint(LogReadBatch batch)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        void Part(ReadOnlySpan<byte> bytes)
        {
            Span<byte> length = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }
        Part(Encoding.UTF8.GetBytes(scope));
        Part(JsonSerializer.SerializeToUtf8Bytes(new { batch.PreviousCursor, batch.ProposedCursor, batch.Problems }));
        foreach (var row in batch.Records)
        { Part(JsonSerializer.SerializeToUtf8Bytes(new { row.StartOffset, row.EndOffset })); Part(row.Utf8.Span); }
        return hash.GetHashAndReset();
    }
    private byte[] CursorTag(LogCursor cursor) => Tag("cursor|" + binding, JsonSerializer.SerializeToUtf8Bytes(cursor));
    private byte[] Tag(string kind, ReadOnlySpan<byte> payload)
    {
        using var hash = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, macKey);
        hash.AppendData(Encoding.UTF8.GetBytes(scope + "|" + kind + "|"));
        hash.AppendData(payload);
        return hash.GetHashAndReset();
    }
    private static bool Equal(byte[] left, byte[] right) => CryptographicOperations.FixedTimeEquals(left, right);
    private static void Authenticate(byte[] actual, byte[] expected)
    { if (!Equal(actual, expected)) throw new InvalidDataException("Codex journal authentication failed."); }
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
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
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction? tx, string sql, params (string Name, object Value)[] parameters)
    {
        var command = db.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        return command;
    }
    private sealed record Range(long Start, long End, LogRecord? Record, LogProblemKind? Problem);
    public void Dispose()
    {
        lock (gate)
        { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(ownerKey); CryptographicOperations.ZeroMemory(macKey); }
    }
}
