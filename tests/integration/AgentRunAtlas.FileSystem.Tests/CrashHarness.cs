using System.Diagnostics;
namespace AgentRunAtlas.FileSystem.Tests;

internal static class CrashHarness
{
    internal static readonly Guid Project = Guid.Parse("10000000-0000-0000-0000-000000000001");
    internal static readonly Guid Generation = Guid.Parse("10000000-0000-0000-0000-000000000002");
    internal static byte[] Key => Enumerable.Repeat((byte)42, 32).ToArray(); // synthetic fixture only
    public static int Main(string[] args)
    {
        if (args.Length != 5 || args[0] != "fs-crash")
            return 2;
        using var monitor = new ProjectFileMonitor(args[1]);
        using var journal = new FileActivityJournal(args[2], Project, Key, null, committed =>
        {
            if (committed != (args[3] == "after"))
                return;
            File.WriteAllText(args[4], args[3]);
            Process.GetCurrentProcess().Kill();
        });
        monitor.RefreshDurable(journal, Generation);
        return 3;
    }
}
