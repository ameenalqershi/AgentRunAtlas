using System.Diagnostics;
namespace AgentRunAtlas.Planning.Tests;

internal static class CrashHarness
{
    internal static readonly Guid Project = Guid.Parse("10000000-0000-0000-0000-000000000031");
    internal static byte[] Key => Enumerable.Repeat((byte)71, 32).ToArray();
    internal static readonly DateTimeOffset Now = DateTimeOffset.UnixEpoch.AddDays(20000);
    public static int Main(string[] args)
    {
        if (args.Length != 5 || args[0] != "plan-crash")
            return 2;
        using var checkpoint = new PlanCheckpoint(args[2], Project, args[1], Key, committed =>
        {
            if (committed != (args[3] == "after"))
                return;
            File.WriteAllText(args[4], args[3]);
            Process.GetCurrentProcess().Kill();
        });
        using var monitor = new PlanMonitor(Project, args[1], checkpoint);
        monitor.Refresh(Now.AddMinutes(1));
        return 3;
    }
}
