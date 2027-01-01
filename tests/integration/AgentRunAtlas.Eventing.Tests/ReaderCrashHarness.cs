using System.Diagnostics;
using AgentRunAtlas.Application;
using AgentRunAtlas.Contracts;
using AgentRunAtlas.Domain;
using AgentRunAtlas.Runtime.LogReading;
using AgentRunAtlas.Storage;

namespace AgentRunAtlas.Eventing.Tests;

internal static class RecoveryFixture
{
    internal static readonly SourceScope Scope = new(
        AtlasId.Parse("20000000-0000-0000-0000-000000000001"),
        AtlasId.Parse("20000000-0000-0000-0000-000000000002"), AgentProvider.CodexCli,
        AtlasId.Parse("20000000-0000-0000-0000-000000000003"));
    internal static readonly AtlasId Session = AtlasId.Parse("20000000-0000-0000-0000-000000000004");
    internal static readonly AtlasId ReplacementGeneration = AtlasId.Parse("20000000-0000-0000-0000-000000000005");

    internal static byte[] Record(long position, EventKind kind = EventKind.SessionStarted, SourceScope? scope = null)
    {
        scope ??= Scope;
        var value = new AgentEvent(SchemaVersion.Current,
            new(new(scope.DeviceId, scope.ProjectId, scope.Provider, Session), scope.Generation, position),
            kind, new(null, DateTimeOffset.UnixEpoch, SourceTimeKind.Unknown), new(EvidenceKind.Observed));
        return EventJson.Serialize(EventNormalizer.ToContract(value));
    }

    internal static async Task AppendAsync(Stream stream, byte[] record)
    {
        stream.Position = stream.Length;
        await stream.WriteAsync(record);
        await stream.WriteAsync(new byte[] { 10 });
        await stream.FlushAsync();
    }
}

internal static class ReaderCrashHarness
{
    public static async Task<int> Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "projection-crash")
            return ProjectionCrash.Run(args);
        if (args.Length != 5 || args[0] != "reader-crash" || args[3] is not ("before" or "after"))
            return 2;
        var store = new SqliteEventStore(args[1]);
        var checkpoint = store.GetCheckpoint(RecoveryFixture.Scope);
        var committer = new TerminatingCommitter(new NormalizedLogCommitter(store, RecoveryFixture.Scope), args[3], args[4]);
        await using var stream = File.OpenRead(args[2]);
        await new IncrementalJsonlReader().ReadAndCommitAsync(stream, RecoveryFixture.Scope.Generation,
            new(RecoveryFixture.Scope.Generation, checkpoint.Offset, checkpoint.DiscardingOversizedRecord), committer);
        return 3; // The requested process termination must prevent a normal return.
    }

    private sealed class TerminatingCommitter(ILogBatchCommitter inner, string phase, string marker) : ILogBatchCommitter
    {
        public async ValueTask CommitAsync(LogReadBatch batch, CancellationToken cancellationToken)
        {
            if (phase == "before")
                Terminate();
            await inner.CommitAsync(batch, cancellationToken);
            if (phase == "after")
                Terminate();
        }

        private void Terminate()
        {
            File.WriteAllText(marker, phase);
            Process.GetCurrentProcess().Kill();
            throw new InvalidOperationException("The crash fixture did not terminate.");
        }
    }
}
