using System.Diagnostics;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Storage;

namespace AgentRunAtlas.Storage.Tests;

internal static class CrashHarness
{
    public static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "crash-fixture")
            return 2;
        var scope = new SourceScope(AtlasId.Parse("10000000-0000-0000-0000-000000000001"),
            AtlasId.Parse("10000000-0000-0000-0000-000000000002"), AgentProvider.CodexCli,
            AtlasId.Parse("10000000-0000-0000-0000-000000000003"));
        var session = AtlasId.Parse("10000000-0000-0000-0000-000000000004");
        var value = new AgentEvent(SchemaVersion.Current, new(new SessionKey(scope.DeviceId, scope.ProjectId, scope.Provider, session), scope.Generation, 0),
            EventKind.SessionStarted, new(null, DateTimeOffset.UnixEpoch, SourceTimeKind.Unknown), new(EvidenceKind.Observed));
        var after = args[2] == "after";
        var store = new SqliteEventStore(args[1], null, committed =>
        {
            if (committed != after)
                return;
            File.WriteAllText(args[3], committed ? "after" : "before");
            Process.GetCurrentProcess().Kill();
        });
        store.Commit(scope, new(0), new(10), [value], [new(0, 10, RangeKind.Event)]);
        return 3; // crash hook must prevent a normal return
    }
}
