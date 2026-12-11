using Microsoft.Data.Sqlite;
namespace AgentRunAtlas.FileSystem.Tests;
public sealed class RequalificationTests:IDisposable
{
    private readonly string temp=Directory.CreateTempSubdirectory("ara-fs-requal-").FullName;
    private string Root=>OperatingSystem.IsMacOS()&&temp.StartsWith("/var/",StringComparison.Ordinal)?"/private"+temp:temp;
    private string Source=>Directory.CreateDirectory(Path.Combine(Root,"source")).FullName;
    private string Db=>Path.Combine(Root,"journal.sqlite");
    private readonly Guid project=Guid.NewGuid(),generation=Guid.NewGuid();
    private FileActivityJournal Journal()=>new(Db,project,new byte[32]);
    [Theory]
    [InlineData(0,1,1)]
    [InlineData(4097,1,1)]
    [InlineData(1,0,1)]
    [InlineData(1,200001,1)]
    [InlineData(1,1,0)]
    [InlineData(1,1,65)]
    public void InvalidPolicyBudgetsFail(int dirs,int entries,int depth)
        =>Assert.Throws<ArgumentOutOfRangeException>(()=>new WatchPolicy(dirs,entries,depth));
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    public void ExclusionsCannotEscapeNamespace(string name)
        =>Assert.Throws<ArgumentException>(()=>new WatchPolicy(additionalExcluded:[name]));
    [Fact]
    public void JournalRejectsInvalidArgumentsAndPreservesEmptyHistory()
    {
        Assert.Throws<ArgumentException>(()=>new FileActivityJournal("relative",project,new byte[32]));
        Assert.Throws<ArgumentException>(()=>new FileActivityJournal(Db,Guid.Empty,new byte[32]));
        Assert.Throws<ArgumentException>(()=>new FileActivityJournal(Db,project,new byte[31]));
        Assert.Throws<ArgumentOutOfRangeException>(()=>new FileActivityJournal(Db,project,new byte[32],15));
        using var journal=Journal();
        var valid=new WatchRefresh(true,WatchCoverage.NativeHints,1,false,[]);
        WatchRefresh[] invalid=[
            valid with {BatchId=Guid.Empty},valid with {WatchCount=-1},valid with {WatchCount=4097},
            valid with {Coverage=(WatchCoverage)99},valid with {Complete=false,Activities=[new("a",FileChangeKind.Created)]},
            valid with {Activities=[new("../x",FileChangeKind.Created)]},valid with {Activities=[new("a",(FileChangeKind)99)]},
            valid with {Activities=[new("",FileChangeKind.Created)]},valid with {Activities=[new(new string('a',4097),FileChangeKind.Created)]},
            valid with {Activities=[null!]}
        ];
        foreach(var value in invalid)Assert.Throws<ArgumentException>(()=>journal.Write(value));
        Assert.Empty(journal.Read(valid.BatchId));
        Assert.Throws<ArgumentOutOfRangeException>(()=>journal.Read(Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(()=>journal.Read(valid.BatchId,-1));
        Assert.Throws<ArgumentOutOfRangeException>(()=>journal.Read(valid.BatchId,0,1025));
        Assert.Throws<ArgumentOutOfRangeException>(()=>journal.ReadRevisions(Guid.Empty));
        Assert.Throws<ArgumentOutOfRangeException>(()=>journal.ReadRevisions(generation,-1));
        Assert.Throws<ArgumentOutOfRangeException>(()=>journal.ReadRevisions(generation,0,0));
        journal.Dispose();journal.Dispose();
        Assert.Throws<ObjectDisposedException>(()=>journal.Write(valid));
        Assert.Throws<ObjectDisposedException>(()=>journal.Read(valid.BatchId));
        Assert.Throws<ObjectDisposedException>(()=>journal.ReadRevisions(generation));
    }
    [Fact]
    public async Task DurableLoopCommitsNetModificationAndReleasesAdmission()
    {
        var path=Source;var file=Path.Combine(path,"file");File.WriteAllText(file,"a");
        using var journal=Journal();using var monitor=new ProjectFileMonitor(path);
        var loop=new MonitorLoop(monitor);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task=loop.RunDurableJournalAsync(journal,generation,TimeSpan.FromMilliseconds(20),TimeSpan.FromMilliseconds(100),cancel.Token);
        try
        {
            while(journal.ReadRevisions(generation).Count==0)await Task.Delay(20,cancel.Token);
            await Assert.ThrowsAsync<InvalidOperationException>(()=>loop.RunDurableJournalAsync(journal,generation,TimeSpan.FromMilliseconds(20),TimeSpan.FromMilliseconds(100),cancel.Token));
            File.WriteAllText(file,"longer value");
            while(!journal.ReadRevisions(generation).SelectMany(r=>journal.Read(r.BatchId)).Any(a=>a.Kind==FileChangeKind.Modified))
                await Task.Delay(20,cancel.Token);
        }
        finally {cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);}
        using var stopped=new CancellationTokenSource();stopped.Cancel();
        await loop.RunDurableJournalAsync(journal,generation,TimeSpan.FromMilliseconds(20),TimeSpan.FromMilliseconds(100),stopped.Token);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>loop.RunDurableJournalAsync(journal,Guid.Empty,TimeSpan.FromMilliseconds(20),TimeSpan.FromMilliseconds(100),stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>loop.RunDurableJournalAsync(journal,generation,TimeSpan.Zero,TimeSpan.FromMilliseconds(100),stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>loop.RunDurableJournalAsync(journal,generation,TimeSpan.FromSeconds(6),TimeSpan.FromSeconds(7),stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>loop.RunDurableJournalAsync(journal,generation,TimeSpan.FromMilliseconds(100),TimeSpan.FromMilliseconds(20),stopped.Token));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(()=>loop.RunDurableJournalAsync(journal,generation,TimeSpan.FromMilliseconds(20),TimeSpan.FromMinutes(6),stopped.Token));
    }
    [Fact]
    public async Task LegacyJournalLoopPersistsRefreshAndHonorsCancellation()
    {
        using var journal=Journal();using var monitor=new ProjectFileMonitor(Source);
        var loop=new MonitorLoop(monitor);
        using var cancel=new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var task=loop.RunJournalAsync(journal,TimeSpan.FromMilliseconds(20),TimeSpan.FromMilliseconds(100),cancel.Token);
        try
        {
            while(CountBatches()==0)await Task.Delay(20,cancel.Token);
        }
        finally {cancel.Cancel();await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>task);}
        Assert.True(CountBatches()>0);
        int CountBatches()
        {
            using var db=new SqliteConnection($"Data Source={Db};Pooling=False");db.Open();
            using var query=db.CreateCommand();query.CommandText="SELECT COUNT(*) FROM fs_batches";
            return Convert.ToInt32(query.ExecuteScalar());
        }
    }
    public void Dispose()=>Directory.Delete(temp,true);
}
