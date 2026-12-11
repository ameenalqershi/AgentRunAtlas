using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;
namespace AgentRunAtlas.Providers.Claude.Tests;

public sealed class AdapterTests:IDisposable
{
    private readonly string root=Directory.CreateTempSubdirectory("ara-claude-").FullName;
    private readonly Guid provider=Guid.NewGuid();
    private readonly SessionKey scope=new(new(Guid.NewGuid()),new(Guid.NewGuid()),AgentProvider.ClaudeCode,new(Guid.NewGuid()));
    private readonly AtlasId source=new(Guid.NewGuid());
    private readonly byte[] key=new byte[32];
    private ClaudeAdapter Adapter()=>new(scope,source,provider,root,key);
    private byte[] Row(string type,object? content=null,object? result=null,string? cwd=null,Guid? id=null,
        string? error=null,string? stop=null,string? subtype=null,bool side=false,Guid? session=null,string? timestamp="2026-01-01T00:00:00.000Z")
        =>JsonSerializer.SerializeToUtf8Bytes(new {type,sessionId=session??provider,uuid=id??Guid.NewGuid(),cwd=cwd??root,timestamp,
            isSidechain=side,error,subtype,message=new {content,stop_reason=stop},toolUseResult=result});
    private static object Call(string id,string name)=>new {type="tool_use",id,name,input=new {prompt="SYNTHETIC-SECRET",command="SYNTHETIC-SECRET"}};
    private static object Result(string id,bool failed=false)=>new {type="tool_result",tool_use_id=id,is_error=failed,content="SYNTHETIC-SECRET"};
    [Fact]
    public void MultiToolCorrelationAndPrivacy()
    {
        using var a=Adapter();
        var first=a.Read(Row("assistant",new[]{Call("call-one","Read"),Call("call-two","Write")}));
        Assert.Equal(RowStatus.Accepted,first.Status);Assert.Equal(2,first.Effects.Count);
        var end=a.Read(Row("user",new[]{Result("call-two",true),Result("call-one")}));
        Assert.Equal(new[]{ClaudeEffectKind.ToolFailed,ClaudeEffectKind.ToolCompleted},end.Effects.Select(e=>e.Kind));
        Assert.Equal(first.Effects[1].CallId,end.Effects[0].CallId);
        Assert.Equal(first.Effects[0].CallId,end.Effects[1].CallId);
        var json=JsonSerializer.Serialize(new[]{first,end});
        Assert.DoesNotContain("SYNTHETIC-SECRET",json);Assert.DoesNotContain("call-one",json);Assert.DoesNotContain(root,json);
        Assert.Empty(a.Read(Row("assistant",new[]{Call("call-one","Read")})).Effects);
        Assert.Empty(a.Read(Row("user",new[]{Result("unknown")})).Effects);
    }
    [Fact]
    public void ReplayedRowIsStableAndScoped()
    {
        var bytes=Row("assistant",new[]{Call("call-one","Read")});
        using var one=Adapter();using var two=Adapter();
        var first=one.Read(bytes);Assert.Equal(RowStatus.Duplicate,one.Read(bytes).Status);
        Assert.Equal(first.Effects,two.Read(bytes).Effects);
        using var foreign=new ClaudeAdapter(new(scope.DeviceId,new(Guid.NewGuid()),scope.Provider,scope.SessionId),source,provider,root,key);
        Assert.NotEqual(first.Effects[0].Id,foreign.Read(bytes).Effects[0].Id);
        Assert.Equal(RowStatus.Rejected,one.Read(Row("user","text",session:Guid.NewGuid())).Status);
        Assert.Equal(RowStatus.Ignored,one.Read(Row("user","text",cwd:root+"-other")).Status);
        Assert.Equal(RowStatus.Accepted,one.Read(Row("user","text",cwd:Path.Combine(root,"src"))).Status);
        Assert.Equal(RowStatus.Ignored,one.Read(Row("user","text",side:true)).Status);
    }
    [Fact]
    public void AuthenticationFailureEndsTurnAndAbandonsOutstandingCalls()
    {
        using var a=Adapter();
        Assert.Equal(ClaudeEffectKind.TurnStarted,Assert.Single(a.Read(Row("user","SYNTHETIC-SECRET")).Effects).Kind);
        a.Read(Row("assistant",new[]{Call("call-one","Write")}));
        var failed=a.Read(Row("assistant",error:"authentication_failed"));
        Assert.Equal(new[]{ClaudeEffectKind.ToolAbandoned,ClaudeEffectKind.AuthenticationFailed},failed.Effects.Select(e=>e.Kind));
        Assert.Empty(a.Read(Row("user",new[]{Result("call-one")})).Effects);
        Assert.Equal(ClaudeEffectKind.TurnStarted,Assert.Single(a.Read(Row("user","resume")).Effects).Kind);
        Assert.Equal(ClaudeEffectKind.TurnEnded,Assert.Single(a.Read(Row("system",subtype:"turn_duration")).Effects).Kind);
    }
    [Theory]
    [InlineData("async_launched",false,ClaudeEffectKind.SubagentDetached)]
    [InlineData("teammate_spawned",false,ClaudeEffectKind.SubagentDetached)]
    [InlineData("completed",false,ClaudeEffectKind.SubagentEnded)]
    [InlineData("async_launched",true,ClaudeEffectKind.SubagentEnded)]
    public void DetachedSubagentIsNotEnded(string status,bool error,ClaudeEffectKind expected)
    {
        using var a=Adapter();
        var started=a.Read(Row("assistant",new[]{Call("agent","Agent")}));
        Assert.Equal(ClaudeEffectKind.SubagentStarted,started.Effects[1].Kind);
        var end=a.Read(Row("user",new[]{Result("agent",error)},new {status}));
        Assert.Equal(expected,end.Effects[1].Kind);
    }
    [Fact]
    public void TaskProposalAndUnconfirmedResponseDoNotReportCompletion()
    {
        using var a=Adapter();
        a.Read(Row("assistant",new[]{Call("task1","TaskUpdate")}));
        Assert.Single(a.Read(Row("user",new[]{Result("task1")})).Effects);
        a.Read(Row("assistant",new[]{Call("task2","TaskUpdate")}));
        var failed=a.Read(Row("user",new[]{Result("task2")},new{success=false,task=new{id="private-id",status="completed"}}));
        Assert.Equal(ClaudeEffectKind.ToolFailed,Assert.Single(failed.Effects).Kind);
        a.Read(Row("assistant",new[]{Call("task3","TaskUpdate")}));
        var reported=a.Read(Row("user",new[]{Result("task3")},new{task=new{id="private-id",status="completed",subject="SYNTHETIC-SECRET"}}));
        Assert.Equal(ClaudeEffectKind.TaskReported,reported.Effects[1].Kind);
        Assert.Equal(ClaudeTaskStatus.Completed,reported.Effects[1].TaskStatus);
        Assert.DoesNotContain("private-id",JsonSerializer.Serialize(reported));Assert.DoesNotContain("SYNTHETIC-SECRET",JsonSerializer.Serialize(reported));
    }
    [Fact]
    public void InvalidRowsDoNotPartiallyMutatePendingState()
    {
        using var a=Adapter();
        var bad=a.Read(Row("assistant",new[]{Call("valid","Read"),Call("","Read")}));
        Assert.Equal(RowStatus.Rejected,bad.Status);
        Assert.Empty(a.Read(Row("user",new[]{Result("valid")})).Effects);
        Assert.Equal(RowStatus.Rejected,a.Read(Encoding.UTF8.GetBytes("{\"type\":\"a\",\"type\":\"b\"}")).Status);
        Assert.Equal(RowStatus.Rejected,a.Read(Encoding.UTF8.GetBytes("{")).Status);
        Assert.Equal(RowStatus.Rejected,a.Read(new byte[ClaudeAdapter.MaxRowBytes+1]).Status);
        Assert.Equal("block-limit",a.Read(Row("assistant",Enumerable.Range(0,129).Select(i=>Call(i.ToString(),"Read")).ToArray())).Diagnostic);
    }
    [Fact]
    public void BoundedPendingDoesNotDiscardUnresolvedCalls()
    {
        using var a=Adapter();
        for(int i=0;i<2;i++)
            Assert.Equal(128,a.Read(Row("assistant",Enumerable.Range(i*128,128).Select(j=>Call(j.ToString(),"Read")).ToArray())).Effects.Count);
        Assert.Equal(RowStatus.Capacity,a.Read(Row("assistant",new[]{Call("overflow","Read")})).Status);
        Assert.Equal(257,a.Read(Row("system",subtype:"turn_duration")).Effects.Count);
        Assert.Single(a.Read(Row("assistant",new[]{Call("overflow","Read")})).Effects);
    }
    [Fact]
    public void ExplicitControlMarkersAndUnknownTimestamp()
    {
        using var a=Adapter();
        Assert.Empty(a.Read(Row("user","<local-command-stdout>fixture")).Effects);
        Assert.Empty(a.Read(Row("user","<task-notification>fixture")).Effects);
        Assert.Equal(ClaudeEffectKind.Interrupted,Assert.Single(a.Read(Row("user","[Request interrupted by user]")).Effects).Kind);
        Assert.Null(Assert.Single(a.Read(Row("user","next",timestamp:"invalid")).Effects).At);
        Assert.NotNull(Assert.Single(a.Read(Row("user","next")).Effects).At);
        Assert.Equal(RowStatus.Ignored,a.Read(Row("other")).Status);
    }
    public void Dispose()=>Directory.Delete(root,true);
}
