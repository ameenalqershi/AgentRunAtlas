using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Verification;

public enum EvidenceKind { Check, Review, Artifact, Claim }
public enum EvidenceState { Pending, Passed, Failed, Unknown }
/// <summary>Who established the fact. Reported: someone said so. Observed: Atlas measured it on this
/// computer. Verified: Atlas read it from the system that produced it.</summary>
public enum EvidenceProvenance { Reported, Observed, Verified }

/// <param name="Source">System and place, such as <c>github:owner/repository</c> or <c>cli</c>.</param>
/// <param name="Reference">Identity inside the source. The same source, reference and attempt is one fact.</param>
/// <param name="Subject">What was checked: the name of a check, the reviewer or the artifact name.</param>
/// <param name="Attempt">Order of repeated runs of one subject.</param>
/// <param name="Author">Author of the reviewed change, when the source states it.</param>
public sealed record EvidenceDraft(EvidenceKind Kind, EvidenceState State, EvidenceProvenance Provenance, string Commit, string Source, string Reference, string Subject,
    string? TaskId = null, int Attempt = 1, string? Author = null, string? ArtifactSha256 = null, DateTimeOffset? OccurredAt = null, string? Url = null);
public sealed record EvidenceReceipt(long Sequence, string Id, DateTimeOffset RecordedAt, EvidenceDraft Evidence);
public enum RecordResult { Recorded, Duplicate }
public sealed record LedgerCheck(bool Intact, long Receipts, long? FirstBadSequence);
public sealed class EvidenceConflictException() : Exception("This evidence identity already holds a different fact.");

/// <summary>Append-only evidence of one project. Each receipt is authenticated and includes the one
/// before it, so a changed, removed or reordered receipt is found. Corrections are new receipts.</summary>
public sealed partial class EvidenceLedger : IDisposable
{
    public const int MaxReceipts = 100_000, MaxPage = 500;
    private const int MaxPayload = 8192;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string connection;
    private readonly byte[] key;
    private readonly string project;
    private readonly TimeProvider clock;

    public EvidenceLedger(string privateDatabase, ReadOnlySpan<byte> ownerKey, Guid project, TimeProvider? clock = null)
    {
        if (!Path.IsPathFullyQualified(privateDatabase) || ownerKey.Length != 32 || project == Guid.Empty)
            throw new ArgumentException("Private absolute database, project and 32-byte owner key required.");
        this.project = project.ToString("D");
        this.clock = clock ?? TimeProvider.System;
        key = HMACSHA256.HashData(ownerKey, Encoding.UTF8.GetBytes("atlas-evidence-v1|" + this.project));
        connection = new SqliteConnectionStringBuilder { DataSource = privateDatabase, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var create = Command(db, null, """
            CREATE TABLE IF NOT EXISTS evidence(sequence INTEGER PRIMARY KEY,id TEXT NOT NULL UNIQUE,commit_id TEXT NOT NULL,task TEXT,payload BLOB NOT NULL,mac BLOB NOT NULL);
            CREATE INDEX IF NOT EXISTS evidence_commit ON evidence(commit_id,sequence);
            CREATE TABLE IF NOT EXISTS evidence_head(one INTEGER PRIMARY KEY CHECK(one=1),sequence INTEGER NOT NULL,mac BLOB NOT NULL,seal BLOB NOT NULL);
            """);
        create.ExecuteNonQuery();
    }

    public (RecordResult Result, EvidenceReceipt Receipt) Record(EvidenceDraft draft)
    {
        Validate(draft);
        var id = Identity(draft);
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: false);
        using (var find = Command(db, tx, "SELECT sequence,payload,mac FROM evidence WHERE id=$i", ("$i", id)))
        using (var row = find.ExecuteReader())
            if (row.Read())
            {
                var prior = Read(row.GetInt64(0), id, Bytes(row, 1));
                // A pending check that finished is a new state of the same run, not a contradiction.
                if (prior.Evidence == draft)
                    return (RecordResult.Duplicate, prior);
                throw new EvidenceConflictException();
            }
        var (last, previous) = Head(db, tx);
        if (last >= MaxReceipts)
            throw new InvalidOperationException("Evidence capacity reached; archive this project's evidence.");
        var receipt = new EvidenceReceipt(last + 1, id, clock.GetUtcNow(), draft);
        var payload = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
        if (payload.Length > MaxPayload)
            throw new ArgumentException("Evidence exceeds its limit.", nameof(draft));
        var mac = Link(previous, payload);
        using (var insert = Command(db, tx, "INSERT INTO evidence VALUES($s,$i,$c,$t,$p,$m)", ("$s", receipt.Sequence), ("$i", id), ("$c", draft.Commit), ("$t", (object?)draft.TaskId ?? DBNull.Value), ("$p", payload), ("$m", mac)))
            insert.ExecuteNonQuery();
        using (var head = Command(db, tx, "INSERT INTO evidence_head VALUES(1,$s,$m,$x) ON CONFLICT(one) DO UPDATE SET sequence=$s,mac=$m,seal=$x", ("$s", receipt.Sequence), ("$m", mac), ("$x", Seal(receipt.Sequence, mac))))
            head.ExecuteNonQuery();
        tx.Commit();
        return (RecordResult.Recorded, receipt);
    }

