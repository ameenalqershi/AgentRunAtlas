using System.Security.Cryptography;
using AgentRunAtlas.Security;

namespace AgentRunAtlas.Planning;

/// <summary>One owner-approved project. Refreshes never modify PLAN.md. Retains the
/// last valid declaration across missing/invalid refreshes for this process lifetime.</summary>
public sealed class PlanMonitor:IDisposable
{
    private readonly object gate=new();
    private readonly string root;
    private readonly PinnedSourceRoot pinned;
    private readonly Guid project;
    private byte[]? digest;
    private PlanDocument? last;
    private DateTimeOffset? accepted;
    private long revision;
    private bool disposed;
    private readonly Action? betweenReads;
    public PlanMonitor(Guid projectId,string approvedRoot):this(projectId,approvedRoot,null){}
    internal PlanMonitor(Guid projectId,string approvedRoot,Action? betweenReads)
    {
        this.betweenReads=betweenReads;
        if(projectId==Guid.Empty)throw new ArgumentException("Project required.");
        project=projectId;
        root=Path.GetFullPath(approvedRoot);
        pinned=new(approvedRoot);
    }
    public PlanView Refresh(DateTimeOffset now,DateTimeOffset? lastCodeActivity=null)
    {
        lock(gate)
        {
            ObjectDisposedException.ThrowIf(disposed,this);
            try
            {
                // The path check is only for classification. All data reads use the pinned root.
                try { _=File.GetAttributes(Path.Combine(root,"PLAN.md")); }
                catch(FileNotFoundException){return View(PlanAvailability.Missing,null);}
                catch(DirectoryNotFoundException){return View(PlanAvailability.Invalid,new("root-unavailable",0));}
                var (stream,identity)=pinned.OpenReadWithIdentity("PLAN.md");
                byte[] bytes;
                using(stream)
                {
                    if(stream.Length>PlanParser.MaxBytes)return View(PlanAvailability.Invalid,new("size-limit",0));
                    using var output=new MemoryStream();var buffer=new byte[8192];
                    while(true)
                    {
                        var count=stream.Read(buffer);
                        if(count==0)break;
                        if(output.Length+count>PlanParser.MaxBytes)return View(PlanAvailability.Invalid,new("size-limit",0));
                        output.Write(buffer,0,count);
                    }
                    bytes=output.ToArray();
                }
                // Detect a replaced inode and changed content before publication. Not an atomic
                // snapshot against adversarial ABA writes; owner-controlled root required.
                betweenReads?.Invoke();
                var (again,secondIdentity)=pinned.OpenReadWithIdentity("PLAN.md");
                using(again)
                {
                    if(identity!=secondIdentity||again.Length!=bytes.Length)return View(PlanAvailability.Invalid,new("concurrent-change",0));
                    var second=new byte[bytes.Length];again.ReadExactly(second);
                    if(!bytes.AsSpan().SequenceEqual(second)||again.ReadByte()!=-1)return View(PlanAvailability.Invalid,new("concurrent-change",0));
                }
                var hash=SHA256.HashData(bytes);
                if(digest is not null&&hash.AsSpan().SequenceEqual(digest))return View(PlanAvailability.Declared,null);
                var parsed=PlanParser.Parse(bytes);
                if(parsed.Document is null)return View(PlanAvailability.Invalid,parsed.Error);
                last=parsed.Document;digest=hash;accepted=now;revision=checked(revision+1);
                return View(PlanAvailability.Declared,null);
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            {return View(PlanAvailability.Invalid,new("unreadable-plan",0));}
            PlanView View(PlanAvailability availability,PlanDiagnostic? error)
            {
                bool stale=last is not null&&(availability!=PlanAvailability.Declared||
                    (accepted.HasValue&&lastCodeActivity.HasValue&&lastCodeActivity.Value<=now&&lastCodeActivity.Value-accepted.Value>TimeSpan.FromMinutes(20)&&now-lastCodeActivity.Value<TimeSpan.FromMinutes(15)));
                return new(project,availability,revision,last,error,stale,last is null?null:PlanEvidence.Declared,accepted);
            }
        }
    }
    public void Dispose(){lock(gate){if(disposed)return;disposed=true;pinned.Dispose();}}
}
