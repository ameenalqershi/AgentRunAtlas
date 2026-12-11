using AgentRunAtlas.Planning;
using System.Security.Cryptography;

namespace AgentRunAtlas.Planning.Tests;
public sealed class MonitorTests:IDisposable
{
    private readonly string root;
    private readonly Guid project=Guid.NewGuid();
    private readonly DateTimeOffset now=DateTimeOffset.Parse("2026-01-01T00:00:00Z",System.Globalization.CultureInfo.InvariantCulture);
    private string Plan=>Path.Combine(root,"PLAN.md");
    private const string Valid="## Service {#service}\n- [ ] Task {#task}\n";
    public MonitorTests()
    {
        var temp=Directory.CreateTempSubdirectory("ara-plan-").FullName;
        root=OperatingSystem.IsMacOS()&&temp.StartsWith("/var/",StringComparison.Ordinal)?"/private"+temp:temp;
    }
    [Fact]
    public void MissingInvalidAndRestoredPlanRetainStableState()
    {
        using var monitor=new PlanMonitor(project,root);
        var empty=monitor.Refresh(now);
        Assert.Equal(PlanAvailability.Missing,empty.Availability);Assert.Null(empty.LastValid);
        File.WriteAllText(Plan,Valid);
        var before=SHA256.HashData(File.ReadAllBytes(Plan));var modified=File.GetLastWriteTimeUtc(Plan);
        var first=monitor.Refresh(now);
        Assert.Equal(1,first.Revision);Assert.Equal(project,first.ProjectId);
        Assert.Equal(PlanEvidence.Declared,first.Evidence);
        Assert.Equal(before,SHA256.HashData(File.ReadAllBytes(Plan)));Assert.Equal(modified,File.GetLastWriteTimeUtc(Plan));
        File.WriteAllText(Plan,Valid+"needs: [missing]");
        var invalid=monitor.Refresh(now.AddMinutes(1));
        Assert.Equal(PlanAvailability.Invalid,invalid.Availability);Assert.Same(first.LastValid,invalid.LastValid);Assert.True(invalid.Stale);
        File.Delete(Plan);
        var missing=monitor.Refresh(now.AddMinutes(2));
        Assert.Equal(PlanAvailability.Missing,missing.Availability);Assert.Same(first.LastValid,missing.LastValid);
        File.WriteAllText(Plan,Valid);
        Assert.Equal(1,monitor.Refresh(now.AddMinutes(3)).Revision);
        File.WriteAllText(Plan,Valid.Replace("[ ]","[x]",StringComparison.Ordinal));
        var next=monitor.Refresh(now.AddMinutes(4));Assert.Equal(2,next.Revision);
        Assert.Equal("task",next.LastValid!.Components[0].Tasks[0].Id);
        Assert.Equal(PlanStatus.Done,next.LastValid.Components[0].Status);
    }
    [Fact]
    public void ActivityStalenessNeverTurnsDeclaredWorkIntoVerifiedProgress()
    {
        File.WriteAllText(Plan,Valid);
        using var monitor=new PlanMonitor(project,root);
        Assert.False(monitor.Refresh(now).Stale);
        Assert.True(monitor.Refresh(now.AddMinutes(30),now.AddMinutes(25)).Stale);
        Assert.False(monitor.Refresh(now.AddHours(1),now.AddMinutes(25)).Stale);
        Assert.False(monitor.Refresh(now.AddMinutes(30),now.AddMinutes(31)).Stale);
    }
    [Fact]
    public void OversizedPlanAndProjectIsolation()
    {
        File.WriteAllText(Plan,Valid);
        using var one=new PlanMonitor(project,root);var first=one.Refresh(now);
        using var two=new PlanMonitor(Guid.NewGuid(),root);
        File.WriteAllBytes(Plan,new byte[PlanParser.MaxBytes+1]);
        Assert.Equal("size-limit",one.Refresh(now).Error!.Code);
        Assert.Same(first.LastValid,one.Refresh(now).LastValid);
        Assert.Null(two.Refresh(now).LastValid);
        Assert.Throws<ArgumentException>(()=>new PlanMonitor(Guid.Empty,root));
        one.Dispose();Assert.Throws<ObjectDisposedException>(()=>one.Refresh(now));
    }
    [Fact]
    public void NativeOpenRejectsSymlinkOrJunction()
    {
        File.WriteAllText(Plan,Valid);
        using var monitor=new PlanMonitor(project,root);var first=monitor.Refresh(now);
        File.Delete(Plan);
        // A directory at the plan filename must not be treated as a readable plan.
        Directory.CreateDirectory(Plan);
        Assert.Equal(PlanAvailability.Invalid,monitor.Refresh(now).Availability);
        Directory.Delete(Plan);
        if(!OperatingSystem.IsWindows())
        {
            var other=Path.Combine(root,"other.txt");File.WriteAllText(other,"## Secret {#secret}");
            File.CreateSymbolicLink(Plan,other);
            var rejected=monitor.Refresh(now);
            Assert.Equal(PlanAvailability.Invalid,rejected.Availability);
            Assert.Same(first.LastValid,rejected.LastValid);
            File.Delete(Plan);
        }
    }
    public void Dispose()=>Directory.Delete(root,true);
}
