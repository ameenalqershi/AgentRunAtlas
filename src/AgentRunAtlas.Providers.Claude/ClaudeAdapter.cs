using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentRunAtlas.Domain;

namespace AgentRunAtlas.Providers.Claude;

public enum RowStatus { Accepted, Ignored, Duplicate, Rejected, Capacity }
public enum ClaudeEffectKind { TurnStarted, TurnEnded, Interrupted, AuthenticationFailed, ToolStarted, ToolCompleted, ToolFailed, ToolAbandoned, SubagentStarted, SubagentDetached, SubagentEnded, TaskReported }
public enum ClaudeTaskStatus { Pending, InProgress, Completed, Deleted }
public sealed record ClaudeEffect(AtlasId Id,ClaudeEffectKind Kind,DateTimeOffset? At,AtlasId? CallId=null,AtlasId? TaskId=null,ClaudeTaskStatus? TaskStatus=null);
public sealed record ClaudeRowResult(RowStatus Status,IReadOnlyList<ClaudeEffect> Effects,string? Diagnostic=null);

/// <summary>One authorized transcript/session. Effects are reported metadata, not verified
/// actions. No prompt, tool argument, output, cwd, raw identifier or task title escapes.
/// Record-level multi-effect integration with the durable reader is a separate contract.</summary>
public sealed class ClaudeAdapter : IDisposable
{
    public const int MaxRowBytes=256*1024,MaxBlocks=128,MaxPending=256,MaxSeen=8192;
    private readonly SessionKey session;
    private readonly AtlasId source;
    private readonly Guid providerSession;
    private readonly string root;
    private readonly byte[] key;
    private readonly object gate=new();
    private readonly Dictionary<AtlasId,Pending> pending=[];
    private readonly HashSet<AtlasId> seen=[],knownCalls=[];
    private bool disposed;
    private sealed record Pending(bool Subagent,bool TaskTool);
    public ClaudeAdapter(SessionKey session,AtlasId source,Guid providerSession,string approvedRoot,ReadOnlySpan<byte> ownerKey)
    {
        ArgumentNullException.ThrowIfNull(session);ArgumentNullException.ThrowIfNull(source);
        if(session.Provider!=AgentProvider.ClaudeCode||providerSession==Guid.Empty||ownerKey.Length!=32||!Path.IsPathFullyQualified(approvedRoot))
            throw new ArgumentException("Authorized Claude source required.");
        this.session=session;this.source=source;this.providerSession=providerSession;
        root=Path.TrimEndingDirectorySeparator(Path.GetFullPath(approvedRoot));
        key=HMACSHA256.HashData(ownerKey,"atlas-claude-effects-v1"u8);
    }

