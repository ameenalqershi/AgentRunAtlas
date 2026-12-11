using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
using Microsoft.Data.Sqlite;

namespace AgentRunAtlas.Providers.Claude;

public enum JournalStatus { Committed, Replayed, Conflict, Capacity }
public sealed record ClaudeCommit(JournalStatus Status,long Cursor,ClaudeRowResult? Result);

/// <summary>Provider-local durable candidate journal, not the shared EVT-01 event store.
/// A caller supplies complete framed rows from one authorized generation, in order.
/// Owner must provision a private database outside the transcript directory.</summary>
public sealed class ClaudeJournal : IDisposable
{
    private const int MaxPayload=4*1024*1024,MaxRecords=32768;
    private readonly string connection,scope,binding,root;
    private readonly SessionKey session;
    private readonly AtlasId generation;
    private readonly Guid providerSession;
    private readonly byte[] ownerKey,macKey;
    private readonly object gate=new();
    private readonly Action<bool>? commitProbe;
    private readonly int recordBudget,payloadBudget;
    private bool disposed;

    public ClaudeJournal(string database,SessionKey session,AtlasId generation,Guid providerSession,string approvedRoot,ReadOnlySpan<byte> key,int recordBudget=MaxRecords,int payloadBudget=MaxPayload)
        :this(database,session,generation,providerSession,approvedRoot,key,null,recordBudget,payloadBudget){}
    internal ClaudeJournal(string database,SessionKey session,AtlasId generation,Guid providerSession,string approvedRoot,
        ReadOnlySpan<byte> key,Action<bool>? commitProbe,int recordBudget=MaxRecords,int payloadBudget=MaxPayload)
    {
        if(recordBudget is <1 or >MaxRecords)throw new ArgumentOutOfRangeException(nameof(recordBudget));
        this.recordBudget=recordBudget;
        if(payloadBudget is <1 or >MaxPayload)throw new ArgumentOutOfRangeException(nameof(payloadBudget));
        this.payloadBudget=payloadBudget;
        if(!Path.IsPathFullyQualified(database))throw new ArgumentException("Private absolute database required.");
        // Validate scope using the same adapter contract, before opening storage.
        using var validation=new ClaudeAdapter(session,generation,providerSession,approvedRoot,key);
        this.session=session;this.generation=generation;this.providerSession=providerSession;
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot));
        this.commitProbe=commitProbe;
        ownerKey=key.ToArray();macKey=HMACSHA256.HashData(key,"atlas-claude-journal-v1"u8);
        scope=$"{session.DeviceId}|{session.ProjectId}|{session.SessionId}|{generation}";
        binding=Convert.ToHexString(HMACSHA256.HashData(macKey,Encoding.UTF8.GetBytes(scope+"|"+providerSession.ToString("D")+"|"+root)));
        connection=new SqliteConnectionStringBuilder{DataSource=database,Pooling=false,DefaultTimeout=5}.ToString();
        using var db=Open();using var schema=db.CreateCommand();
        schema.CommandText="""
            CREATE TABLE IF NOT EXISTS claude_cursor(scope TEXT PRIMARY KEY,binding TEXT NOT NULL,
                position INTEGER NOT NULL,records INTEGER NOT NULL,state BLOB NOT NULL,mac BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS claude_receipt(scope TEXT NOT NULL,start INTEGER NOT NULL,end INTEGER NOT NULL,
                digest BLOB NOT NULL,payload BLOB NOT NULL,mac BLOB NOT NULL,PRIMARY KEY(scope,start));
            """;
        schema.ExecuteNonQuery();
    }
    public long Cursor
    {
        get {lock(gate){ObjectDisposedException.ThrowIf(disposed,this);using var db=Open();return Load(db,null).Position;}}
    }
    public ClaudeCommit Append(long start,long end,ReadOnlyMemory<byte> row)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(start<0||end<=start||row.Length>ClaudeAdapter.MaxRowBytes||
                end-start-row.Length is not (1 or 2)||row.Span.Contains((byte)10))
                throw new ArgumentException("Complete LF/CRLF-framed row required.");
            using var db=Open();using var tx=db.BeginTransaction(deferred:false);
            var current=Load(db,tx);
            var digest=HMACSHA256.HashData(macKey,row.Span);
            if(start<current.Position)
            {
                using var read=Command(db,tx,"SELECT end,digest,length(payload),payload,mac FROM claude_receipt WHERE scope=$s AND start=$a",
                    ("$s",scope),("$a",start));
                using var r=read.ExecuteReader();
                if(!r.Read()||r.GetInt64(0)!=end||!Equal((byte[])r.GetValue(1),digest))
                    return new(JournalStatus.Conflict,current.Position,null);
                if(r.GetInt64(2) is <1 or >MaxPayload)throw new InvalidDataException("Receipt budget exceeded.");
                var payload=(byte[])r.GetValue(3);
                Authenticate((byte[])r.GetValue(4),Tag("receipt",start,end,digest,payload));
                return new(JournalStatus.Replayed,current.Position,JsonSerializer.Deserialize<ClaudeRowResult>(payload)
                    ??throw new InvalidDataException("Receipt missing."));
            }
            if(start!=current.Position)return new(JournalStatus.Conflict,current.Position,null);
            if(current.Records>=recordBudget)return new(JournalStatus.Capacity,current.Position,null);
            using var adapter=new ClaudeAdapter(session,generation,providerSession,root,ownerKey);
            if(current.State is not null)adapter.RestoreState(current.State);
            var result=adapter.Read(row);
            if(result.Status==RowStatus.Capacity)return new(JournalStatus.Capacity,current.Position,result);
            var state=adapter.CaptureState();
            var effects=JsonSerializer.SerializeToUtf8Bytes(result);
            if(state.Length>payloadBudget||effects.Length>payloadBudget)return new(JournalStatus.Capacity,current.Position,null);
            var count=current.Records+1;
            using(var receipt=Command(db,tx,"INSERT INTO claude_receipt VALUES($s,$a,$b,$d,$p,$m)",
                ("$s",scope),("$a",start),("$b",end),("$d",digest),("$p",effects),("$m",Tag("receipt",start,end,digest,effects))))
                receipt.ExecuteNonQuery();
            using(var save=Command(db,tx,"""
                INSERT INTO claude_cursor VALUES($s,$b,$p,$n,$v,$m)
                ON CONFLICT(scope) DO UPDATE SET position=excluded.position,records=excluded.records,state=excluded.state,mac=excluded.mac
                """,("$s",scope),("$b",binding),("$p",end),("$n",count),("$v",state),("$m",Tag("state",end,count,[],state))))
                save.ExecuteNonQuery();
            commitProbe?.Invoke(false);tx.Commit();commitProbe?.Invoke(true);
            return new(JournalStatus.Committed,end,result);
        }
    }
    private sealed record Checkpoint(long Position,int Records,byte[]? State);
    private Checkpoint Load(SqliteConnection db,SqliteTransaction? tx)
    {
        using var cmd=Command(db,tx,"SELECT binding,position,records,length(state),state,mac FROM claude_cursor WHERE scope=$s",("$s",scope));
        using var r=cmd.ExecuteReader();
        if(!r.Read())return new(0,0,null);
        if(r.GetString(0)!=binding)throw new UnauthorizedAccessException("Journal scope/key mismatch.");
        long offset=r.GetInt64(1);int records=r.GetInt32(2);
        if(offset<=0||records is <1 or >MaxRecords||r.GetInt64(3) is <1 or >MaxPayload)
            throw new InvalidDataException("Checkpoint bounds invalid.");
        var state=(byte[])r.GetValue(4);
        Authenticate((byte[])r.GetValue(5),Tag("state",offset,records,[],state));
        return new(offset,records,state);
    }
    private byte[] Tag(string kind,long start,long end,byte[] digest,byte[] payload)
    {
        using var h=IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256,macKey);
        h.AppendData(Encoding.UTF8.GetBytes(FormattableString.Invariant($"{binding}|{kind}|{start}|{end}|{digest.Length}|")));
        h.AppendData(digest);h.AppendData(payload);return h.GetHashAndReset();
    }
    private static bool Equal(byte[] a,byte[] b)=>CryptographicOperations.FixedTimeEquals(a,b);
    private static void Authenticate(byte[] actual,byte[] expected)
    {if(!Equal(actual,expected))throw new InvalidDataException("Journal authentication failed.");}
    private SqliteConnection Open()
    {
        var db=new SqliteConnection(connection);
        try{db.Open();using var cmd=db.CreateCommand();cmd.CommandText="PRAGMA synchronous=FULL;";cmd.ExecuteNonQuery();return db;}
        catch{db.Dispose();throw;}
    }
    private static SqliteCommand Command(SqliteConnection db,SqliteTransaction? tx,string sql,params (string,object)[] values)
    {
        var cmd=db.CreateCommand();cmd.Transaction=tx;cmd.CommandText=sql;
        foreach(var (name,value) in values)cmd.Parameters.AddWithValue(name,value);
        return cmd;
    }
    public void Dispose(){lock(gate){if(disposed)return;disposed=true;CryptographicOperations.ZeroMemory(ownerKey);CryptographicOperations.ZeroMemory(macKey);}}
}
