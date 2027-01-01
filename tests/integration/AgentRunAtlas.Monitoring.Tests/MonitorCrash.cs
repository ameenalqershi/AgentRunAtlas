using System.Diagnostics;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.Monitoring;

namespace AgentRunAtlas.Monitoring.Tests;

internal static class MonitorCrash
{
    private static AtlasId Id(int value) => AtlasId.Parse($"10000000-0000-0000-0000-{value:D12}");
    internal static SessionKey Session => new(Id(1), Id(2), AgentProvider.CodexCli, Id(3));
    internal static AtlasId Feed => Id(4);
    internal static byte[] Key => Enumerable.Repeat((byte)19, 32).ToArray();
    internal static DateTimeOffset Now => new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    internal static MonitorPage Page => new(Session, Feed, 0, 1, [new(Id(5), MonitorSignal.TurnStarted, Now, TurnId: Id(6))]);
    public static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "monitor-crash")
            return 2;
        using var store = new SessionMonitorStore(args[1], Key, committed =>
        {
            if (committed != (args[2] == "after"))
                return;
            File.WriteAllText(args[3], args[2]);
            Process.GetCurrentProcess().Kill();
        });
        store.Apply(Page, Now);
        return 3;
    }
}

public sealed partial class StoreScenarios
{
    [Theory]
    [InlineData("before")]
    [InlineData("after")]
    public async Task Process_termination_at_commit_recovers_projection_and_position_together(string timing)
    {
        var marker = Path.Combine(directory, "crash-marker");
        using var child = Process.Start(new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false,
            ArgumentList = { typeof(MonitorCrash).Assembly.Location, "monitor-crash", Database, timing, marker }
        })!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try
        { await child.WaitForExitAsync(timeout.Token); }
        finally { if (!child.HasExited) child.Kill(true); }
        Assert.NotEqual(0, child.ExitCode);
        Assert.Equal(timing, File.ReadAllText(marker));
        using var store = Open();
        Assert.Equal(timing == "before" ? 0 : 1, store.ReadPosition(MonitorCrash.Session, MonitorCrash.Feed));
        Assert.Equal(timing == "before" ? 0 : 1, store.ReadState(MonitorCrash.Session).Work.Count);
        Assert.Equal(timing == "before" ? MonitorCommit.Applied : MonitorCommit.Replayed,
            store.Apply(MonitorCrash.Page, MonitorCrash.Now));
        Assert.Equal(1, store.ReadPosition(MonitorCrash.Session, MonitorCrash.Feed));
        Assert.Single(store.ReadState(MonitorCrash.Session).Work);
    }
}
