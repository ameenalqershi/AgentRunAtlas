using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Planning;

/// <summary>Optional owner-consented encrypted last-valid checkpoint. Database directory
/// and key provisioning are owner responsibilities. Conflicting writes are
/// rejected by compare-and-swap revision, not by an assumed process singleton.</summary>
public sealed class PlanCheckpoint : IDisposable
{
    private readonly string connection, scope, binding;
    private readonly byte[] key, scopeKey;
    private readonly object gate = new();
    private readonly Action<bool>? commitProbe;
    private bool disposed;
    internal sealed record State(long Revision, DateTimeOffset Accepted, byte[] Digest, PlanDocument Document);
    public PlanCheckpoint(string privateDatabase, Guid project, string approvedRoot, ReadOnlySpan<byte> ownerKey)
        : this(privateDatabase, project, approvedRoot, ownerKey, null) { }
    internal PlanCheckpoint(string privateDatabase, Guid project, string approvedRoot, ReadOnlySpan<byte> ownerKey, Action<bool>? commitProbe)
    {
        if (project == Guid.Empty || ownerKey.Length != 32 || !Path.IsPathFullyQualified(privateDatabase) || !Path.IsPathFullyQualified(approvedRoot))
            throw new ArgumentException("Absolute private database and root, project and 32-byte key required.");
        this.commitProbe = commitProbe;
        scope = project.ToString("D");
        binding = Convert.ToHexString(HMACSHA256.HashData(HMACSHA256.HashData(ownerKey, "atlas-plan-scope-v1"u8), Encoding.UTF8.GetBytes("atlas-plan-v1\n" + scope + "\n" + Normalize(approvedRoot))));
        connection = new SqliteConnectionStringBuilder { DataSource = privateDatabase, Pooling = false, DefaultTimeout = 5 }.ToString();
        using var db = Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS plan_checkpoint(
                project TEXT PRIMARY KEY, binding TEXT NOT NULL, revision INTEGER NOT NULL,
                accepted INTEGER NOT NULL, nonce BLOB NOT NULL, ciphertext BLOB NOT NULL, tag BLOB NOT NULL);
            """;
        cmd.ExecuteNonQuery();
        key = HMACSHA256.HashData(ownerKey, "atlas-plan-encryption-v1"u8);
        scopeKey = HMACSHA256.HashData(ownerKey, "atlas-plan-scope-v1"u8);
    }
    private static string Normalize(string root)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        return full; // exact owner-provisioned path; do not fold case-sensitive directories
    }
    internal void VerifyScope(Guid project, string root)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var actual = Convert.ToHexString(HMACSHA256.HashData(scopeKey, Encoding.UTF8.GetBytes("atlas-plan-v1\n" + project.ToString("D") + "\n" + Normalize(root))));
            if (scope != project.ToString("D") || binding != actual)
                throw new UnauthorizedAccessException("Checkpoint scope mismatch.");
        }
    }
    internal State? Load()
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            using var db = Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT binding,revision,accepted,length(nonce),length(ciphertext),length(tag),nonce,ciphertext,tag FROM plan_checkpoint WHERE project=$p";
            cmd.Parameters.AddWithValue("$p", scope);
            using var r = cmd.ExecuteReader();
            if (!r.Read())
                return null;
            if (r.GetString(0) != binding)
                throw new UnauthorizedAccessException("Checkpoint key or root changed.");
            long revision = r.GetInt64(1), ticks = r.GetInt64(2);
            if (revision < 1 || ticks < 0 || ticks > DateTimeOffset.MaxValue.UtcTicks || r.GetInt64(3) != 12 ||
                r.GetInt64(4) is < 1 or > PlanParser.MaxBytes || r.GetInt64(5) != 16)
                throw new InvalidDataException("Checkpoint metadata invalid.");
            var ciphertext = (byte[])r.GetValue(7);
            var plaintext = new byte[ciphertext.Length];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt((byte[])r.GetValue(6), ciphertext, (byte[])r.GetValue(8), plaintext, Aad(revision, ticks));
                var parsed = PlanParser.Parse(plaintext);
                if (parsed.Document is null)
                    throw new InvalidDataException("Checkpoint plan invalid.");
                return new(revision, new DateTimeOffset(ticks, TimeSpan.Zero), SHA256.HashData(plaintext), parsed.Document);
            }
            catch (CryptographicException ex) { throw new InvalidDataException("Checkpoint authentication failed.", ex); }
            finally { CryptographicOperations.ZeroMemory(plaintext); }
        }
    }
    internal void Save(long expected, long next, DateTimeOffset accepted, byte[] bytes)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (expected < 0 || next != checked(expected + 1) || bytes.Length is < 1 or > PlanParser.MaxBytes)
                throw new ArgumentException("Invalid checkpoint revision or size.");
            var nonce = RandomNumberGenerator.GetBytes(12);
            var cipher = new byte[bytes.Length];
            var tag = new byte[16];
            using (var aes = new AesGcm(key, 16))
                aes.Encrypt(nonce, bytes, cipher, tag, Aad(next, accepted.UtcTicks));
            using var db = Open();
            using var tx = db.BeginTransaction(deferred: false);
            using (var read = db.CreateCommand())
            {
                read.Transaction = tx;
                read.CommandText = "SELECT binding,revision FROM plan_checkpoint WHERE project=$p";
                read.Parameters.AddWithValue("$p", scope);
                using var r = read.ExecuteReader();
                if (r.Read())
                {
                    if (r.GetString(0) != binding)
                        throw new UnauthorizedAccessException("Checkpoint scope changed.");
                    if (r.GetInt64(1) != expected)
                        throw new InvalidDataException("Checkpoint revision conflict.");
                }
                else if (expected != 0)
                    throw new InvalidDataException("Checkpoint missing.");
            }
            using (var write = db.CreateCommand())
            {
                write.Transaction = tx;
                write.CommandText = """
                    INSERT INTO plan_checkpoint VALUES($p,$b,$r,$a,$n,$c,$t)
                    ON CONFLICT(project) DO UPDATE SET revision=excluded.revision,accepted=excluded.accepted,
                    nonce=excluded.nonce,ciphertext=excluded.ciphertext,tag=excluded.tag
                    """;
                foreach (var (name, value) in new (string, object)[]{("$p",scope),("$b",binding),("$r",next),
                    ("$a",accepted.UtcTicks),("$n",nonce),("$c",cipher),("$t",tag)})
                    write.Parameters.AddWithValue(name, value);
                write.ExecuteNonQuery();
            }
            commitProbe?.Invoke(false);
            tx.Commit();
            commitProbe?.Invoke(true);
        }
    }
    private byte[] Aad(long revision, long ticks) => Encoding.UTF8.GetBytes(FormattableString.Invariant($"atlas-plan-v1\n{scope}\n{binding}\n{revision}\n{ticks}"));
    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connection);
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA synchronous=FULL;";
            cmd.ExecuteNonQuery();
            return db;
        }
        catch { db.Dispose(); throw; }
    }
    public void Dispose() { lock (gate) { if (disposed) return; disposed = true; CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(scopeKey); } }
}