    public ClaudeRowResult Read(ReadOnlyMemory<byte> utf8)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            if(utf8.Length>MaxRowBytes)return Result(RowStatus.Rejected,"row-limit");
            try
            {
                using var doc=JsonDocument.Parse(utf8,new JsonDocumentOptions{MaxDepth=24});
                var row=doc.RootElement;
                if(row.ValueKind!=JsonValueKind.Object||!UniqueProperties(row))return Result(RowStatus.Rejected,"invalid-schema");
                if(!Guid.TryParseExact(Text(row,"sessionId"),"D",out var sid)||sid!=providerSession)
                    return Result(RowStatus.Rejected,"session-scope");
                if(!InScope(Text(row,"cwd")))return Result(RowStatus.Ignored,"cwd-scope");
                if(Flag(row,"isSidechain")||Flag(row,"isMeta")||Flag(row,"isCompactSummary"))return Result(RowStatus.Ignored,"auxiliary-row");
                if(!Guid.TryParseExact(Text(row,"uuid"),"D",out var rawId)||rawId==Guid.Empty)
                    return Result(RowStatus.Rejected,"missing-record-id");
                var rowId=Id("row",rawId.ToString("D"));
                if(seen.Contains(rowId))return Result(RowStatus.Duplicate);
                // Never silently evict dedupe evidence: caller must checkpoint/rotate explicitly.
                if(seen.Count>=MaxSeen)return Result(RowStatus.Capacity,"seen-limit");
                DateTimeOffset? at=null;
                var timestamp=Text(row,"timestamp");
                if(timestamp is not null&&DateTimeOffset.TryParseExact(timestamp,
                    ["yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK","yyyy-MM-dd'T'HH:mm:ssK"],CultureInfo.InvariantCulture,DateTimeStyles.None,out var parsed)
                    &&parsed!=default&&(timestamp.EndsWith('Z')||timestamp.Length>=6&&timestamp[^6] is '+' or '-'))
                    at=parsed.ToUniversalTime();
                var effects=new List<ClaudeEffect>();
                var next=new Dictionary<AtlasId,Pending>(pending);
                var newCalls=new HashSet<AtlasId>();
                void Emit(ClaudeEffectKind kind,AtlasId? call=null,AtlasId? task=null,ClaudeTaskStatus? status=null)
                    =>effects.Add(new(Id("effect",rowId+"|"+effects.Count.ToString(CultureInfo.InvariantCulture)),kind,at,call,task,status));
                void End(ClaudeEffectKind kind)
                {
                    foreach(var call in next.Keys.OrderBy(x=>x.ToString(),StringComparer.Ordinal))Emit(ClaudeEffectKind.ToolAbandoned,call);
                    next.Clear();Emit(kind);
                }

                var type=Text(row,"type");var message=Property(row,"message");var content=Property(message,"content");
                if(Text(row,"error")=="authentication_failed"||Text(row,"apiError")=="authentication_failed")
                    End(ClaudeEffectKind.AuthenticationFailed);
                else if(type=="system"&&Text(row,"subtype")=="turn_duration")End(ClaudeEffectKind.TurnEnded);
                else if(type=="assistant"||type=="user")
                {
                    if(content.ValueKind==JsonValueKind.Array&&content.GetArrayLength()>MaxBlocks)return Result(RowStatus.Rejected,"block-limit");
                    var blocks=content.ValueKind==JsonValueKind.Array?content.EnumerateArray().ToArray():[];
                    if(blocks.Any(b=>b.ValueKind!=JsonValueKind.Object))return Result(RowStatus.Rejected,"invalid-block");
                    if(type=="assistant")
                    {
                        foreach(var block in blocks)
                        {
                            if(Text(block,"type")!="tool_use")continue;
                            var rawCall=Text(block,"id");var tool=Text(block,"name");
                            if(!ValidId(rawCall)||!ValidId(tool))return Result(RowStatus.Rejected,"invalid-tool");
                            var call=Id("call",rawCall!);
                            if(knownCalls.Contains(call)||!newCalls.Add(call))continue;
                            if(knownCalls.Count+newCalls.Count>MaxSeen)return Result(RowStatus.Capacity,"call-limit");
                            if(next.Count>=MaxPending)return Result(RowStatus.Capacity,"pending-limit");
                            bool sub=tool is "Agent" or "Task";
                            next.Add(call,new(sub,tool is "TaskCreate" or "TaskUpdate" or "TaskGet" or "TaskList" or "TodoWrite"));
                            Emit(ClaudeEffectKind.ToolStarted,call);
                            if(sub)Emit(ClaudeEffectKind.SubagentStarted,call);
                        }
                        if(Text(message,"stop_reason")=="end_turn")End(ClaudeEffectKind.TurnEnded);
                    }
                    else
                    {
                        var results=blocks.Where(b=>Text(b,"type")=="tool_result").ToArray();
                        if(results.Length==0)
                        {
                            // Text inspected only for exact provider control marker; never emitted.
                            var text=content.ValueKind==JsonValueKind.String?content.GetString():
                                blocks.Length==1?Text(blocks[0],"text"):null;
                            if(text?.StartsWith("[Request interrupted by user",StringComparison.Ordinal)==true)End(ClaudeEffectKind.Interrupted);
                            else if(text?.StartsWith("<local-command-",StringComparison.Ordinal)==true||
                                text?.StartsWith("<command-name>",StringComparison.Ordinal)==true||
                                text?.StartsWith("<command-message>",StringComparison.Ordinal)==true||
                                text?.StartsWith("<task-notification>",StringComparison.Ordinal)==true) { }
                            else if(content.ValueKind is JsonValueKind.String or JsonValueKind.Array)Emit(ClaudeEffectKind.TurnStarted);
                        }
                        foreach(var block in results)
                        {
                            var rawCall=Text(block,"tool_use_id");
                            if(!ValidId(rawCall))return Result(RowStatus.Rejected,"invalid-result");
                            var call=Id("call",rawCall!);
                            if(!next.Remove(call,out var prior))continue;
                            var result=results.Length==1?Property(row,"toolUseResult"):default;
                            bool error=Flag(block,"is_error")||Flag(result,"is_error")||Flag(result,"isError")||
                                Property(result,"success").ValueKind==JsonValueKind.False||HasError(result);
                            Emit(error?ClaudeEffectKind.ToolFailed:ClaudeEffectKind.ToolCompleted,call);
                            if(prior.Subagent)
                                Emit(!error&&Text(result,"status") is "async_launched" or "teammate_spawned"?
                                    ClaudeEffectKind.SubagentDetached:ClaudeEffectKind.SubagentEnded,call);
                            if(prior.TaskTool&&!error)
                            {
                                // Strict structured response only. Proposal input and free text cannot confirm task state.
                                var task=Property(result,"task");var taskId=Text(task,"id");var status=Text(task,"status") switch
                                {
                                    "pending"=>ClaudeTaskStatus.Pending,"in_progress"=>ClaudeTaskStatus.InProgress,
                                    "completed"=>ClaudeTaskStatus.Completed,"deleted"=>ClaudeTaskStatus.Deleted,_=>(ClaudeTaskStatus?)null
                                };
                                if(ValidId(taskId)&&status.HasValue)Emit(ClaudeEffectKind.TaskReported,call,Id("task",taskId!),status);
                            }
                        }
                    }
                }
                else return Result(RowStatus.Ignored,"unsupported-row");
                pending.Clear();foreach(var item in next)pending.Add(item.Key,item.Value);
                seen.Add(rowId);knownCalls.UnionWith(newCalls);
                return new(RowStatus.Accepted,effects.AsReadOnly());
            }
            catch(JsonException){return Result(RowStatus.Rejected,"invalid-json");}
        }
    }
    private AtlasId Id(string domain,string value)
    {
        // Include device/project/provider/session/source scope to avoid cross-session aliasing.
        var bytes=HMACSHA256.HashData(key,Encoding.UTF8.GetBytes($"{session.DeviceId}|{session.ProjectId}|claude|{session.SessionId}|{source}|{domain}|{value}"));
        return new AtlasId(new Guid(bytes.AsSpan(0,16)));
    }
    private bool InScope(string? cwd)
    {
        if(cwd is null||cwd.Length>4096||!Path.IsPathFullyQualified(cwd))return false;
        try
        {
            // Lexical classification only; never opens cwd or any referenced file.
            var path=Path.GetFullPath(cwd);
            var relative=Path.GetRelativePath(root,path);
            return relative=="."||(!Path.IsPathRooted(relative)&&relative!=".."&&!relative.StartsWith(".."+Path.DirectorySeparatorChar,StringComparison.Ordinal));
        }
        catch(ArgumentException){return false;}
    }
    private static bool UniqueProperties(JsonElement value)
    {
        if(value.ValueKind==JsonValueKind.Object)
        {
            var names=new HashSet<string>(StringComparer.Ordinal);
            foreach(var p in value.EnumerateObject())if(!names.Add(p.Name)||!UniqueProperties(p.Value))return false;
        }
        else if(value.ValueKind==JsonValueKind.Array)
            foreach(var item in value.EnumerateArray())if(!UniqueProperties(item))return false;
        return true;
    }
    private static JsonElement Property(JsonElement value,string name)=>value.ValueKind==JsonValueKind.Object&&value.TryGetProperty(name,out var p)?p:default;
    private static string? Text(JsonElement value,string name)=>Property(value,name) is var p&&p.ValueKind==JsonValueKind.String?p.GetString():null;
    private static bool Flag(JsonElement value,string name)=>Property(value,name).ValueKind==JsonValueKind.True;
    private static bool HasError(JsonElement value)=>Property(value,"error").ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.False);
    private static bool ValidId(string? id)=>id is {Length:>0 and <=256}&&!id.Any(char.IsControl);
    private static ClaudeRowResult Result(RowStatus status,string? diagnostic=null)=>new(status,Array.Empty<ClaudeEffect>(),diagnostic);
    public void Dispose(){lock(gate){if(disposed)return;disposed=true;CryptographicOperations.ZeroMemory(key);pending.Clear();seen.Clear();knownCalls.Clear();}}
}