    /// <summary>Newest first. Filters narrow the result to one commit or task.</summary>
    public IReadOnlyList<EvidenceReceipt> Read(string? commit = null, string? task = null, long before = long.MaxValue, int limit = 100)
    {
        if (limit is < 1 or > MaxPage)
            throw new ArgumentOutOfRangeException(nameof(limit));
        using var db = Open();
        using var query = Command(db, null, "SELECT sequence,id,payload FROM evidence WHERE sequence<$b AND ($c IS NULL OR commit_id=$c) AND ($t IS NULL OR task=$t) ORDER BY sequence DESC LIMIT $l",
            ("$b", before), ("$c", (object?)commit ?? DBNull.Value), ("$t", (object?)task ?? DBNull.Value), ("$l", limit));
        using var row = query.ExecuteReader();
        var receipts = new List<EvidenceReceipt>();
        while (row.Read())
            receipts.Add(Read(row.GetInt64(0), row.GetString(1), Bytes(row, 2)));
        return receipts;
    }

    /// <summary>Walks the whole chain. Removing the newest receipts is found too, because the head is
    /// sealed with the owner key.</summary>
    public LedgerCheck Verify()
    {
        using var db = Open();
        using var tx = db.BeginTransaction(deferred: true);
        var previous = Array.Empty<byte>();
        long count = 0;
        using (var query = Command(db, tx, "SELECT sequence,id,commit_id,task,payload,mac FROM evidence ORDER BY sequence"))
        using (var row = query.ExecuteReader())
            while (row.Read())
            {
                var payload = Bytes(row, 4);
                var mac = Link(previous, payload);
                if (row.GetInt64(0) != count + 1 || !CryptographicOperations.FixedTimeEquals(mac, Bytes(row, 5)) || !Matches(row, payload))
                    return new(false, count, count + 1);
                previous = mac;
                count++;
            }
        try
        {
            var (last, mac) = Head(db, tx);
            return last == count && mac.AsSpan().SequenceEqual(previous) ? new(true, count, null) : new(false, count, count + 1);
        }
        catch (InvalidDataException) { return new(false, count, count + 1); }
    }
    // SQLite columns can hold any type, so a changed file can hold text here. That is damage, not a crash.
    private static byte[] Bytes(SqliteDataReader row, int column) => row.GetValue(column) as byte[] ?? [];
    private static bool Matches(SqliteDataReader row, byte[] payload)
    {
        try
        {
            var receipt = JsonSerializer.Deserialize<EvidenceReceipt>(payload, Json);
            return receipt is not null && receipt.Sequence == row.GetInt64(0) && receipt.Id == row.GetString(1) && receipt.Evidence.Commit == row.GetString(2) && receipt.Evidence.TaskId == (row.IsDBNull(3) ? null : row.GetString(3));
        }
        catch (Exception ex) when (ex is JsonException or InvalidCastException or InvalidOperationException) { return false; }
    }

    private (long Sequence, byte[] Mac) Head(SqliteConnection db, SqliteTransaction tx)
    {
        using var query = Command(db, tx, "SELECT sequence,mac,seal FROM evidence_head");
        using var row = query.ExecuteReader();
        if (!row.Read())
        {
            using var any = Command(db, tx, "SELECT count(*) FROM evidence");
            return Convert.ToInt64(any.ExecuteScalar()) == 0 ? (0, []) : throw new InvalidDataException("The evidence head is missing.");
        }
        var (sequence, mac) = (row.GetInt64(0), Bytes(row, 1));
        return CryptographicOperations.FixedTimeEquals(Seal(sequence, mac), Bytes(row, 2)) ? (sequence, mac) : throw new InvalidDataException("The evidence head was changed.");
    }
    private static EvidenceReceipt Read(long sequence, string id, byte[] payload) => JsonSerializer.Deserialize<EvidenceReceipt>(payload, Json) is { } receipt && receipt.Sequence == sequence && receipt.Id == id
        ? receipt : throw new InvalidDataException("An evidence receipt was changed.");
    // The state is part of the identity: pending, then passed, are two receipts about one run.
    private static string Identity(EvidenceDraft d) => Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { d.Kind, d.Source, d.Reference, d.Subject, d.Attempt, d.Commit, d.TaskId, settled = d.State != EvidenceState.Pending }, Json)));
    private byte[] Link(byte[] previous, byte[] payload) => HMACSHA256.HashData(key, (byte[])[.. previous, .. payload]);
    private byte[] Seal(long sequence, byte[] mac) => HMACSHA256.HashData(key, (byte[])[.. "head|"u8, .. BitConverter.GetBytes(sequence), .. mac]);

    private static void Validate(EvidenceDraft d)
    {
        if (!Enum.IsDefined(d.Kind) || !Enum.IsDefined(d.State) || !Enum.IsDefined(d.Provenance) || !CommitPattern().IsMatch(d.Commit))
            throw new ArgumentException("Evidence needs a kind, a state and a complete commit identifier.");
        if (!Text(d.Source, 200) || !Text(d.Reference, 200) || !Text(d.Subject, 200) || d.TaskId is not null && !TaskPattern().IsMatch(d.TaskId) || d.Author is not null && !Text(d.Author, 200) || d.Attempt is < 1 or > 100_000)
            throw new ArgumentException("An evidence field is missing or too long.");
        if (d.ArtifactSha256 is not null && !DigestPattern().IsMatch(d.ArtifactSha256) || d.Kind == EvidenceKind.Artifact && d.ArtifactSha256 is null)
            throw new ArgumentException("An artifact needs its SHA-256 digest.");
        if (d.Url is not null && (d.Url.Length > 500 || !Uri.TryCreate(d.Url, UriKind.Absolute, out var url) || url.Scheme != "https" || url.UserInfo.Length != 0))
            throw new ArgumentException("An evidence link must be an https address.");
        // A claim is always only a claim, whoever sends it.
        if (d.Kind == EvidenceKind.Claim && d.Provenance != EvidenceProvenance.Reported)
            throw new ArgumentException("A claim is reported evidence.");
    }
    private static bool Text(string? value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max && !value.Any(char.IsControl);
    [GeneratedRegex("^(?:[0-9a-f]{40}|[0-9a-f]{64})\\z")]
    private static partial Regex CommitPattern();
    [GeneratedRegex("^[0-9a-f]{64}\\z")]
    private static partial Regex DigestPattern();
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,79}\\z")]
    private static partial Regex TaskPattern();

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        {
            db.Open();
            using var settings = Command(db, null, "PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA busy_timeout=5000;");
            settings.ExecuteNonQuery();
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
    public void Dispose() => CryptographicOperations.ZeroMemory(key);
}
